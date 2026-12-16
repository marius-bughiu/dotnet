"""Validate the version identities built into Forever CLR release archives."""
import json
from pathlib import Path
import re
import struct
import subprocess
import tarfile
import tempfile
import zipfile
from xml.etree import ElementTree as ET


# Public IDs staged by the seven component builds. Dependencies can cross repository boundaries.
TRAIN_PACKAGES = {
    "runtime": ("System.Formats.Cbor", "System.Net.Http.WinHttpHandler", "System.Security.Cryptography.Cose"),
    "aspnetcore": ("Microsoft.AspNetCore.Grpc.JsonTranscoding", "Microsoft.AspNetCore.JsonPatch",
                   "Microsoft.AspNetCore.Mvc.NewtonsoftJson"),
    "sdk": ("Microsoft.DotNet.ApiCompat.Task", "Microsoft.DotNet.ApiCompat.Tool", "Microsoft.NET.Build.Containers"),
    "NuGet.Client": ("NuGet.Build.Tasks", "NuGet.CommandLine", "NuGet.Commands", "NuGet.Common",
                     "NuGet.Configuration", "NuGet.Credentials", "NuGet.DependencyResolver.Core", "NuGet.Frameworks",
                     "NuGet.LibraryModel", "NuGet.PackageManagement", "NuGet.Packaging", "NuGet.Packaging.Core",
                     "NuGet.ProjectModel", "NuGet.Protocol", "NuGet.Resolver", "NuGet.Versioning"),
    "diagnostics": ("Microsoft.Diagnostics.NETCore.Client", "dotnet-counters", "dotnet-gcdump", "dotnet-stack", "dotnet-trace"),
}


def parse_train(train):
    match = re.fullmatch(r'(10\.0\.([1-9][0-9]?))(?:-r([1-9]))?', train)
    if not match:
        raise ValueError('Expected 10.0.P or 10.0.P-rN, with patch 1–99 and correction revision 1–9.')
    return match[1], int(match[2]), int(match[3] or 0)


def train_product_version(train):
    _, patch, revision = parse_train(train)
    return f'8.0.{1000 + 10 * patch + revision}'


def source_properties(root, component, name):
    if root is None:
        raise ValueError('A train preview requires the source checkout for its build commit')
    path = root / ('src/' + name if component == 'dotnet' else '') / 'eng/Versions.props'
    properties = ET.parse(path)
    msbuild = '{http://schemas.microsoft.com/developer/msbuild/2003}'
    if properties.getroot().tag == msbuild + 'Project':
        # Read the same MSBuild property names from the original and SDK-style formats.
        for element in properties.iter():
            if element.tag.startswith(msbuild):
                element.tag = element.tag[len(msbuild):]
    return properties


def sdk_baseline(root, component):
    if component in ('dotnet', 'installer'):
        props = source_properties(root, component, 'installer')
        base = '{}.{}.{}{}'.format(*(props.findtext('.//' + key) for key in ('VersionMajor','VersionMinor','VersionSDKMinor','VersionFeature')))
    else:
        base = source_properties(root, component, 'sdk').findtext('.//VersionPrefix')
    if not re.fullmatch(r'8\.0\.1[0-9]{2}', base or ''):
        raise ValueError(f'Unsupported source SDK baseline {base}')
    return base


def require_equal(actual, expected, what):
    if actual != expected:
        raise ValueError(f'{what}: expected {expected}, found {actual}')


