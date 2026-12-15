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

| Command | What it does |
| --- | --- |
| `dotnet build -c Release` | Builds every project |
| `dotnet test --solution RudderStack.AI.slnx` | Runs every test project |
| `dotnet format RudderStack.AI.slnx --verify-no-changes` | Checks formatting and code style (CI lint); drop `--verify-no-changes` to fix |
| `dotnet test --solution RudderStack.AI.slnx -p:ProviderVersions=floor` (or `latest`) | Runs the tests with every provider range pinned to its floor or to the latest version tested; discard the `packages.lock.json` changes it makes |

CI lint also checks workflows with actionlint, scans for secrets with gitleaks, and blocks high, critical or unrated advisories across all lockfiles with osv-scanner.

Line coverage of the packages, as CI measures it (CI fails below 90%; the report is in `coverage/`):

```sh
dotnet tool restore
dotnet build RudderStack.AI.slnx
dotnet dotnet-coverage collect --settings tests/coverage.settings.xml \
  --include-files 'tests/*/bin/Debug/*/RudderStack.AI*.dll' \
  --output-format cobertura --output coverage/coverage.cobertura.xml \
  "dotnet test --solution RudderStack.AI.slnx --no-build"
```

## Testing rules

- Tests use the real libraries (`RudderAnalytics`, the provider SDKs). Only the network is replaced. Don't mock what you can use for real.
- Every event emitted in a test is validated against the spec JSON Schema in `spec/`.
- Keep behaviour and payloads identical to the Node.js (`rudderlabs/ai-sdk-node`), Python (`rudderlabs/ai-sdk-python`) and Go (`rudderlabs/ai-sdk-go`) SDKs: event and property names, integration tags, `context.wrapperLibrary`, error types and option semantics. Differences are allowed only for true platform limits.
- `spec/` is a byte copy of the Node.js SDK's. Change it there first, then copy it here.

## Dependencies

Test, build and CI dependencies are pinned to exact versions (`[x.y.z]` in `Directory.Packages.props`, tools in `.config/dotnet-tools.json`), and GitHub Actions by full commit SHA with a version comment. Provider and transport dependencies of the packages (`RudderAnalytics`, `OpenAI`, `Microsoft.Extensions.AI.Abstractions`) ship as ranges with a tested floor. Versions live in `Directory.Packages.props`; `packages.lock.json` files are committed and CI restores with `--locked-mode`.

- Apps inherit a range's floor as their minimum. CI's `floors` job fails a PR that raises one unless the PR has the `floor-bump` label; add it, then re-run the job, when the raise is deliberate. The floor must have every client API the packages use.
- On `main` and release PRs, CI's `deps` job runs the tests with every range pinned to its floor and to the latest version tested (`<Package>Latest` in `Directory.Packages.props`). Raise floors together: one provider's floor can force another's up. Re-run `-p:ProviderVersions=floor` after any bump.

## Commits and pull requests

- [Conventional Commits](https://www.conventionalcommits.org/) are required (checked by the PR title check in CI); release-please builds the changelog from them. Use a scope for integration-specific changes, e.g. `fix(openai): ...`.
- Open pull requests against `main`; they are squash-merged, so the PR title becomes the commit message.
- Add or update tests with every change, and update the README and `docs/` when the public API or behaviour changes. Public members need XML doc comments.
