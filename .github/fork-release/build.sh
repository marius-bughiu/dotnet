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
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
(
    cd "$scratch"
    mkdir sdk
    tar -xzf "$archive" -C sdk
    export DOTNET_ROOT="$scratch/sdk"
    export DOTNET_CLI_HOME="$scratch/cli-home"
    export DOTNET_MULTILEVEL_LOOKUP=0
    export DOTNET_NOLOGO=1
    export DOTNET_CLI_TELEMETRY_OPTOUT=1
    dotnet="$DOTNET_ROOT/dotnet"
    "$dotnet" --info
    [[ "$("$dotnet" --version)" == 8.0.* ]]
    "$dotnet" --list-runtimes > runtimes.txt
    grep -Eq '^Microsoft\.NETCore\.App 8\.0\.' runtimes.txt
    grep -Eq '^Microsoft\.AspNetCore\.App 8\.0\.' runtimes.txt
    # Compile an app against the bundled targeting packs with no network restore.
    "$dotnet" new console -f net8.0 -o smoke --no-restore
    printf '%s\n' '<configuration><packageSources><clear /></packageSources></configuration>' > NuGet.Config
    "$dotnet" restore smoke --configfile "$scratch/NuGet.Config"
    "$dotnet" run --project smoke --no-restore
)

mkdir "$stage/files"
cp -- "$archive" "$stage/files/"