def verify_burn_bundle(exe, sdk, runtime):
    # Use the Burn section's declared UX container, not strings from an EXE or its name.
    with exe.open('rb') as binary:
        if binary.read(2) != b'MZ':
            raise ValueError('Expected a Windows installer executable')
        binary.seek(0x3c); pe = int.from_bytes(binary.read(4), 'little'); binary.seek(pe)
        header = binary.read(24)
        if header[:4] != b'PE\x00\x00':
            raise ValueError('Missing installer PE header')
        count, optional = struct.unpack_from('<H', header, 6)[0], struct.unpack_from('<H', header, 20)[0]
        binary.seek(optional, 1)
        sections = [binary.read(40) for _ in range(count)]
        burn = next(s for s in sections if s[:8] == b'.wixburn')
        binary.seek(struct.unpack_from('<I', burn, 20)[0]); info = binary.read(52)
        magic, version = struct.unpack_from('<II', info)
        offset = struct.unpack_from('<I', info, 24)[0]
        form, containers, size = struct.unpack_from('<III', info, 40)
        if magic != 0x00f14300 or version != 2 or form != 1 or containers < 1 or not 0 < size <= 16*1024*1024:
            raise ValueError('Unsupported WiX Burn UX container')
        binary.seek(offset); cab = binary.read(size)
        if len(cab) != size or cab[:4] != b'MSCF':
            raise ValueError('Incomplete installer manifest cabinet')
    # 7-Zip is installed on the Ubuntu preparation runner. Burn stores its manifest as file 0.
    with tempfile.TemporaryDirectory() as tmp:
        cabinet = Path(tmp)/'ux.cab'; cabinet.write_bytes(cab)
        xml = subprocess.check_output(['7z','x','-so','-tcab',str(cabinet),'0'])
    manifest = ET.fromstring(xml)
    require_equal(manifest.tag.split('}')[-1], 'BurnManifest', 'installer manifest')
    versions = {v.get('Id'):v.get('Value') for v in manifest.findall('{*}Variable')}
    for key, value in {'DOTNETSDKVERSION': sdk, 'DOTNETRUNTIMEVERSION': runtime, 'ASPNETCOREVERSION': runtime}.items():
        require_equal(versions.get(key), value, 'installer ' + key)


def verify_layout(archive, paths, binaries, layouts):
    """Stream only version/dependency manifests. Never execute release payloads during prepare."""
    found = {}
    def inspect(name, size, read):
        if name.startswith('./'):
            name = name[2:]
        for prefix, version in layouts.items():
            if name.startswith(prefix + '/') and len(name.split('/')) > len(prefix.split('/'))+1:
                observed = name[len(prefix)+1:].split('/',1)[0]
                require_equal(observed, version, prefix + ' layout')
        if name not in paths and name not in binaries:
            return
        if name in found or size <= 0:
            raise ValueError('Duplicate or empty product entry: ' + name)
        if name in binaries:
            found[name] = True
            return
        if size > 8*1024*1024:
            raise ValueError('Oversized product manifest: ' + name)
        data = read()
        if name.endswith('.deps.json'):
            keys = json.loads(data)['libraries']
            if paths[name] not in keys:
                raise ValueError(f'{name} does not describe {paths[name]}')
        else:
            lines = data.decode('utf-8-sig').splitlines()
            require_equal(lines[1] if len(lines)>1 else None, paths[name], name)
        found[name] = True
    if archive.suffix == '.zip':
        with zipfile.ZipFile(archive) as z:
            for entry in z.infolist():
                if not entry.is_dir(): inspect(entry.filename, entry.file_size, lambda: z.read(entry))
    else:
        with tarfile.open(archive, 'r|gz') as tar:
            for entry in tar:
                if entry.isfile(): inspect(entry.name, entry.size, lambda: tar.extractfile(entry).read())
    missing = (set(paths)|binaries) - found.keys()
    if missing:
        raise ValueError('Missing versioned product entries: ' + ', '.join(sorted(missing)))


