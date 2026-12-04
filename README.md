# RudderStack AI SDK for .NET

AI events for .NET apps, in parity with the RudderStack AI SDKs for Node.js, Python and Go. Work in progress.

## Microsoft.Extensions.AI

`RudderStack.AI.Extensions.AI` reports every model call of an `IChatClient`. Add it after `UseFunctionInvocation()`, so it sits next to the provider and sees every model call of the tool loop:

```csharp
IChatClient chat = openAi.AsIChatClient()
    .AsBuilder()
    .UseFunctionInvocation()
    .UseRudderStack()
    .Build();

// One answer per user turn: wrap the turn in an interaction. Outside one, each call is its own answer.
var answer = await RudderStackAI.RunInteractionAsync(new() { UserId = user.Id }, _ => chat.GetResponseAsync(messages));
```

To label each answer with a model, use `ClassifierOptions.FromChatClient(client, "model-name", intents: [...])` as `AIOptions.Classifier`. See [docs/integrations.md](docs/integrations.md) for what the integration cannot report.
