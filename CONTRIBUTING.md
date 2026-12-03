# Contributing to RudderStack.AI (.NET)

Thanks for helping improve the SDK. By contributing you agree to the [RudderStack Contributor Agreement](https://forms.gle/845JRGVZaC6kPZy68).

## Setup

Install the .NET SDK version in `global.json`, then:

```sh
dotnet restore
```

## Layout

```
src/RudderStack.AI/                    core package: interactions, tasks, tracking helpers, privacy controls
src/RudderStack.AI.OpenAI/             OpenAI integration
src/RudderStack.AI.Extensions.AI/      Microsoft.Extensions.AI integration
tests/                                 unit and conformance tests
spec/                                  AI events spec JSON Schema and cross-SDK fixtures shared with the Node.js, Python and Go SDKs
examples/                              runnable console examples
```

## Everyday commands

| Command                              | What it does                         |
| ------------------------------------ | ------------------------------------ |
| `dotnet build -c Release`            | Builds every project                 |
| `dotnet test --solution RudderStack.AI.slnx` | Runs every test project      |

## Testing rules

- Tests use the real libraries (`RudderAnalytics`, the provider SDKs). Only the network is replaced. Don't mock what you can use for real.
- Every event emitted in a test is validated against the spec JSON Schema in `spec/`.
- Keep behaviour and payloads identical to the Node.js (`rudderlabs/ai-sdk-node`), Python (`rudderlabs/ai-sdk-python`) and Go (`rudderlabs/ai-sdk-go`) SDKs: event and property names, integration tags, `context.wrapperLibrary`, error types and option semantics. Differences are allowed only for true platform limits.
- `spec/` is a byte copy of the Node.js SDK's. Change it there first, then copy it here.

## Dependencies

Test, build and CI dependencies are pinned to exact versions, and GitHub Actions by full commit SHA with a version comment. Provider and transport dependencies of the packages ship as ranges with a tested floor. Versions live in `Directory.Packages.props`; `packages.lock.json` files are committed and CI restores with `--locked-mode`.

## Commits and pull requests

- [Conventional Commits](https://www.conventionalcommits.org/) are required (checked by the PR title check in CI); release-please builds the changelog from them. Use a scope for integration-specific changes, e.g. `fix(openai): ...`.
- Open pull requests against `main`; they are squash-merged, so the PR title becomes the commit message.
- Add or update tests with every change, and update the README and `docs/` when the public API or behaviour changes. Public members need XML doc comments.
