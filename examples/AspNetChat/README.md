# ASP.NET Core chat

One interaction per `POST /chat`, with identity from the RudderStack cookies and the conversation from
`x-conversation-id`. The `ApplicationStopped` hook calls `RudderStackAI.ShutdownAsync()` after ASP.NET Core drains
active requests, so a model response pending at Ctrl+C, SIGTERM or a deploy is recorded before the SDK flushes.

```sh
dotnet run --project examples/AspNetChat -- --check
dotnet run --project examples/AspNetChat -- --live
```

`--check` runs offline and verifies two users' requests, including one whose model response is pending when the host
starts stopping. `--live` serves on `http://localhost:5080` (override with `ASPNETCORE_URLS`); see
[the examples README](../README.md) for credentials and content capture guidance.
