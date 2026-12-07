# Releasing RudderStack.AI

Releases are automated with [release-please](https://github.com/googleapis/release-please) and NuGet [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing). `publish.yml` pushes every package with a short-lived API key; the repository stores no NuGet API key.

`RudderStack.AI`, `RudderStack.AI.OpenAI`, `RudderStack.AI.Extensions.AI`, `RudderStack.AI.ModelContextProtocol` and the `RudderStack.AI.Check` tool share one version and always release together: one release PR, one tag, one publish run. The provider packages depend on `RudderStack.AI` at exactly that version (`[x.y.z]`).

## One-time setup (repository admins)

1. **GitHub App for release-please.** `release-please.yml` uses a GitHub App token, as in `ai-sdk-node`, so release PRs get CI checks and published releases trigger the publish workflow. `vars.RELEASE_APP_CLIENT_ID` and `secrets.RELEASE_PRIVATE_KEY` are available to this repository as organization-level values; the app must also be **installed on this repository** (contents and pull-requests write). The release-please job runs in the `release` environment.
2. **Branch protection** on `main`: require pull requests and the CI checks that run on every PR. Pull requests are squash-merged, so the PR title becomes the commit release-please reads; `check_pr_title.yml` enforces Conventional Commits. Never require a check that runs only on `main` and release PRs (the .NET 8 test leg, `deps`): every other PR would wait on it.
3. **NuGet trusted publishing policy** on nuget.org (username menu, Trusted Publishing), owned by the `rudderlabs` organization:

   | Field | Value |
   | --- | --- |
   | Repository owner | `rudderlabs` |
   | Repository | `ai-sdk-dotnet` |
   | Workflow file | `publish.yml` |
   | Environment | `nuget` |

   Keep the workflow file name `publish.yml` and the environment name `nuget`: the policy matches both. Its scopes must allow pushing new packages as well as new versions, for `RudderStack.AI` and `RudderStack.AI.*`, so the first release needs no manual push.

   On a non-public repository the policy starts as "temporarily active" for 7 days and becomes permanent after the first successful publish. If the window lapses before then, restart it on nuget.org's Trusted Publishing page.
4. **`nuget` environment and `NUGET_USER`.** The publish job runs in the `nuget` environment (Settings, Environments). The repository variable `NUGET_USER` is the nuget.org profile name (not the email address) of a member of the `rudderlabs` nuget.org organization; `NuGet/login` exchanges the workflow's OIDC token for an API key on that user's behalf.
5. **`floor-bump` label.** Create a `floor-bump` label. CI's `floors` job fails a PR that raises a provider's floor unless it has this label (CONTRIBUTING.md, Dependencies).
6. **Runners.** CI runs on the self-hosted `arc-amd64` runners while the repository is internal. If it goes public, move every job to GitHub-hosted runners first: fork PRs must not run on self-hosted ones. `publish.yml` already runs on `ubuntu-latest`.

## First release

The first release takes the version the Node.js, Python and Go SDKs have at that time. Before merging the first release PR, set it in `release-please-config.json`:

```json
"packages": {
  ".": {
    "release-as": "x.y.z",
    ...
  }
}
```

Remove `release-as` once the `vx.y.z` tag exists, so later versions follow the commits.

If the trusted publishing policy cannot push a package that does not exist on nuget.org yet, push the first version by hand instead: create a nuget.org API key scoped to push new packages matching `RudderStack.AI*`, with a one-day expiry; run `dotnet nuget push artifacts/*.nupkg --api-key <key> --source https://api.nuget.org/v3/index.json` from the packages `publish.yml` built for the tag (its `packages` artifact); then delete the key. Later versions go through trusted publishing.

## How release-please takes over

- On every push to `main`, release-please opens or updates a `chore: release x.y.z` PR that bumps `<Version>` in `Directory.Build.props`, `RudderStackAI.Version` in `src/RudderStack.AI/RudderStackAI.Version.cs` (`x-release-please-version` marker) and the manifest, and updates `CHANGELOG.md`. Before 1.0, `feat` and breaking changes bump the minor version and `fix` the patch version.
- The release PR runs the full CI: both runtimes (.NET 8 and 10) and the providers at their floor and latest versions (`deps`).
- Merging that PR tags `vX.Y.Z` and publishes a GitHub release. `publish.yml` then checks that the tag matches `<Version>`, runs the tests, packs every package with package validation, checks their dependency ranges, builds a consumer against them, and pushes them and their symbol packages through trusted publishing. `--skip-duplicate` skips versions already on nuget.org. A version with a pre-release suffix (`x.y.z-rc.1`) is a NuGet prerelease, never the latest stable.
- To publish an existing tag again (for example after fixing the trusted publishing policy), run `Publish to NuGet` manually with that tag.

If release-please ever starts from the wrong commit, set `"bootstrap-sha"` in `release-please-config.json` to the commit of the last release and remove it after the next release PR.
