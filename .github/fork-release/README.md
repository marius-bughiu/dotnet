# Releasing Forever CLR builds of .NET 8

Each fork has two manually dispatched Actions workflows. **Build fork artifacts** produces a candidate tied to a source commit. **Publish fork release** accepts that build's numeric run ID and promotes its files. Use the same repository and servicing branch for both.

| Repository and build instructions | Servicing branch | Principal outputs |
| --- | --- | --- |
| [dotnet](https://github.com/marius-bughiu/dotnet/blob/release/8.0.1xx/.github/fork-release/build.md) | `release/8.0.1xx` | Installable Linux x64 SDK tarball built from the VMR's vendored component sources |
| [runtime](https://github.com/marius-bughiu/runtime/blob/release/8.0/.github/fork-release/build.md) | `release/8.0` | Linux x64 .NET runtime tarball, runtime/host/reference packs, selected `System.*` libraries |
| [aspnetcore](https://github.com/marius-bughiu/aspnetcore/blob/release/8.0/.github/fork-release/build.md) | `release/8.0` | Linux x64 shared framework tarball for a compatible .NET runtime, framework packs, JsonPatch, MVC NewtonsoftJson and gRPC JSON transcoding libraries |
| [sdk](https://github.com/marius-bughiu/sdk/blob/release/8.0.1xx/.github/fork-release/build.md) | `release/8.0.1xx` | SDK toolset ZIP for installer assembly, container build package, ApiCompat tool and task |
| [installer](https://github.com/marius-bughiu/installer/blob/release/8.0.1xx/.github/fork-release/build.md) | `release/8.0.1xx` | Windows x64 SDK installer EXE and SDK ZIP assembled from pinned components |
| [NuGet.Client](https://github.com/marius-bughiu/NuGet.Client/blob/net8-servicing/.github/fork-release/build.md) | `net8-servicing` | Windows NuGet.exe, command-line package and client libraries including NuGet.Protocol |
| [diagnostics](https://github.com/marius-bughiu/diagnostics/blob/net8-servicing/.github/fork-release/build.md) | `net8-servicing` | Linux x64 framework-dependent archives and NuGet tools for counters, gcdump, stack and trace, plus Microsoft.Diagnostics.NETCore.Client |

## Build and inspect a candidate

1. Commit the intended servicing changes and product versions on the indicated branch. Change the package version before publishing changed contents under an existing package ID. The release tag labels the commit. The build obtains binary and package versions from the component's build settings.
2. In **Actions → Build fork artifacts → Run workflow**, select the servicing branch. Use `operation=validate` to check the build entry points and pack, restore and run the test consumer. Use `operation=build` for a product build. After a successful build, copy the numeric ID from the end of its Actions run URL.
3. In **Actions → Publish fork release → Run workflow**, select the same branch. Enter the build run ID, a release tag such as `forever-clr-8.0.35.1`, and `destination=preview`. The workflow checks the build's origin, successful attempt and commit. It also checks for an existing GitHub tag or release that would conflict.
4. Open the publish run summary and download its `prepared-release-<attempt>` artifact. Check `inventory.json` for the expected source commit, filenames and SHA-256 digests. Under `files/`, check archives or installers against `SHA256SUMS`. Inspect the prepared package IDs and dependencies under `github-packages/` and `nuget-org/`. The Actions artifacts have seven-day retention.

An assembly build uses the inputs defined in its own checkout. For a component fix to reach the Linux SDK tarball, integrate its reviewed source into the VMR. For the Windows SDK, update the installer's component package and blob inputs to the reviewed builds and check the versions recorded from the finished ZIP. The individual component guides identify their build inputs and smoke checks.

## Choose a destination

| Publish input | Result |
| --- | --- |
| `preview` | Saves the prepared artifact and inventory in the Actions run for inspection. |
| `github` | Pushes selected packages under their original IDs to the owner's GitHub Packages feed. Uploads the files, checksum list and inventory to a GitHub Release on the build commit. |
| `nuget-org` | Pushes the eligible libraries, command-line packages and tools with the configured prefix. Archive-only candidates have no nuget.org publication job. |
| `all` | Runs both GitHub and nuget.org publication jobs. Each reports its own outcome. |

Dispatch **Publish fork release** again with the reviewed build run ID, tag and branch, and select the intended destination. The workflow reads the package prefix from the repository settings. GitHub release assets are verified before the workflow makes the draft public. The GitHub Packages service index is `https://nuget.pkg.github.com/marius-bughiu/index.json`. Consumers using the original package IDs from multiple feeds can configure NuGet package source mapping to select the intended source.

## Enable nuget.org publication

1. All seven forks have the Actions repository variables `NUGET_PREFIX=Forever` and `NUGET_USER=marius.bughiu`. The workflow inserts the dot between the prefix and the original package ID. Check the preview inventory for `Forever.NuGet.Protocol` from NuGet.Client or `Forever.dotnet-trace` from diagnostics.
2. The runtime, aspnetcore, sdk, NuGet.Client and diagnostics forks have the `nuget-publish` GitHub Actions environment. Before publishing, check the selected fork's environment and repository variables under **Settings**.
3. In the `marius.bughiu` account's **Trusted Publishing** settings on nuget.org, check for a policy with GitHub owner `marius-bughiu`, the selected repository, workflow file `fork-publish.yml` and environment `nuget-publish`. Add the policy if it is missing. Confirm the account and policy permit the intended package IDs and operations, including first publication when needed. The workflow exchanges its GitHub identity token for a short-lived push key. [NuGet trusted publishing documentation](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)

The public packages carry the fork repository and source commit in their metadata. Dependencies on other prefixed packages in the same candidate use their new IDs. Dependencies supplied by other repositories or external feeds keep their declared IDs. The `Forever.` prefix applies to NuGet package IDs. The assemblies retain their original identities, so a project references the package `Forever.NuGet.Protocol` and loads the assembly `NuGet.Protocol`. Similarly, installing `Forever.dotnet-trace` provides the `dotnet-trace` command. Runtime and targeting packs keep the IDs used by the SDK and are available through the GitHub Packages destination.

## Resume a partial publication

Start another publish dispatch with the same build run ID, tag, prefix and destination while the build artifact is retained. The GitHub release can resume a matching draft with missing assets. A published release must already have the complete matching asset set. On an existing package ID/version, the workflow verifies the registry's package contents before accepting a duplicate. Different contents require a new version and build. For an `all` run, check both publishing jobs and retry only the destination that needs work. An expired candidate requires a new successful product build and preview.