def verify_iis_companion(archive):
    modules = {'aspnetcorev2.dll', 'aspnetcorev2_inprocess.dll', 'aspnetcorev2_outofprocess.dll'}
    schema = 'aspnetcore_schema_v2.xml'
    expected = modules | {schema, 'LICENSE.txt', 'THIRD-PARTY-NOTICES.txt', 'README.md'}
    with zipfile.ZipFile(archive) as package:
        entries = package.infolist()
        require_equal(sorted(entry.filename for entry in entries), sorted(expected), 'IIS companion layout')
        for entry in entries:
            if not 0 < entry.file_size <= 16 * 1024 * 1024:
                raise ValueError(f'Invalid IIS companion entry size for {entry.filename}')
        for name in sorted(modules):
            data = package.read(name)
            if len(data) < 64 or data[:2] != b'MZ':
                raise ValueError(f'{name} is missing the DOS header')
            offset = int.from_bytes(data[0x3c:0x40], 'little')
            if data[offset:offset + 6] != b'PE\x00\x00\x64\x86':
                raise ValueError(f'{name} is not a Windows x64 module')
        config = ET.fromstring(package.read(schema))
        section = config.find(".//sectionSchema[@name='system.webServer/aspNetCore']")
        if section is None:
            raise ValueError('IIS companion lacks its ASP.NET Core module schema')


def verify_products(component, files, source_root, runtime):
    if component not in {'runtime','aspnetcore','sdk','installer','dotnet'}:
        return
    files = {f.name:f for f in files if f.parent.name == 'files'}
    sdk = None
    if component in {'sdk','installer','dotnet'}:
        sdk = sdk_baseline(source_root,component) + '-forever.' + runtime.split('.')[-1]
    if component in {'runtime','dotnet'}:
        props = source_properties(source_root,component,'runtime')
        require_equal(props.findtext('.//ProductVersion'),runtime,'runtime source ProductVersion')
    if component in {'aspnetcore','dotnet'}:
        props = source_properties(source_root,component,'aspnetcore')
        ver = '.'.join(props.findtext('.//AspNetCore'+part+'Version') or '' for part in ('Major','Minor','Patch'))
        require_equal(ver,runtime,'ASP.NET Core source version')
    names = {'runtime':f'dotnet-runtime-{runtime}-linux-x64.tar.gz',
             'aspnetcore':f'aspnetcore-shared-framework-{runtime}-linux-x64.tar.gz',
             'sdk':f'dotnet-toolset-internal-{sdk}.zip','installer':f'dotnet-sdk-{sdk}-win-x64.zip'}
    rid = 'win-x64' if component == 'installer' else 'linux-x64'
    if component == 'dotnet':
        archive = re.compile(r'dotnet-sdk-' + re.escape(sdk) + r'-(?P<rid>[A-Za-z0-9.-]+-x64)\.tar\.gz')
        matches = [match for name in files if (match := archive.fullmatch(name))]
        if len(matches) != 1:
            raise ValueError(f'Expected a source-built {sdk} Linux SDK archive')
        name = matches[0][0]
        rid = matches[0]['rid']
    else:
        name = names[component]
    expected={name}
    if component == 'installer':
        companion = f'aspnetcore-ancm-{runtime}-win-x64.zip'
        expected.update({name[:-4] + '.exe', companion})
    require_equal(set(files),expected,component+' release archives')
    paths, binaries, layouts = {}, set(), {}
    if sdk:
        prefix = '' if component == 'sdk' else 'sdk/'+sdk+'/'
        if prefix: layouts['sdk']=sdk
        paths[prefix+'.version']=sdk
        paths[prefix+'.toolsetversion']=sdk
        binaries.add(prefix+'dotnet.dll')
    for fx in ('Microsoft.NETCore.App','Microsoft.AspNetCore.App'):
        if component=='sdk' or (component=='runtime' and fx!='Microsoft.NETCore.App') or (component=='aspnetcore' and fx!='Microsoft.AspNetCore.App'):
            continue
        root='shared/'+fx; layouts[root]=runtime; prefix=f'{root}/{runtime}/'
        paths[prefix+fx+'.deps.json']=f'{fx}.Runtime.{rid}/{runtime}'
        paths[prefix+'.version']=runtime
        binaries.add(prefix+('System.Private.CoreLib.dll' if fx=='Microsoft.NETCore.App' else 'Microsoft.AspNetCore.dll'))
    verify_layout(files[name],paths,binaries,layouts)
    if component=='installer':
        verify_burn_bundle(files[name[:-4]+'.exe'],sdk,runtime)
        verify_iis_companion(files[companion])
