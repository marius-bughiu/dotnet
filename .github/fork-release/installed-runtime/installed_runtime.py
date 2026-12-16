"""Run the runtime fork's existing ordinary tests with the actual installed framework."""
import argparse
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import xml.etree.ElementTree as ET
import zipfile


VERSION = '8.0.1160'
FIXED_QUIC = '914c99b84a6eecbac72c0c8a94ec73ceec89ee821475a14fa1dec7c0bf02decb'
WINDOWS = os.name == 'nt'
PLATFORM = 'windows' if WINDOWS else 'linux'
TFM = 'net8.0-windows' if WINDOWS else 'net8.0-unix'
OPTIONAL = {1:'System.Formats.Cbor', 4:'System.Security.Cryptography.Cose', 5:'System.Net.Http.WinHttpHandler'}
BITS = 'shared/Microsoft.NETCore.App/' + VERSION + '/'
TESTS = Path('src/libraries')
SECURITY = 'System.Net.Security/tests/FunctionalTests/System.Net.Security.Tests.csproj'
STEP = 'Verify installed runtime advisory contracts'


def group(ids, path, tfm, methods, minimum, binaries, properties=()):
    return dict(issues=ids, path=path, tfm=tfm, methods=methods, minimum=minimum, binaries=binaries, properties=properties)


def cases():
    common = [
        group([3], 'System.IO.Compression/tests/System.IO.Compression.Tests.csproj', TFM,
              ['StoredEntry_StopsAtDeclaredLength', 'CompressedDataLength_RespectsCompressionMethod',
               'Zip64SingleField_', 'Zip64ExtendedFields_'], 18, ['System.IO.Compression.dll']),
        group([8], SECURITY, TFM,
              ['EndpointBinding_RequiresAuthenticatedStream','EndpointBinding_MatchesOnBothEndsOfServerAuthenticatedStream',
               'EndpointBinding_MutualTlsUsesServerCertificateAfterCallerDisposal',
               'SslStream_NegotiateClientCertificate_IsMutuallyAuthenticatedCorrect'], 6, ['System.Net.Security.dll']),
        group([10], 'System.Text.Json/tests/System.Text.Json.Tests/System.Text.Json.Tests.csproj','net8.0',
              ['UnmappedPropertyCache_', 'MappedPropertyCache_LongNamesCanUseFastLookup', 'FlagsNameCache_HonorsLengthBoundary'],
              12, ['System.Text.Json.dll'])]
    if WINDOWS:
        return common + [
            group([7], 'System.Net.Sockets/tests/FunctionalTests/System.Net.Sockets.Tests.csproj', TFM,
                  ['NativePacketMemory_IsUnpinnedAfterCompletion', 'NativePacketMemory_CleanupLeavesBufferListOwnershipIntact'],
                  2, ['System.Net.Sockets.dll']),
            group([9,11], 'System.Net.Quic/tests/FunctionalTests/System.Net.Quic.Functional.Tests.csproj', TFM,
                  ['QuicStreamTests.BasicTest'], 1, ['System.Net.Quic.dll','System.Net.Security.dll','msquic.dll'])]
    return common + [
        group([2], 'System.Security.Cryptography/tests/System.Security.Cryptography.Tests.csproj', TFM,
              ['DelegatedOcspResponder_ValidStatusWithAdditionalChainCandidate',
               'System.Security.Cryptography.X509Certificates.Tests.RevocationTests.DynamicRevocationTests.NothingRevoked'],
              26, ['System.Security.Cryptography.dll','libSystem.Security.Cryptography.Native.OpenSsl.so'], ['-p:TestScope=outerloop']),
        group([6], SECURITY, TFM, ['NegotiateAuthenticationKerberosTest.Loopback_Success',
              'NegotiateAuthenticationKerberosTest.RemoteIdentity_WithPac_HasSidClaims'],
              2, ['System.Net.Security.dll','libSystem.Net.Security.Native.so'])]


def require(condition, message):
    if not condition: raise ValueError(message)


def digest(stream):
    h = hashlib.sha256()
    for chunk in iter(lambda: stream.read(1024 * 1024), b''): h.update(chunk)
    return h.hexdigest()


def filehash(path):
    with open(path, 'rb') as f: return digest(f)


