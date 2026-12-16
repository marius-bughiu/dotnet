#!/usr/bin/env bash
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"
stage=${RELEASE_STAGE:?Set RELEASE_STAGE to an empty absolute directory}
[[ "$stage" == /* && -d "$stage" && -z "$(ls -A -- "$stage")" ]] || {
    echo "Expected an empty, absolute RELEASE_STAGE directory." >&2
    exit 1
}
[[ "$(uname -s)-$(uname -m)" == Linux-x86_64 ]] || {
    echo "This source build targets native Linux x64." >&2
    exit 1
}

# Build the source under src/ at this checkout. Prerequisites and dependency
# versions come from the VMR's own prep script and source-build graph.
./prep.sh
./build.sh --clean-while-building --online

shopt -s nullglob
archives=(artifacts/x64/Release/dotnet-sdk-8.0.*-x64.tar.gz)
if (( ${#archives[@]} != 1 )); then
    echo "Expected one freshly built Linux x64 SDK tarball in artifacts/x64/Release." >&2
    exit 1
fi

archive="$(pwd)/${archives[0]}"
format_packages=(artifacts/obj/x64/Release/blob-feed/packages/dotnet-format.8.*.nupkg)
if (( ${#format_packages[@]} != 1 )); then
    echo "Expected one dotnet-format package from the current source build." >&2
    exit 1
fi
python3 .github/fork-release/verify-sdk-payloads.py "$archive" --format-package "${format_packages[0]}"
if [[ -f eng/ForeverRelease.props ]]; then
    read -r expected_runtime sdk_suffix expected_nuget nuget_assembly_build < <(python3 - <<'PYTHON'
import xml.etree.ElementTree as ET
props = ET.parse('eng/ForeverRelease.props')
print(*(props.findtext('.//' + tag) for tag in
        ('ForeverRuntimeVersion', 'ForeverSdkVersionSuffix', 'ForeverNuGetPackageVersion',
         'ForeverNuGetAssemblyBuildNumber')))
PYTHON
    )
else
    expected_runtime=''
    sdk_suffix=''
    expected_nuget=''
fi
template_test="$(pwd)/.github/fork-release/test-web-templates.py"
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
(
    cd "$scratch"
    mkdir sdk
    tar -xzf "$archive" -C sdk
    export DOTNET_ROOT="$scratch/sdk"
    export DOTNET_CLI_HOME="$scratch/cli-home"
    for notice in '2021 csFastFloat authors' '2012-2016, Yann Collet' 'License notice for ICU' \
        '1995-2016 International Business Machines' 'Copyright 2006-2011, the V8 project authors'; do
        grep -F "$notice" "$DOTNET_ROOT/ThirdPartyNotices.txt" > /dev/null
    done
    export DOTNET_MULTILEVEL_LOOKUP=0
    export DOTNET_NOLOGO=1
    export DOTNET_CLI_TELEMETRY_OPTOUT=1
    dotnet="$DOTNET_ROOT/dotnet"
    "$dotnet" --info
    [[ "$("$dotnet" --version)" == 8.0.* ]]
    "$dotnet" --list-runtimes > runtimes.txt
    grep -Eq '^Microsoft\.NETCore\.App 8\.0\.' runtimes.txt
    grep -Eq '^Microsoft\.AspNetCore\.App 8\.0\.' runtimes.txt
    if [[ -n "$expected_runtime" ]]; then
        sdk_version=$("$dotnet" --version)
        [[ "$sdk_version" == 8.0.134-"$sdk_suffix" ]]
        grep -Fq "Microsoft.NETCore.App $expected_runtime " runtimes.txt
        grep -Fq "Microsoft.AspNetCore.App $expected_runtime " runtimes.txt
        for library in System.IO.Compression System.Net.Security System.Net.Sockets System.Text.Json; do
            test -s "$DOTNET_ROOT/shared/Microsoft.NETCore.App/$expected_runtime/$library.dll"
        done
        for library in Microsoft.AspNetCore.Server.Kestrel.Core Microsoft.AspNetCore.SignalR.Core Microsoft.AspNetCore.Mvc.Core; do
            test -s "$DOTNET_ROOT/shared/Microsoft.AspNetCore.App/$expected_runtime/$library.dll"
        done
        python3 - "$DOTNET_ROOT/sdk/$sdk_version" "$expected_nuget" <<'PYTHON'
import json
from pathlib import Path
import sys
sdk = Path(sys.argv[1])
libraries = json.loads((sdk / 'dotnet.deps.json').read_text())['libraries']
for name in ('NuGet.Configuration', 'NuGet.Credentials', 'NuGet.Packaging', 'NuGet.Protocol', 'NuGet.Versioning'):
    assert (sdk / (name + '.dll')).stat().st_size
    assert name + '/' + sys.argv[2] in libraries, (name, sys.argv[2])
PYTHON
    fi
    # Compile an app against the bundled targeting packs with no network restore.
    "$dotnet" new console -f net8.0 -o smoke --no-restore
    printf '%s\n' '<configuration><packageSources><clear /></packageSources></configuration>' > NuGet.Config
    smoke_args=()
    if [[ -n "$expected_runtime" ]]; then
        cat > smoke/Program.cs <<'CSHARP'
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

string executablePath = Path.GetFullPath(args[2]);
if (Environment.ProcessPath != executablePath)
    throw new InvalidOperationException($"Apphost process path was {Environment.ProcessPath}, expected {executablePath}.");
Console.WriteLine("Verified the installed native apphost reports its own path.");

string sdkHome = args[0];
Version expectedVersion = Version.Parse(args[1]);
string[] assemblyNames = ["NuGet.Configuration", "NuGet.Credentials", "NuGet.Packaging",
                          "NuGet.Protocol", "NuGet.Versioning"];
foreach (string assemblyName in assemblyNames)
{
    string fileName = assemblyName + ".dll";
    if (!File.Exists(Path.Combine(sdkHome, fileName)))
        throw new FileNotFoundException($"Missing {fileName} in the SDK root.");
    foreach (string file in Directory.EnumerateFiles(sdkHome, fileName, SearchOption.AllDirectories))
    {
        AssemblyName identity = AssemblyName.GetAssemblyName(file);
        if (identity.Name != assemblyName || identity.Version != expectedVersion ||
            Convert.ToHexString(identity.GetPublicKeyToken() ?? []) != "31BF3856AD364E35")
            throw new InvalidOperationException($"Unexpected NuGet assembly identity for {file} ({identity.FullName}).");
    }
}
Console.WriteLine($"Verified the original NuGet assembly version {expectedVersion} across the SDK.");

string formatter = Path.Combine(sdkHome, "DotnetTools", "dotnet-format", "dotnet-format.dll");
AssemblyName formatterIdentity = AssemblyName.GetAssemblyName(formatter);
if (formatterIdentity.Version != Version.Parse("8.1.13.7407") ||
    Convert.ToHexString(formatterIdentity.GetPublicKeyToken() ?? []) != "31BF3856AD364E35" ||
    FileVersionInfo.GetVersionInfo(formatter).FileVersion != "8.1.13.7407")
    throw new InvalidOperationException($"Unexpected SDK formatter assembly or file version: {formatterIdentity.FullName}.");

Assembly packaging = Assembly.LoadFrom(Path.Combine(sdkHome, "NuGet.Packaging.dll"));
MethodInfo createFile = packaging.GetType("NuGet.Packaging.NuGetExtractionFileIO", throwOnError: true)!
    .GetMethod("CreateFile", BindingFlags.Static | BindingFlags.NonPublic)!;
string extracted = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
try
{
    using (FileStream stream = (FileStream)createFile.Invoke(null, [extracted])!)
    {
        const int getDescriptorFlags = 1;
        const int closeOnExec = 1;
        int flags = GetFileControlFlags(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), getDescriptorFlags);
        if (flags < 0 || (flags & closeOnExec) == 0)
            throw new InvalidOperationException("The shipped NuGet extraction stream did not set close-on-exec.");
        stream.WriteByte(42);
    }
    if (!File.ReadAllBytes(extracted).AsSpan().SequenceEqual(new byte[] { 42 }))
        throw new InvalidOperationException("The shipped NuGet extraction stream did not preserve written content.");
}
finally { File.Delete(extracted); }
Console.WriteLine("Verified normal extraction and close-on-exec in the packaged NuGet client.");

[DllImport("libc", EntryPoint = "fcntl")]
static extern int GetFileControlFlags(int fd, int command);
CSHARP
        smoke_args=("$DOTNET_ROOT/sdk/$sdk_version" "${expected_nuget%%-*}.$nuget_assembly_build" "$scratch/smoke/bin/Debug/net8.0/smoke")
    fi
    "$dotnet" restore smoke --configfile "$scratch/NuGet.Config"
    "$dotnet" build smoke --no-restore -p:UseAppHost=true
    "$scratch/smoke/bin/Debug/net8.0/smoke" "${smoke_args[@]}"

    # Start an ordinary web application using the installed shared framework.
    "$dotnet" new web -f net8.0 -o web --no-restore
    cat > web/Program.cs <<'CSHARP'
var builder = WebApplication.CreateBuilder(args);
await using var app = builder.Build();
app.Urls.Add("http://127.0.0.1:0");
app.MapGet("/", () => "Forever CLR");
await app.StartAsync();
using var client = new HttpClient();
if (await client.GetStringAsync(app.Urls.Single()) != "Forever CLR")
    throw new InvalidOperationException("The installed ASP.NET Core framework returned an unexpected response.");
await app.StopAsync();
CSHARP
    "$dotnet" restore web --configfile "$scratch/NuGet.Config"
    "$dotnet" run --project web --no-restore --no-launch-profile
    python3 "$template_test" "$dotnet"
)

mkdir "$stage/files"
cp -- "$archive" "$stage/files/"
