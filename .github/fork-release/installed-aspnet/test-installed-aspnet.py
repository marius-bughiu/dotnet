"""Run named ASP.NET source fixtures against the assemblies in an installed Forever CLR SDK."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

# Exact Dec 2026 servicing commit containing the reviewed original test methods.
SOURCE = '39cafd2241b658ab1eeebef7cfe486c3e5c0c55e'
VERSION = '8.0.1160'
# test project, product assembly, test class/method, expected xUnit theory rows
CASES = {
    '2': ('src/Identity/test/Identity.Test/Microsoft.AspNetCore.Identity.Test.csproj',
          'Microsoft.Extensions.Identity.Core',
          'Microsoft.AspNetCore.Identity.Test.UpperInvariantLookupNormalizerTest.NormalizationCompatibilityOptionAppliesToNamesAndEmails', 6),
    '3': ('src/Mvc/Mvc.Formatters.Xml/test/Microsoft.AspNetCore.Mvc.Formatters.Xml.Test.csproj',
          'Microsoft.AspNetCore.Mvc.Formatters.Xml',
          'Microsoft.Extensions.DependencyInjection.XmlSerializerMvcOptionsSetupTest.XmlSerializerValidationSkipsChildrenOfConcreteXmlNodesAndReportsOtherErrors', 1),
    '6': ('src/Servers/Kestrel/Core/test/Microsoft.AspNetCore.Server.Kestrel.Core.Tests.csproj',
          'Microsoft.AspNetCore.Server.Kestrel.Core',
          'Microsoft.AspNetCore.Server.Kestrel.Core.Tests.StreamRequestBodyDataRateLimiterTest.TracksOnlyAwaitingReadsAcrossHeartbeatBoundaries', 2),
    '7': ('src/Components/Server/test/Microsoft.AspNetCore.Components.Server.Tests.csproj',
          'Microsoft.AspNetCore.Components.Server',
          'Microsoft.AspNetCore.Components.Web.Rendering.RemoteRendererTest.RetiredBatchReturnsBufferAfterBothSendsComplete', 4),
    '8': ('src/Mvc/test/Mvc.IntegrationTests/Microsoft.AspNetCore.Mvc.IntegrationTests.csproj',
          'Microsoft.AspNetCore.Mvc.Core',
          'Microsoft.AspNetCore.Mvc.IntegrationTests.CollectionModelBinderIntegrationTest.CollectionModelBinder_ValidatesBothAddressesAfterNormalizingTheirIndexes', 1),
    '9': ('src/SignalR/common/Http.Connections/test/Microsoft.AspNetCore.Http.Connections.Tests.csproj',
          'Microsoft.AspNetCore.Http.Connections',
          'Microsoft.AspNetCore.Http.Connections.Tests.HttpConnectionDispatcherTests.StatefulReconnectCompletesPreviousPipeAndSendsOnReplacement', 1),
}


def digest(path):
    value = hashlib.sha256()
    with Path(path).open('rb') as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b''):
            value.update(chunk)
    return value.hexdigest()


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def verify_trx(path, method, count):
    tree = ET.parse(path)
    definitions = {}
    for unit in tree.findall('.//{*}TestDefinitions/{*}UnitTest'):
        test = unit.find('{*}TestMethod')
        definitions[unit.attrib['id']] = test.attrib['className'] + '.' + test.attrib['name']
    results = tree.findall('.//{*}UnitTestResult')
    require(len(results) == count, f'{method}: expected {count} cases, found {len(results)}')
    names = []
    for row in results:
        name = row.attrib['testName']
        require(definitions.get(row.attrib['testId']) == method and row.attrib['outcome'] == 'Passed',
                f'Unexpected test or outcome: {name} {row.attrib["outcome"]}')
        names.append(name)
    require(len(set(names)) == count, 'Duplicate xUnit case results in TRX')
    return names


def check_host(directory, test_assembly, installed_product, local_product, corelib):
    reports = list(directory.glob('testhost-*.json'))
    require(len(reports) == 1, f'Expected one test host witness; found {reports}')
    items = json.loads(reports[0].read_text())
    for allowed in ([test_assembly], [installed_product, local_product], [corelib]):
        wanted = allowed[0]
        rows = [r for r in items if Path(r['path']).name == wanted.name]
        require(bool(rows), f'Test host did not load {wanted.name}')
        for row in rows:
            require(Path(row['path']).resolve() in [p.resolve() for p in allowed] and
                    row['sha256'] == digest(wanted), f'Unexpected module: {row}')
    return items


def compile_hook(bootstrap, source, tmp, env):
    # The source repository selects its existing .NET 8 bootstrap SDK through global.json.
    version = subprocess.check_output([bootstrap, '--version'], cwd=source, env=env, text=True).strip()
    require(version.startswith('8.'), f'Bootstrap must be a .NET 8 SDK, got {version}')
    sdks = subprocess.check_output([bootstrap, '--list-sdks'], cwd=source, env=env, text=True)
    sdk = next(Path(line.partition('[')[2].rstrip(']')) / version for line in sdks.splitlines()
               if line.split()[0] == version)
    refs = sorted((sdk.parent.parent / 'packs/Microsoft.NETCore.App.Ref').glob('8.0.*/ref/net8.0'))
    require(bool(refs), 'Missing .NET 8 reference pack in the bootstrap SDK')
    output = tmp / 'InstalledAssemblyProbe.dll'
    args = [bootstrap, 'exec', sdk / 'Roslyn/bincore/csc.dll', '-nologo', '-target:library',
            '-out:' + str(output), '-nullable:enable']
    args.extend('-reference:' + str(dll) for dll in sorted(refs[-1].glob('*.dll')))
    args.append(Path(__file__).with_name('InstalledAssemblyProbe.cs').resolve())
    subprocess.run(args, cwd=source, env=env, check=True)
    return output, sdk / 'vstest.console.dll'


def run(args):
    source, installed, results = args.aspnet_source.resolve(), args.sdk_root.resolve(), args.results.resolve()
    require(subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=source, text=True).strip() == SOURCE,
            f'Check out ASP.NET test source {SOURCE}')
    require(not subprocess.check_output(['git', 'status', '--porcelain', '--untracked-files=no'], cwd=source),
            'ASP.NET test source has modified tracked files')
    results.mkdir(parents=True, exist_ok=True)
    require(not any(results.iterdir()), 'Pass an empty results directory to prevent stale test evidence')
    bootstrap = args.bootstrap_dotnet.resolve()
    candidate = installed / ('dotnet.exe' if os.name == 'nt' else 'dotnet')
    framework = installed / 'shared/Microsoft.AspNetCore.App' / VERSION
    corelib = installed / 'shared/Microsoft.NETCore.App' / VERSION / 'System.Private.CoreLib.dll'
    require(all(p.is_file() for p in [bootstrap, candidate, corelib]), 'Incomplete SDK paths')
    env = dict(os.environ, DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1',
               YARN_IGNORE_ENGINES='true')  # Matches the .NET 8 ASP.NET regression workflows.
    cases = args.issues.split(',')
    require(cases and len(set(cases)) == len(cases) and all(i in CASES for i in cases), 'Unknown/duplicate issue')
    subprocess.run([bootstrap, 'msbuild', 'eng/tools/GenerateFiles/GenerateFiles.csproj', '-restore',
                    '-t:GenerateDirectoryBuildFiles'], cwd=source, env=env, check=True)
    subprocess.run([bootstrap, 'build', 'eng/tools/RepoTasks/RepoTasks.csproj', '-c', 'Release'], cwd=source, env=env, check=True)
    report = {}
    with tempfile.TemporaryDirectory() as work:
        tmp = Path(work).resolve()
        hook, vstest = compile_hook(bootstrap, source, tmp, env)
        for issue in cases:
            project, product, method, count = CASES[issue]
            name = Path(project).stem
            subprocess.run([bootstrap, 'build', project, '-c', 'Debug', '-m:2'], cwd=source, env=env, check=True)
            test_bin = source / 'artifacts/bin' / name / 'Debug/net8.0'
            with tempfile.TemporaryDirectory(dir=tmp) as test_dir:
                # The ASP.NET source tests use project references. Replace app-local platform DLLs in
                # an isolated fixture copy and observe the actual modules selected by VSTest's child.
                tests = Path(test_dir) / 'tests'
                shutil.copytree(test_bin, tests)
                for local in tests.glob('*.dll'):
                    sibling = framework / local.name
                    if sibling.is_file():
                        shutil.copyfile(sibling, local)
                dll, installed_product = tests / (name + '.dll'), framework / (product + '.dll')
                local_product = tests / installed_product.name
                require(dll.is_file() and local_product.is_file() and digest(local_product) == digest(installed_product),
                        f'Expected an overlaid app-local {product}')
                out = results / ('aspnetcore-' + issue)
                out.mkdir()
                test_env = dict(env, DOTNET_ROOT=str(installed), DOTNET_HOST_PATH=str(candidate),
                                DOTNET_ROOT_X64=str(installed), DOTNET_MULTILEVEL_LOOKUP='0',
                                DOTNET_STARTUP_HOOKS=str(hook), FOREVER_TEST_ASSEMBLY=name,
                                FOREVER_PRODUCT_ASSEMBLY=product, FOREVER_TEST_RECEIPTS=str(out))
                subprocess.run([candidate, 'exec', vstest, dll, '--TestCaseFilter:FullyQualifiedName=' + method,
                                '--Logger:trx;LogFileName=cases.trx', '--ResultsDirectory:' + str(out)],
                               cwd=tmp, env=test_env, check=True)
                loaded = check_host(out, dll, installed_product, local_product, corelib)
                names = verify_trx(out / 'cases.trx', method, count)
                report[issue] = dict(fixture_source=SOURCE, method=method, passed=names, assembly=str(installed_product),
                                     sha256=digest(installed_product), loaded=loaded)
                print(f'ASP.NET #{issue}: {len(names)} passed using {installed_product} ({digest(installed_product)})', flush=True)
                (results / 'installed-aspnet.json').write_text(json.dumps(report, indent=2) + '\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--aspnet-source', type=Path, required=True)
    parser.add_argument('--sdk-root', type=Path, required=True, help='Extracted or installed Forever CLR SDK root with its own dotnet host')
    parser.add_argument('--bootstrap-dotnet', type=Path, required=True, help='Upstream build SDK with the ASP.NET global.json SDK installed')
    parser.add_argument('--results', type=Path, required=True)
    parser.add_argument('--issues', default=','.join(CASES), help='Comma-separated ASP.NET issue numbers (2,3,6,7,8,9)')
    run(parser.parse_args())
