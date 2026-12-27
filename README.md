# Forever CLR for .NET 8

Forever CLR is an independent, open-source project that backports applicable security fixes to .NET 8 after Microsoft support ended on November 10, 2026. This repository integrates the component sources and is the home for downloads and release notes. The project keeps the .NET 8 target framework and upstream assembly names. [Microsoft support lifecycle](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)

## Downloads and packages

- **Installers and archives.** Each [Forever CLR release](https://github.com/marius-bughiu/dotnet/releases) lists its platforms, component versions, checksums and resolved advisories.
- **NuGet.org.** Look for the `Forever.` package prefix and publisher `marius.bughiu`. For example, `Forever.NuGet.Protocol` provides the `NuGet.Protocol` assembly. [Publisher profile](https://www.nuget.org/profiles/marius.bughiu)
- **GitHub Packages.** The fork feed serves original package IDs, including the .NET, ASP.NET Core, and Windows Desktop runtime packs used by self-contained `win-x64` builds. Its NuGet v3 source is `https://nuget.pkg.github.com/marius-bughiu/index.json`. [GitHub Packages feed instructions](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry)

## Try the SDK alongside an existing installation

Use a separate folder for the first run. You can check the toolchain without changing `PATH`, running an installer or editing a project's `global.json`.

1. Open the [latest release](https://github.com/marius-bughiu/dotnet/releases/latest) and download **one SDK archive** and `SHA256SUMS` from the same release. The examples below use [8.0.1160](https://github.com/marius-bughiu/dotnet/releases/tag/forever-8.0.1160). For another release, use its filenames and versions.
2. Check the archive with `Get-FileHash -Algorithm SHA256 <file>` in PowerShell or `sha256sum <file>` on Linux. Compare the entire hash with the line for that filename in `SHA256SUMS`. Stop if it differs or is missing. This checks file integrity. See the [signing policy](#code-signing-policy) for publisher information.
3. Extract the archive into an empty folder outside your project, open a terminal there and use the local executable below.

| Target | SDK archive for 8.0.1160 | Check the SDK | List included runtimes |
| --- | --- | --- | --- |
| Windows x64, PowerShell | `installer--dotnet-sdk-8.0.134-forever.1160-win-x64.zip` | `.\dotnet.exe --list-sdks` | `.\dotnet.exe --list-runtimes` |
| CentOS 9 x64, Bash | `dotnet--dotnet-sdk-8.0.134-forever.1160-centos.9-x64.tar.gz` | `./dotnet --list-sdks` | `./dotnet --list-runtimes` |

Expect SDK `8.0.134-forever.1160` and both `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` at `8.0.1160`. The Windows ZIP also includes `Microsoft.WindowsDesktop.App` at that version. Check that the paths point into the folder you just extracted. A runtime archive contains no SDK. The `sdk--dotnet-toolset-internal` asset is for assembling the distribution.

Before using the SDK in a project, run the same executable by its full path with `--version` from the project directory. If SDK selection fails, check [the version and prerelease setting](#release-versions) in any applicable `global.json`. To finish the trial, close processes using the extracted folder and remove that folder.

## Support development

If you rely on Forever CLR, [sponsor Marius on GitHub](https://github.com/sponsors/marius-bughiu) to help maintain the builds and regression tests. Sponsorship is optional. For a build problem, include the release tag, archive name, OS and expected and actual versions in a [project issue](https://github.com/marius-bughiu/dotnet/issues). Omit local paths, private feeds and credentials.

## Code signing policy

The Windows x64 SDK installer in release `8.0.1160` is unsigned. For future releases, the project intends to sign the installer EXE and its embedded WiX Burn engine through SignPath.io, using a certificate issued to SignPath Foundation. Signing depends on acceptance into the Foundation’s open-source program. Each signed release will identify its publisher and provide the installer SHA-256. [SignPath.io](https://about.signpath.io/) · [SignPath Foundation](https://signpath.org/) · [Windows installer signing procedure](https://github.com/marius-bughiu/installer/blob/release/8.0.1xx/.github/fork-release/windows-candidate.md#code-signing)

Marius Bughiu is the project maintainer, code reviewer and signing approver. Contributors submit changes for review. Signing requires an authenticated build from the installer servicing branch and explicit approval of each signing request by Marius in SignPath. Maintainers with repository or signing access must use multi-factor authentication. [Maintainer](https://github.com/marius-bughiu) · [SignPath Foundation requirements](https://signpath.org/terms)

**Privacy.** SDK command-line telemetry is disabled by default in Forever CLR builds. Users can opt in by setting `DOTNET_CLI_TELEMETRY_OPTOUT=0`, which allows the SDK to send usage data to Microsoft. Package restore can contact configured NuGet sources, including when a build triggers an implicit restore. [SDK telemetry defaults in the fork](https://github.com/marius-bughiu/sdk/blob/release/8.0.1xx/src/Common/CompileOptions.cs) · [Microsoft telemetry documentation](https://learn.microsoft.com/en-us/dotnet/core/tools/telemetry) · [Microsoft Privacy Statement](https://privacy.microsoft.com/privacystatement) · [NuGet package restore](https://learn.microsoft.com/en-us/nuget/consume-packages/package-restore)

## Release versions

Each stable Microsoft .NET 10 servicing release sets the cadence for one regular Forever CLR release. For .NET `10.0.P`, the Forever runtime, ASP.NET Core and public NuGet packages use `8.0.(1000 + 10 × P + R)`. The release revision `R` starts at 0. Increase it only when a published Forever CLR release needs a correction. CI retries use the same release revision. The dedicated patch range leaves room for Microsoft to issue an exceptional .NET 8 patch on its previous sequence. Applications normally select the highest compatible installed runtime patch. Use separate installation directories to select a distribution explicitly. [Runtime version selection](https://learn.microsoft.com/en-us/dotnet/core/versions/selection)

| Microsoft servicing release | Forever CLR release | Runtime and public package version | GitHub tag |
| --- | --- | --- | --- |
| `10.0.16` | Initial | `8.0.1160` | `forever-8.0.1160` |
| `10.0.16` | First correction, if needed | `8.0.1161` | `forever-8.0.1161` |
| `10.0.17` (example) | Initial | `8.0.1170` | `forever-8.0.1170` |

A version is available once its release appears on the download page. This mapping covers upstream patch numbers 1 through 99 and release revisions 0 through 9. A new upstream major or exhaustion of this range requires a new mapping. [Microsoft .NET 10 release manifest](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json)

**The SDK has its own version.** The fork starts from SDK `8.0.134` in the `1xx` feature band. Distribution `8.0.1160` uses SDK `8.0.134-forever.1160`. To pin it in `global.json`, use the exact SDK version in the release inventory and set `allowPrerelease` to `true`. GitHub Packages records the original-ID component versions separately. [SDK feature bands](https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs) · [SDK selection](https://learn.microsoft.com/en-us/dotnet/core/tools/global-json)

## Security fixes and releases

Track each advisory in the repository that owns the affected code. Review fixes announced for newer .NET versions for applicability to the .NET 8 sources. For each applicable advisory, record the backport commit and test evidence, then verify the fix is present in the shipped component and in any installer or SDK that includes it. Record the evidence for an unaffected component in its issue.

A maintainer triggers each reviewed publication after the whole set is resolved. Each published version has one central GitHub Release that collects the installers, archives, checksums and component inventory. Component builds and previews are available during review. [Release procedure](https://github.com/marius-bughiu/dotnet/blob/release/8.0.1xx/.github/fork-release/README.md)

| Component repository | Contents |
| --- | --- |
| [runtime](https://github.com/marius-bughiu/runtime) | CoreCLR, runtime packs and .NET libraries |
| [aspnetcore](https://github.com/marius-bughiu/aspnetcore) | ASP.NET Core shared framework, packs and libraries |
| [sdk](https://github.com/marius-bughiu/sdk) | SDK toolset, container tools and API compatibility tools |
| [installer](https://github.com/marius-bughiu/installer) | Windows x64 SDK installer and ZIP |
| [NuGet.Client](https://github.com/marius-bughiu/NuGet.Client) | NuGet.exe and NuGet client libraries |
| [diagnostics](https://github.com/marius-bughiu/diagnostics) | Diagnostic tools and client library |

---

## Upstream project documentation

# dotnet/dotnet - Home of the .NET VMR

This repository is a **Virtual Monolithic Repository (VMR)** which includes all the source code and infrastructure needed to build the .NET SDK.

What this means:
- **Monolithic** - a join of multiple repositories that make up the whole product, such as [dotnet/runtime](https://github.com/dotnet/runtime) or [dotnet/sdk](https://github.com/dotnet/sdk).
- **Virtual** - a mirror (not replacement) of product repos where sources from those repositories are synchronized into.

In the VMR, you can find:
- source files of [each product repository](#list-of-components) which are mirrored inside of their respective directories under [`src/`](https://github.com/dotnet/dotnet/tree/main/src),
- tooling that enables [building the whole .NET product from source](https://github.com/dotnet/source-build) on Linux platforms,
- small customizations, in the form of [patches](https://github.com/dotnet/dotnet/tree/main/src/installer/src/SourceBuild/patches), applied on top of the original code to make the build possible,
- *[in future]* E2E tests for the whole .NET product.

Just like the development repositories, the VMR will have a release branch for every feature band (e.g. `release/8.0.1xx-preview1`).
Similarly, VMR's `main` branch will follow `main` branches of product repositories (see [Synchronization Based on Declared Dependencies](src/arcade/Documentation/UnifiedBuild/VMR-Design-And-Operation.md#synchronization-based-on-declared-dependencies)).

More in-depth documentation about the VMR can be found in [VMR Design And Operation](src/arcade/Documentation/UnifiedBuild/VMR-Design-And-Operation.md#layout).
See also [dotnet/source-build](https://github.com/dotnet/source-build) for more information about our whole-product source-build.

## Goals

- The main purpose of the [dotnet/dotnet](https://github.com/dotnet/dotnet) repository is to have all source code necessary to build the .NET product available in one repository and identified by a single commit.
- The VMR also aims to become the place from which we release and service future versions of .NET to reduce the complexity of the product construction process. This should allow our partners and and 3rd parties to easily build, test and modify .NET using their custom infrastructure as well as make the process available to the community.
- Lastly, we hope to solve other problems that the current multi-repo setup brings:
    - Enable the standard [down-/up-stream open-source model](src/arcade/Documentation/UnifiedBuild/VMR-Upstream-Downstream.md).
    - Fulfill requirements of .NET distro builders such as RedHat or Canonical to natively include .NET in their distribution repositories.
    - Simplify scenarios such as client-run testing of bug fixes and improvements. The build should work in an offline environment too for certain platforms.
    - Enable developers to make and test changes spanning multiple repositories.
    - More efficient pipeline for security fixes during the CVE pre-disclosure process.

## Limitations

**This is a work-in-progress.**
There are considerable limitations to what is possible at the moment. For an extensive list of current limitations, please see [Temporary Mechanics](src/arcade/Documentation/UnifiedBuild/VMR-Design-And-Operation.md#temporary-mechanics).  
See the [Unified Build roadmap](src/arcade/Documentation/UnifiedBuild/Roadmap.md) for more details.

### Supported platforms

The VMR only supports .NET 8.0 and higher. Additionally, source-build currently supports Linux only.  
It is expected that Mac and Windows will be supported in the .NET 9.0.

For the latest information about Source-Build support for new .NET versions, please check our [GitHub Discussions page](https://github.com/dotnet/source-build/discussions) for announcements.

### Online build only

Building the product offline is not fully working at the moment. The `--online` switch is needed when building the VMR as not all dependencies are currently built from source.

### Code flow
For the time being, the source code only flows one way - from the development repos into the VMR.
More details on this process:

- [Source Synchronization Process](src/arcade/Documentation/UnifiedBuild/VMR-Design-And-Operation.md#source-synchronization-process)
- [Synchronization Based on Declared Dependencies](src/arcade/Documentation/UnifiedBuild/VMR-Design-And-Operation.md#synchronization-based-on-declared-dependencies)
- [Moving Code and Dependencies between the VMR and Development Repos](src/arcade/Documentation/UnifiedBuild/VMR-Design-And-Operation.md#moving-code-and-dependencies-between-the-vmr-and-development-repos)

We expect the code flow to start working both ways in the .NET 9 timeframe.
See the [Unified Build roadmap](src/arcade/Documentation/UnifiedBuild/Roadmap.md) for more details.

### Contribution

At this time, the VMR will not accept any changes and is a read-only mirror of the development repositories only.
Please, make the changes in the respective development repositories (e.g., [dotnet/runtime](https://github.com/dotnet/runtime) or [dotnet/sdk](https://github.com/dotnet/sdk)) and they will get synchronized into the VMR automatically.

## Dev instructions

Please note that **this repository is a work-in-progress** and there are some usability issues connected to this.
These can be nuisances such as some checked-in files getting modified by the build itself and similar.
For the latest information about Source-Build support, please watch for announcements posted on our [GitHub Discussions page](https://github.com/dotnet/source-build/discussions).

### Prerequisites

The dependencies for building .NET from source can be found [here](https://github.com/dotnet/runtime/blob/main/docs/workflow/requirements/linux-requirements.md).
In case you don't want to / cannot prepare your environment per the requirements, consider [using Docker](#building-using-docker).

### Building

1. **Clone the VMR**

   ```bash
   git clone https://github.com/dotnet/dotnet dotnet-dotnet
   ```

2. **Prep the source to build on your distro**  
   This downloads a .NET SDK and a number of .NET packages needed to build .NET from source.

    ```bash
    cd dotnet-dotnet
    ./prep.sh
    ```

3. **Build the .NET SDK**

    ```bash
    ./build.sh --clean-while-building --online
    ```

    This builds the entire .NET SDK from source.
    The resulting SDK is placed at `artifacts/x64/Release/dotnet-sdk-8.0.100-your-RID.tar.gz`.

    Currently, the `--online` flag is required to allow NuGet restore from online sources during the build.
    This is useful for testing unsupported releases that don't yet build without downloading pre-built binaries from the internet.

    Run `./build.sh --help` to see more information about supported build options.

4. *(Optional)* **Unpack and install the .NET SDK**

    ```bash
    mkdir -p $HOME/dotnet
    tar zxf artifacts/[your-arch]/Release/dotnet-sdk-8.0.100-[your-RID].tar.gz -C $HOME/dotnet
    ln -s $HOME/dotnet/dotnet /usr/bin/dotnet
    ```
    
    To test your source-built SDK, run the following:

    ```bash
    dotnet --info
    ```

### Building using Docker

You can also build the repository using a Docker image which has the required prerequisites inside.
The example below creates a Docker volume named `vmr` and clones and builds the VMR there.

```sh
docker run --rm -it -v vmr:/vmr -w /vmr mcr.microsoft.com/dotnet-buildtools/prereqs:centos-stream9
git clone https://github.com/dotnet/dotnet .
./prep.sh && ./build.sh --online
mkdir -p $HOME/.dotnet
tar -zxf artifacts/x64/Release/dotnet-sdk-8.0.100-centos.9-x64.tar.gz -C $HOME/.dotnet
ln -s $HOME/.dotnet/dotnet /usr/bin/dotnet
```

### Codespaces

You can also utilize [GitHub Codespaces](https://github.com/features/codespaces) where you can find preset containers in this repository.

### Building from released sources

You can also build from sources (and not from a context of a git repository), such as the ones you can acquire from a [dotnet/dotnet release](https://github.com/dotnet/dotnet/releases).
In this case, you need to provide additional information which includes the original repository and commit hash the code was built from so that the SDK can provide a better debugging experience (think the `Step into..` functionality).
Usually, this means the [dotnet/dotnet repository](https://github.com/dotnet/dotnet) together with the commit the release tag is connected to.

In practice, this means that when calling the main build script, you need to provide additional arguments when building outside of a context of a git repository.  
Alternatively, you can also provide a manifest file where this information can be read from. This file (`release.json`) can be found attached with the [dotnet/dotnet release](https://github.com/dotnet/dotnet/releases).

### Synchronizing code into the VMR

Sometimes you want to make a change in a repository and test that change in the VMR. You could of course make the change in the VMR directly (locally, as the VMR is read-only for now) but in case it's already available in your repository, you can synchronize it into the VMR (again locally).

To do this, you can start a [dotnet/dotnet](https://github.com/dotnet/dotnet) Codespace. You will see instructions right when the Codespace starts. Alternatively, you can clone the repository locally and use the `[eng/vmr-sync.sh](../../eng/vmr-sync.sh)` script to do that. Please refer to the documentation in the script for more details.

## List of components

The full list of components synchronized into the VMR is [here (Components.md)](./Components.md).

The repository also contains a [JSON manifest](https://github.com/dotnet/dotnet/blob/main/src/source-manifest.json) listing all components in a machine-readable format.

## Filing Issues

This repo does not accept issues as of now. Please file issues to the appropriate development repos.
For issues with the VMR itself, please use the [source-build repository](https://github.com/dotnet/source-build).

## Useful Links

- Design documentation for the VMR - a set of documents describing the high-level design and the why's and how's
  - [Design and Operation](src/arcade/Documentation/UnifiedBuild/VMR-Design-And-Operation.md)
  - [Upstream/Downstream Relationships](src/arcade/Documentation/UnifiedBuild/VMR-Upstream-Downstream.md)
  - [Code and Build Workflow](src/arcade/Documentation/UnifiedBuild/VMR-Code-And-Build-Workflow.md)
  - [Strategy for Managing External Source Dependencies](src/arcade/Documentation/UnifiedBuild/VMR-Strategy-For-External-Source.md)
- [.NET Source-Build](https://github.com/dotnet/source-build)
- [What is .NET](https://dotnet.microsoft.com)

## .NET Foundation

.NET Runtime is a [.NET Foundation](https://www.dotnetfoundation.org/projects) project.

## License

.NET is licensed under the [MIT](LICENSE.TXT) license.
