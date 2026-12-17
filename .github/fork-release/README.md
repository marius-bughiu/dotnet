# Releasing Forever CLR for .NET 8

Run one command in the central repository to publish a reviewed servicing train. It stages both NuGet feeds using each fork’s publishing identity and publishes one GitHub Release in `marius-bughiu/dotnet` after every backend succeeds. The launcher uses Python 3.9 or later and a current GitHub CLI signed in with Actions dispatch and read access on all seven repositories and release write access on the central repository. The CLI must report the run URL for `gh workflow run`. The two registries obtain credentials inside GitHub Actions. [Release versions](../../README.md#release-versions)

```bash
python3 .github/fork-release/train.py check 10.0.16
python3 .github/fork-release/train.py publish 10.0.16
```

The first command is read-only. The second is the single manual publication trigger. The **Check Forever CLR release train** Action also runs the read-only check or its tests. A blocked check reports the tracker URLs and missing candidates.

## Record the release evidence

Use `10.0.16` as the train selector for the initial `8.0.1160` release. If a published backport needs a correction, use `10.0.16-r1` for `8.0.1161`. Commit the plan at `.github/fork-release/trains/<selector>.json` on the central servicing branch. Record the actual Microsoft version under `upstream` and the Forever CLR digit under `revision`. A correction requires the preceding published revision, a reviewed set of advisories and a new set of candidates. A newer regular release supersedes older trains. [First train plan](trains/10.0.16.json)

- The gate reads Microsoft’s stable .NET 9, 10 and 11 release metadata for the servicing interval. The .NET 10 cadence begins after Microsoft’s final .NET 8 release on November 10, 2026. Each earlier published .NET 10 servicing update in that interval needs its own central release. Each candidate source must descend from its component in the preceding Forever CLR release.
- Keep the `net8-servicing` issue label on tracked advisories. For each issue, record `id`, its canonical component `issue` URL and a reviewed `disposition`. The gate requires every upstream advisory ID and checks all seven components for open or newly closed labeled trackers. The existing `backport-candidate`, `likely-unaffected` and `needs-assessment` labels identify triage work. They do not close a release blocker. [Runtime trackers](https://github.com/marius-bughiu/runtime/issues?q=label%3Anet8-servicing) · [ASP.NET Core trackers](https://github.com/marius-bughiu/aspnetcore/issues?q=label%3Anet8-servicing) · [NuGet trackers](https://github.com/marius-bughiu/NuGet.Client/issues?q=label%3Anet8-servicing) · [Diagnostics trackers](https://github.com/marius-bughiu/diagnostics/issues?q=label%3Anet8-servicing)
- For a fixed advisory, close its tracker after review and use `"disposition": "fixed"`. Include the full repair `commit`, a successful servicing-branch Actions run URL in `test`, its exact `job` and `step`, an immutable GitHub file link in `test_source`, and a `coverage` description explaining how the test exercises the fix. Each affected integrated product needs the same evidence under `integrations`, keyed by repository. Runtime, ASP.NET Core and SDK changes feed the central VMR and installer. NuGet.Client changes also feed the SDK. The gate checks run and step conclusions, source links and commit ancestry. The reviewer determines whether the test demonstrates the security property and covers the shipped product.
- For an unaffected advisory, close the tracker after review and use `"disposition": "unaffected"`. Include a reason under `rationale` and an immutable component file URL under `source`. The gate verifies that the file exists at a commit included in the candidate.

## Prepare candidates

| Repository and build instructions | Servicing branch | Principal outputs |
| --- | --- | --- |
| [dotnet](https://github.com/marius-bughiu/dotnet/blob/release/8.0.1xx/.github/fork-release/build.md) | `release/8.0.1xx` | Installable Linux x64 SDK tarball built from the VMR's vendored component sources |
| [runtime](https://github.com/marius-bughiu/runtime/blob/release/8.0/.github/fork-release/build.md) | `release/8.0` | Linux x64 .NET runtime tarball, runtime/host/reference packs, selected `System.*` libraries |
| [aspnetcore](https://github.com/marius-bughiu/aspnetcore/blob/release/8.0/.github/fork-release/build.md) | `release/8.0` | Linux x64 shared framework tarball for a compatible .NET runtime, framework packs, JsonPatch, MVC NewtonsoftJson and gRPC JSON transcoding libraries |
| [sdk](https://github.com/marius-bughiu/sdk/blob/release/8.0.1xx/.github/fork-release/build.md) | `release/8.0.1xx` | SDK toolset ZIP for installer assembly, container build package, ApiCompat tool and task |
| [installer](https://github.com/marius-bughiu/installer/blob/release/8.0.1xx/.github/fork-release/build.md) | `release/8.0.1xx` | Windows x64 SDK installer EXE and SDK ZIP, plus a native IIS module companion |
| [NuGet.Client](https://github.com/marius-bughiu/NuGet.Client/blob/release/8.0/.github/fork-release/build.md) | `release/8.0` | Windows NuGet.exe, command-line package and client libraries including NuGet.Protocol |
| [diagnostics](https://github.com/marius-bughiu/diagnostics/blob/release/8.0/.github/fork-release/build.md) | `release/8.0` | Linux x64 framework-dependent archives and NuGet tools for counters, gcdump, stack and trace, plus Microsoft.Diagnostics.NETCore.Client |

1. Integrate and test the fixes on their component branches, the VMR and downstream assemblies. Stamp the native runtime and SDK outputs using the [release version policy](../../README.md#release-versions).
2. Run each component’s **Build fork artifacts** with `operation=build`. Use **Publish fork release** in `preview` mode with its numeric `build_run`, the canonical `release_tag`, and the train selector as `train_version`. Omitting `train_version` gives an ordinary baseline preview useful for development. Train previews additionally verify native product versions and prepare the public packages for the mapped distribution version.
3. Inspect the prepared artifact’s `inventory.json`, archives, package IDs and dependencies. For each of the seven `candidates` entries in the plan, record the numeric `build` and `preview` run IDs and the SHA-256 of the precise `inventory.json` bytes in `inventory_sha256`. For example, compute the digest with `shasum -a 256 inventory.json`. Build and preview artifacts are retained for seven days. The canonical plan commit is the latest commit on the central servicing branch that changed this train’s JSON.
4. Run the read-only check, then use the single publication command above. It downloads and checks all seven approved inventories and payloads before dispatching registry jobs. Each component rechecks the plan and its checksum before a push. If a tracker reopens, an artifact expires or a version differs, the gate reports the blocker.

For each signed installer, set `candidates.installer.authenticode_signer` in the reviewed plan to the full certificate subject approved for the project. Get it from the approved SignPath configuration and compare it with the signer reported by Windows. The gate checks the final EXE SHA-256 and compares the build’s Windows verification receipt with the preview inventory. It requires valid timestamped signatures on both the EXE and the embedded engine from that subject. Certificate renewals can retain the same subject. A subject change needs review in the new plan. The unsigned installer exception applies to the published `8.0.1160` inventory only. [Code signing policy](../../README.md#code-signing-policy)

## Packages and downloads

The five package-producing forks use `NUGET_PREFIX=Forever`, `NUGET_USER=marius.bughiu` and the branch-restricted `nuget-publish` environment. Their nuget.org trusted-publisher policies bind the owner, repository, `fork-publish.yml`, environment and allowed package IDs. The original-ID packages go to the owner's GitHub Packages feed. Public packages carry the `Forever.` prefix, the Forever CLR project link and original assembly identities. The public train’s package versions follow the central version policy. [NuGet trusted publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)

The installer consumes the serviced [WinForms](https://github.com/marius-bughiu/winforms) and [Windows Desktop](https://github.com/marius-bughiu/windowsdesktop) components through pinned transport builds. The IIS companion archive includes its own deployment instructions.

The central release includes component-prefixed installer/archive names, checksums, seven inventories and `train-index.json` with source, test evidence, build, preview and package references. Registry operations are individually visible as they succeed. After a partial backend failure, retry the same publication command with the approved artifacts. Matching existing package contents and a matching draft can be resumed. A checksum conflict requires a reviewed resolution. The central release becomes public only after successful backend results and a complete, verified asset set.
