#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
set -euo pipefail

library=$1
product_target=$2
tests=$3
test_target=$4
filter=$5
minimum_cases=$6

./dotnet.sh --version
project="src/libraries/$library/src/$library.csproj"
sdk=$(./dotnet.sh msbuild "$project" -nologo -getProperty:NetCoreRoot | tail -n 1)
version=$("$sdk/dotnet" --list-runtimes | awk '$1 == "Microsoft.NETCore.App" && $2 ~ /^8\.0\.[0-9]+$/ { print $2 }' | sort -V | tail -1)
test -n "$version"
# Runtime-only updates can be newer than the SDK's installed reference pack.
references=$(printf '%s\n' "$sdk"/packs/Microsoft.NETCore.App.Ref/8.0.*/ref/net8.0 |
    awk '/\/8\.0\.[0-9]+\/ref\/net8\.0$/' | sort -V | tail -n 1)
if [[ ! -f "$references/System.Runtime.dll" ]]; then
    echo "Missing installed .NET 8 reference assemblies under $sdk/packs" >&2
    exit 1
fi
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
results_root="$PWD/artifacts/TestResults/${tests##*/}"
mkdir -p "$results_root"
results=$(mktemp -d "$results_root/backport.XXXXXXXX")
host="$scratch/host"
framework="$host/shared/Microsoft.NETCore.App/$version"
mkdir -p "$framework"
cp "$sdk/dotnet" "$host"
cp -a "$sdk/host" "$host"
cp -a "$sdk/shared/Microsoft.NETCore.App/$version/." "$framework/"
props=(-c Release -p:UseLocalTargetingRuntimePack=false "-p:MicrosoftNetCoreAppRefPackRefDir=$references/" "-p:NetCoreAppCurrentTestHostPath=$host/")
./dotnet.sh build "$project" -f "$product_target" "${props[@]}"
product="artifacts/bin/$library/Release/$product_target/$library.dll"
cp "$product" "$framework/"
./dotnet.sh test "src/libraries/$library/tests/$tests.csproj" -f "$test_target" "${props[@]}" --filter "$filter" --results-directory "$results" --logger 'trx;LogFileName=focused.trx'
# Out-of-band libraries load from the test application's directory. Verify their bytes too.
appcopy="artifacts/bin/${tests##*/}/Release/$test_target/$library.dll"
if [[ -f "$appcopy" ]]; then cmp "$product" "$appcopy"; fi
python3 - "$results/focused.trx" "$minimum_cases" <<'PYTHON'
import sys
import xml.etree.ElementTree as ET

results = ET.parse(sys.argv[1]).findall(".//{*}UnitTestResult")
if len(results) < int(sys.argv[2]) or any(item.get("outcome") != "Passed" for item in results):
    raise SystemExit("Required focused cases must all execute and pass")
print(f"{len(results)} focused cases passed")
PYTHON