def verify_payload(archive, modules):
    names, deps, hashes = set(), set(), {}
    def member(name, op):
        name = name.replace('\\','/').removeprefix('./')
        names.add(name)
        if name.endswith('.deps.json'):
            with op() as f: data=f.read()
            deps.update(k.split('/')[0].casefold() for k in json.loads(data).get('libraries', {}))
            if name.startswith(BITS): hashes[name[len(BITS):]]=hashlib.sha256(data).hexdigest()
        elif name.startswith(BITS):
            with op() as f: hashes[name[len(BITS):]] = digest(f)
    if zipfile.is_zipfile(archive):
        with zipfile.ZipFile(archive) as z:
            for entry in z.infolist():
                if not entry.is_dir(): member(entry.filename, lambda: z.open(entry))
    else:
        with tarfile.open(archive, 'r|gz') as t:
            for entry in t:
                if entry.isfile(): member(entry.name, lambda:t.extractfile(entry))
    require(modules <= hashes.keys(), f'Distribution missing required framework files: {modules - hashes.keys()}')
    return names, deps, hashes


def verify_installed(root, expected):
    framework=root/BITS
    files={p.relative_to(framework).as_posix():p for p in framework.rglob('*') if p.is_file()}
    require(files.keys()==expected.keys(), 'Installed runtime and canonical archive have different file lists: '
            f'{sorted(files.keys() ^ expected.keys())}')
    for name,p in files.items():
        require(filehash(p)==expected[name], f'Installed runtime differs from canonical archive: {name}')


def open_quic(path):
    require(filehash(path)==FIXED_QUIC, 'Unexpected x64 Schannel MsQuic 2.5.14 payload')
    pe=subprocess.check_output(['powershell','-NoProfile','-NonInteractive','-Command',
        '[Diagnostics.FileVersionInfo]::GetVersionInfo($env:FOREVER_QUIC_DLL).FileVersion'],
        env={**os.environ,'FOREVER_QUIC_DLL':str(path)},text=True).strip()
    require(re.match(r'^2\.5\.14(?:[. +-]|$)',pe),f'Unexpected Windows MsQuic version: {pe}')
    print(f'Verified installed Windows x64 Schannel MsQuic {pe}',flush=True)
    library=ctypes.CDLL(str(path))
    library.MsQuicOpenVersion.argtypes=[ctypes.c_uint32,ctypes.POINTER(ctypes.c_void_p)]
    library.MsQuicOpenVersion.restype=ctypes.c_int32
    library.MsQuicClose.argtypes=[ctypes.c_void_p]
    library.MsQuicClose.restype=None
    table=ctypes.c_void_p()
    result=library.MsQuicOpenVersion(2,ctypes.byref(table))
    require(result>=0 and table.value, f'Installed MsQuic API v2 open failed: {result}')
    library.MsQuicClose(table)


