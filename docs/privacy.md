# Privacy

## What is sent

Sent by default: IDs, models, token counts, latency, cost, status, tool names. Never sent by default: prompt, answer and feedback text, score explanations, tool arguments and results. Treat captured text as personal data.

## Content capture

Content capture is off by default. `CaptureContent` turns kinds on one at a time; an unset key takes `Default`, then the level above.

```csharp
RudderStackAI.Configure(o => o.CaptureContent = new CaptureContentPolicy { Default = false, ErrorMessage = true });

await RudderStackAI.RunInteractionAsync(
    new InteractionOptions { CaptureContent = new CaptureContentPolicy { LlmCalls = false } }, // the rest follows Configure
    _ => RunAsync());
```

`true` and `false` convert to `CaptureContentPolicy.All` and `None`.

| Field | Sends |
| --- | --- |
| `Default` | Every key not set at this level (not `IntentSummary` or `Spans.Http`), and MCP `requested_fields`. |
| `AnswerText` | `prompt_text` and `response_text`. |
| `LlmCalls` | `input_messages`, `input_truncated`, `output_text` and `output_tool_calls` (with `EmitLlmCalls`). |
| `Spans` | Span content: `Default`, `Messages` (prompt, completion, error text), `ToolCalls` (tool arguments and results), `Http` (URL path without the query string, masked; off unless set). |
| `FeedbackText` | `feedback_text` of `TrackAction`. |
| `ScoreExplanation` | Score `explanation`. |
| `IntentSummary` | `intent_summary`; sent unless set to false. |
| `CallReason`, `ErrorMessage` | Settable keys with no event in the core package that sends them (they belong to MCP events, which .NET does not build). |

Levels, most general first: `Configure`, then the interaction or task. Interactions and tasks resolve their policy when they start. Masking and length caps always apply.

**Media URLs.** A `uri` part of `input_messages` (an image or file given by URL) is sent without its query string and fragment: a presigned URL (`X-Amz-Signature`, an Azure SAS `sig`) carries a short-lived credential there. The URL is masked before it is cut; where a value masking hides runs past the `?`, the whole URL is sent as `[secret]`. To tell, the built-in patterns run first on the parts before and after the `?`, so a redact hook never sees part of a value they hide whole; otherwise the hook also masks each part on its own and should give the same output for the same text. This holds for every integration and for the messages you pass to `RecordCall`; a `data:` URI part becomes a `blob` part without the bytes. A URL inside text, tool arguments or results, or other span content the SDK does not build as parts (such as another instrumentation's attributes) is sent as written, masked. A pending call restored from a pause snapshot an earlier version saved sends the URL it stored: the cut applies to newly captured content.

## Masking

Captured text and `intent_summary` are masked first:

| Pattern | Becomes |
| --- | --- |
| Email addresses | `[email]` |
| Phone numbers: `+` and 9 to 15 digits, or 10 to 12 digits in common groupings | `[phone]` |
| Payment card numbers that pass the Luhn check | `[card]` |
| IPv4 and IPv6 addresses | `[ip]` |
| API keys and tokens (`sk-`, Stripe, Google `AIza`, Groq `gsk_`, xAI `xai-`, Hugging Face `hf_`, Slack, GitHub, AWS access keys, JWTs, `Bearer`), passwords in connection URLs, values of `api_key=`, `token=`, `password=` and similar | `[secret]` |
| US Social Security numbers | `[ssn]` |
| IBANs (checksum-validated) | `[iban]` |

```csharp
RudderStackAI.Configure(o =>
{
    o.CaptureContent = true;
    o.RedactHook = text => Honorifics.Replace(text, "[name]"); // runs after the built-in patterns
});
```

- The patterns catch fixed shapes only. Names, postal addresses and free-form IDs are not caught, and some order numbers look like phone numbers. Use the hook, or leave capture off.
- Masking sees through zero-width characters and through fullwidth and other compatibility forms (NFKC); the mask covers the value's own characters, and text that is not masked is sent as written.
- Fail closed: a hook that throws or returns null drops the field. Text over 32,000 code points is withheld rather than masked.
- Each pattern has a 100 ms budget. On timeout the text is sent as `[redaction timed out]`, never unmasked, and `ErrorKind.RedactionTimeout` is reported without the text.
- `Redact = false` sends captured text unmasked and does not run the hook.
- `RudderStackAI.MaskText(text)` applies the built-in patterns to text you send yourself, such as a free-text property a declared tool event returns. It returns null for text over 32,000 code points: do not send it. It ignores `Redact` and the hook.

## Custom properties

`EndOptions.ExtraProperties`, declared tool event properties and `ActionDetails` check only top-level custom property names. They drop content-named keys when their kind of capture is off: `prompt_text`, `response_text`, `feedback_text`, `intent_summary`, `explanation`, `call_reason`, `error_message`, `input_messages`, `output_text` and `output_tool_calls`. The check recognises camelCase, PascalCase, uppercase, hyphens and spaces, and warns once per original key. Unrelated names such as `promptLength` are kept. Names the SDK owns are reserved under the same spellings even with capture on.

Nested keys such as `metadata.prompt_text` are sent unchanged, including email addresses, even with capture off. Remove or mask nested text yourself.

Message context and custom properties omit cyclic edges, containers past 64 levels (the supplied map is level 1) and values past 100,000 per map, counting a shared value at each place it appears and a left-out cyclic edge as well; shared references and scalars in kept containers stay and the event is sent. A map that is mostly left-out values can lose the values after them even when its event is small.

## Captured values

Tool arguments, results and other captured objects are converted with `System.Text.Json` using its default contract: public properties and `[JsonPropertyName]` are honoured, Newtonsoft attributes are not, and public fields are dropped. Converters you registered globally are not used. A serializer that throws, or a value that cannot be serialized, becomes JSON `null` and the event still arrives, with no `OnError` notification. A delegate, `Type` or `Task` is left out: its key is dropped from an object and it becomes `null` in an array. Native byte buffers are removed, `data:` URIs become `data:<media type>`, and base64 payloads of media objects are dropped. Binary content is never sent.

## Snapshots

A `PausedInteraction` snapshot (`ToJson()`) can hold the prompt and output text of calls whose event is still pending. That text was captured and masked under the policy in force at pause time, and it is sent only if the run that restores the snapshot captures `LlmCalls`; it is not captured, serialized or masked again. Store a snapshot like the event payloads themselves: it is data your app holds, and it can contain personal data the masking did not catch.

## Cookies

Reading the RudderStack cookies (`rl_anonymous_id`, `rl_user_id`, `rl_session`) is on by default. Turn it off with `IdentityFromCookies = false`, globally or per interaction. Cookies and the `Cookie` header carry credentials; the SDK does not log or send them. The `rl_*` values are client-supplied and unverified: use them to attribute events, never to authorize a request.
