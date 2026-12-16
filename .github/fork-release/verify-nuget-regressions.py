"""Run ordinary NuGet regressions against the exact assemblies in an assembled SDK."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from xml.etree import ElementTree

HOOK_SOURCE = '''
using System;
using System.IO;
using System.Reflection;

public static class StartupHook
{
    public static void Initialize()
    {
        AppDomain.CurrentDomain.AssemblyLoad += (_, args) => Record(args.LoadedAssembly);
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            Record(assembly);
    }

    private static void Record(Assembly assembly)
    {
        if (assembly.IsDynamic || assembly.GetName().Name is not ("NuGet.Configuration" or "NuGet.Protocol"))
            return;
        string? prefix = Environment.GetEnvironmentVariable("FOREVER_NUGET_LOAD_TRACE");
        if (prefix is not null && assembly.Location.Length > 0)
            File.AppendAllLines(prefix + Environment.ProcessId + ".txt", [assembly.Location]);
    }
}
'''

TESTS = {
    "mapping": ("NuGet.Configuration.Test", "NuGet.Configuration",
                "FullyQualifiedName~PackageSourceMappingCultureTests|FullyQualifiedName~SearchTreeTest",
                "PackageSourceMappingCultureTests.RetainsEverySourceForWinningPattern", 4),
    "credentials": ("NuGet.Protocol.Tests", "NuGet.Protocol",
                    "FullyQualifiedName~PackageSourceCredentialScopeTests.DnsLookupUsesCanonicalHost|"
                    "FullyQualifiedName~PackageSourceCredentialScopeTests.IpLookupRequiresSameAddressSchemeAndEffectivePort|"
                    "FullyQualifiedName~PackageSourceCredentialScopeTests.HandlerScopesCredentialLookupToSourceOrigin",
                    "PackageSourceCredentialScopeTests.HandlerScopesCredentialLookupToSourceOrigin", 4),
}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def command(program, args, *, cwd, env=None):
    subprocess.run([str(program), *map(str, args)], cwd=cwd, env=env, check=True)


def verify(args, work):
    build = Path(shutil.which(args.build_dotnet) or args.build_dotnet).resolve(strict=True)
    tested = Path(shutil.which(args.test_dotnet) or args.test_dotnet).resolve(strict=True)
    source = args.source.resolve(strict=True)
    product = args.sdk_directory.resolve(strict=True)
    sdk_config = source / "global.json"
    original_config = sdk_config.read_bytes()
    path = source / "test/NuGet.Core.Tests"
    hook = work / "hook"
    hook.mkdir()
    (hook / "Hook.csproj").write_text(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
        '<Nullable>enable</Nullable></PropertyGroup></Project>', encoding="utf-8")
    (hook / "StartupHook.cs").write_text(HOOK_SOURCE, encoding="utf-8")

    original = original_config.decode("utf-8-sig")
    if original.count('"allowPrerelease": true') != 1:
        raise ValueError("Unexpected NuGet.Client SDK configuration")
    pinned = '"version": ' + json.dumps(args.build_sdk) + ',\n    "allowPrerelease": false'
    sdk_config.write_text(original.replace('"allowPrerelease": true', pinned), encoding="utf-8")
    try:
        (hook / "global.json").write_text(json.dumps({"sdk": {"version": args.build_sdk}}), encoding="utf-8")
        command(build, ["build", hook / "Hook.csproj", "-o", hook / "out"], cwd=hook)
        for group in args.group:
            project, library, filter_expression, required_test, minimum = TESTS[group]
            project_root = path / project
            command(build, ["build", project_root / (project + ".csproj"),
                           "-p:NETCoreTargetFramework=net8.0", "-p:TargetFrameworksExe=net8.0",
                           "-p:TargetFrameworksExeForSigning=net8.0",
                           "-p:BuildNumber=3", "-p:NuGetAudit=false"], cwd=source)
            output = project_root / "bin/Debug/net8.0"
            exact = output / (library + ".dll")
            shipping = product / exact.name
            for dll in output.glob("NuGet.*.dll"):
                candidate = product / dll.name
                if candidate.is_file():
                    shutil.copyfile(candidate, dll)
            if digest(exact) != digest(shipping):
                raise ValueError(f"{library} did not receive the exact packaged assembly")

            run_home = work / group
            run_home.mkdir()
            (run_home / "global.json").write_text(json.dumps({"sdk": {
                "version": args.test_sdk, "rollForward": "disable", "allowPrerelease": True}}), encoding="utf-8")
            env = dict(os.environ, DOTNET_ROOT=str(tested.parent), DOTNET_MULTILEVEL_LOOKUP="0",
                       DOTNET_STARTUP_HOOKS=str(hook / "out/Hook.dll"),
                       FOREVER_NUGET_LOAD_TRACE=str(run_home / "assembly-load-"))
            command(tested, ["vstest", output / (project + ".dll"),
                             f"--TestCaseFilter:{filter_expression}", f"--ResultsDirectory:{run_home}",
                             "--Logger:trx;LogFileName=results.trx"], cwd=run_home, env=env)
            trace = {Path(line).resolve() for log in run_home.glob("assembly-load-*.txt")
                     for line in log.read_text(encoding="utf-8").splitlines()}
            if exact.resolve() not in trace or digest(exact) != digest(shipping):
                raise ValueError(f"The {group} test host did not load the packaged {library} assembly")
            results = ElementTree.parse(run_home / "results.trx").findall(".//{*}UnitTestResult")
            matches = sum(required_test in result.get("testName", "") for result in results)
            if matches < minimum or any(result.get("outcome") != "Passed" for result in results):
                raise ValueError(f"{group} required cases were not all executed successfully")
            print(f"{group}: {len(results)} tests passed against {library} SHA-256 {digest(shipping)}")
    finally:
        sdk_config.write_bytes(original_config)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, required=True, help="Checkout of the reviewed NuGet.Client source")
    parser.add_argument("--sdk-directory", type=Path, required=True, help="Directory holding the SDK's NuGet DLLs")
    parser.add_argument("--build-dotnet", default="dotnet", help="Stock .NET 8 build host")
    parser.add_argument("--build-sdk", default="8.0.134", help="Exact stock build SDK version")
    parser.add_argument("--test-dotnet", required=True, help="Candidate dotnet host")
    parser.add_argument("--test-sdk", required=True, help="Exact SDK version for the test host")
    parser.add_argument("--group", nargs="+", choices=TESTS, default=list(TESTS))
    with tempfile.TemporaryDirectory() as work:
        verify(parser.parse_args(), Path(work))