def run_suite(g, root, source, scratch, hook, expected):
    project=source/TESTS/g['path']
    assembly=project.stem
    folder=scratch/('_'.join(map(str,g['issues'])));folder.mkdir()
    observations=folder/'observed'; observations.mkdir()
    filter_='|'.join('FullyQualifiedName~'+name for name in g['methods'])
    # The initial hook build bootstraps the repository's pinned CLI. Invoke its
    # executable directly on Windows so cmd.exe cannot split the VSTest filter
    # at its logical OR characters when dotnet.cmd forwards its arguments.
    launcher=source/'dotnet.sh'
    if WINDOWS:
        cli_dir=(source/'artifacts/toolset/sdk.txt').read_text(encoding='utf-8-sig').strip()
        launcher=Path(cli_dir)/'dotnet.exe'
        require(launcher.is_file(), f'Pinned repository CLI not found: {launcher}')
    references=scratch/'compiler-references'
    # Apply the hook only to VSTest's testhost. The build also runs compiler
    # processes on earlier frameworks that cannot load a net8 observation hook.
    template=ET.parse(source/'eng/testing/.runsettings')
    configuration=template.find('RunConfiguration')
    require(configuration is not None, 'Missing repository VSTest configuration')
    # The repository's default testhost is *also* a binary placement directory.
    # Override only VSTest's host executable, leaving all build outputs in the checkout.
    host=configuration.find('DotNetHostPath')
    require(host is not None and host.text=='$$DOTNETHOSTPATH$$', 'Unexpected repository testhost template')
    host.text=str(root/('dotnet.exe' if WINDOWS else 'dotnet'))
    environment=ET.SubElement(configuration,'EnvironmentVariables')
    for key,value in {'DOTNET_ROOT':root,'DOTNET_ROOT_X64':root,'DOTNET_MULTILEVEL_LOOKUP':'0',
                      'DOTNET_STARTUP_HOOKS':hook,'FOREVER_TEST_RECEIPTS':observations,'FOREVER_TEST_ASSEMBLY':assembly}.items():
        ET.SubElement(environment,key).text=str(value)
    settings=folder/'observed.runsettings'
    template.write(settings, encoding='utf-8', xml_declaration=True)
    args=[str(launcher), 'test',str(project),'-c','Release','-f',g['tfm'],'-p:UseLocalTargetingRuntimePack=false',
          '-p:MicrosoftNetCoreAppRefPackRefDir='+str(references)+os.sep,
          '-p:RunSettingsInputFilePath='+str(settings),
          *g['properties'],'--filter',filter_,'--results-directory',str(folder),'--logger','trx;LogFileName=tests.trx']
    subprocess.run(args,cwd=source,check=True)
    results=ET.parse(folder/'tests.trx').findall('.//{*}UnitTestResult')
    tests=[r.get('testName') for r in results]
    require(len(tests)>=g['minimum'] and all(r.get('outcome')=='Passed' for r in results), f'Incomplete tests: {tests}')
    for name in g['methods']: require(any(name in t for t in tests), f'Missing selected fixture: {name}')
    observed={}
    for file in observations.glob('*.json'):
        p=json.loads(file.read_text())
        require(p['framework']==VERSION and Path(p['corelib']).resolve()==(root/BITS/'System.Private.CoreLib.dll').resolve(),f"Wrong test host runtime: {p['corelib']}")
        for fn in p['files']:
            path=Path(fn)
            if path.name not in g['binaries']: continue
            require(path.resolve()==(root/BITS/path.name).resolve(), f'Unexpected testhost copy of {path.name}: {path}')
            observed[path.name]=filehash(path)
            require(observed[path.name]==expected[path.name], f'Loaded image differs from canonical archive: {path.name}')
    require(set(observed)==set(g['binaries']), f'Missing loaded product images: {set(g["binaries"])-observed.keys()}')
    return {'status':'passed','tests':tests,'test_count':len(tests),'loaded_sha256':observed}


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    for key in ['root','source','archive','out']: parser.add_argument('--'+key,type=Path,required=True)
    parser.add_argument('--exe',type=Path);parser.add_argument('--exe-sha256')
    for key in ['archive-sha256','runtime-stamp','fixture-sha','build-sha','build-run']: parser.add_argument('--'+key,required=True)
    a=parser.parse_args()
    require(WINDOWS or sys.platform.startswith('linux'),'The two candidate SDK targets are Linux and Windows')
    root,source,archive,out=[p.resolve() for p in (a.root,a.source,a.archive,a.out)]
    source_sha=subprocess.check_output(['git','rev-parse','HEAD'],cwd=source,text=True).strip()
    require(source_sha==a.fixture_sha and re.fullmatch('[a-f0-9]{40}',source_sha),'Fixture checkout does not match expected source')
    require(re.fullmatch('[a-f0-9]{40}',a.runtime_stamp) and re.fullmatch('[a-f0-9]{40}',a.build_sha),'Invalid source pins')
    require(re.fullmatch(r'https://github\.com/marius-bughiu/(installer|dotnet)/actions/runs/[0-9]+',a.build_run),'Expected canonical distribution build URL')
    require(a.build_run.split('/')[4]==('installer' if WINDOWS else 'dotnet'),'Unexpected distribution repository')
    require(filehash(archive)==a.archive_sha256,'Archive digest mismatch')
    if WINDOWS:
        require(a.exe and a.exe_sha256 and filehash(a.exe)==a.exe_sha256,'Expected the exact installer EXE for this Windows installation')
    require((root/BITS/'.version').read_text(encoding='utf-8-sig').splitlines()[:2]==[a.runtime_stamp,VERSION],'Wrong installed runtime stamp')
    suites=cases()
    modules={'System.Private.CoreLib.dll','.version'}|{name for g in suites for name in g['binaries']}
    if not WINDOWS: modules.add('System.Net.Sockets.dll')
    names,deps,hashes=verify_payload(archive,modules)
    verify_installed(root,hashes)
    rows={}
    basenames={Path(name).name.casefold() for name in names}
    for issue,id_ in OPTIONAL.items():
        require(id_.casefold()+'.dll' not in basenames and id_.casefold() not in deps,f'{id_} unexpectedly present: needs package-specific test')
        rows[str(issue)]={'status':'out-of-scope','reason':f'{id_} is a separately staged package absent from this SDK archive and dependency manifests.'}
    if WINDOWS:
        for i,file,reason in [(2,'libSystem.Security.Cryptography.Native.OpenSsl.so','OpenSSL revocation shim'),(6,'libSystem.Net.Security.Native.so','Unix GSS PAL')]:
            require(file.casefold() not in basenames,f'Unexpected {file} in the Windows SDK')
            rows[str(i)]={'status':'out-of-scope','reason':f'The Windows SDK uses the Windows provider and omits the {reason}.'}
        open_quic(root/BITS/'msquic.dll')
    else:
        rows['7']={'status':'out-of-scope','reason':'The corrected asynchronous socket ownership implementation is Windows-specific.'}
        require('msquic.dll' not in basenames,'Unexpected Windows Schannel MsQuic in Linux SDK')
        for i in [9,11]: rows[str(i)]={'status':'out-of-scope','reason':'The Linux SDK does not contain the Windows Schannel MsQuic binary.'}
    with tempfile.TemporaryDirectory() as temp:
        scratch=Path(temp).resolve()
        references=root/'packs/Microsoft.NETCore.App.Ref'/VERSION/'ref/net8.0'
        require((references/'System.Runtime.dll').is_file(), 'Missing installed reference pack')
        shutil.copytree(references,scratch/'compiler-references')
        hookdir=scratch/'hook-source'; hookdir.mkdir()
        for name in ['StartupHook.cs','LoadedRuntime.csproj']: shutil.copy2(Path(__file__).with_name(name),hookdir/name)
        (hookdir/'NuGet.Config').write_text('<configuration><packageSources><clear/></packageSources></configuration>')
        wrapper=source/('dotnet.cmd' if WINDOWS else 'dotnet.sh')
        subprocess.run([str(wrapper),'build',str(hookdir/'LoadedRuntime.csproj'),'-c','Release','-o',str(scratch/'hook')],cwd=source,check=True)
        if not WINDOWS:
            app=scratch/'sockets'; app.mkdir()
            shutil.copy2(Path(__file__).with_name('UnixSockets.cs'),app/'Program.cs')
            (app/'Scope.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>')
            shutil.copy2(hookdir/'NuGet.Config',app/'NuGet.Config')
            subprocess.run([str(wrapper),'build',str(app/'Scope.csproj'),'-c','Release','-o',str(app/'bin')],cwd=source,check=True)
            subprocess.run([str(root/'dotnet'),'exec','--fx-version',VERSION,str(app/'bin/Scope.dll'),str(root/BITS),VERSION],
                           env={**os.environ,'DOTNET_ROOT':str(root),'DOTNET_ROOT_X64':str(root),'DOTNET_MULTILEVEL_LOOKUP':'0'},check=True,timeout=60)
            rows['7']['tests']=['Unix SocketAsyncContext present, Windows send-packet state absent, one-byte loopback send']
            rows['7']['loaded_sha256']={'System.Net.Sockets.dll':hashes['System.Net.Sockets.dll']}
        for g in suites:
            result=run_suite(g,root,source,scratch,scratch/'hook/LoadedRuntime.dll',hashes)
            verify_installed(root,hashes)
            for i in g['issues']: rows[str(i)]=result
            print(f'Runtime issues {g["issues"]} passed {result["test_count"]} installed-product cases',flush=True)
    require(set(rows)==set(map(str,range(1,12))),'Missing runtime applicability record')
    result={'platform':PLATFORM,'step':STEP,'version':VERSION,'runtime_stamp':a.runtime_stamp,'fixture_sha':source_sha,
            'distribution_build':a.build_run,'distribution_sha':a.build_sha,'archive_sha256':a.archive_sha256,'exe_sha256':a.exe_sha256,
            'consumer_repository':os.getenv('GITHUB_REPOSITORY'),'consumer_run':os.getenv('GITHUB_RUN_ID'),'consumer_sha':os.getenv('GITHUB_SHA'),
            'installed_framework_sha256':hashes,'issues':rows}
    out.parent.mkdir(parents=True,exist_ok=True)
    out.write_text(json.dumps(result,indent=2)+'\n')
    print(f'Wrote installed {PLATFORM} runtime evidence to {out}',flush=True)


if __name__=='__main__': main()
