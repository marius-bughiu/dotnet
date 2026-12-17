"""Exercise native product identity checks, independent of source code changes."""
import hashlib
import io
import json
from pathlib import Path
import tarfile
import tempfile
import unittest
import zipfile
from unittest.mock import patch

from packages import metadata, prepare
from train_products import sdk_baseline, train_product_version, verify_iis_companion, verify_products


class TrainProducts(unittest.TestCase):
    runtime = '8.0.1160'
    sdk = '8.0.134-forever.1160'

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.source = self.root / 'source'
        self.files = self.root / 'files'
        self.files.mkdir()
        (self.source/'eng').mkdir(parents=True)

    def source_version(self, name, value):
        (self.source/'eng/Versions.props').write_text(
            f'<Project><PropertyGroup><{name}>{value}</{name}></PropertyGroup></Project>')

    def test_source_sdk_baseline_with_and_without_msbuild_namespace(self):
        for namespace in ('', ' xmlns="http://schemas.microsoft.com/developer/msbuild/2003"'):
            for component in ('sdk', 'installer', 'dotnet'):
                with self.subTest(namespace=namespace, component=component):
                    directory = self.source / ('src/installer/eng' if component == 'dotnet' else 'eng')
                    directory.mkdir(parents=True, exist_ok=True)
                    values = ('<VersionPrefix>8.0.134</VersionPrefix>' if component == 'sdk' else
                              '<VersionMajor>8</VersionMajor><VersionMinor>0</VersionMinor>'
                              '<VersionSDKMinor>1</VersionSDKMinor><VersionFeature>34</VersionFeature>')
                    (directory / 'Versions.props').write_text(
                        f'<Project{namespace}><PropertyGroup>{values}</PropertyGroup></Project>')
                    self.assertEqual(sdk_baseline(self.source, component), '8.0.134')

    def test_vmr_archive_checks_both_frameworks_against_distro_rid(self):
        versions = {
            'installer': '<VersionMajor>8</VersionMajor><VersionMinor>0</VersionMinor>'
                         '<VersionSDKMinor>1</VersionSDKMinor><VersionFeature>34</VersionFeature>',
            'runtime': f'<ProductVersion>{self.runtime}</ProductVersion>',
            'aspnetcore': '<AspNetCoreMajorVersion>8</AspNetCoreMajorVersion>'
                          '<AspNetCoreMinorVersion>0</AspNetCoreMinorVersion>'
                          '<AspNetCorePatchVersion>1160</AspNetCorePatchVersion>',
        }
        for component, values in versions.items():
            props = self.source / 'src' / component / 'eng' / 'Versions.props'
            props.parent.mkdir(parents=True, exist_ok=True)
            props.write_text(f'<Project><PropertyGroup>{values}</PropertyGroup></Project>')

        archive = self.files / f'dotnet-sdk-{self.sdk}-centos.9-x64.tar.gz'
        version_file = 'a' * 40 + '\n'
        for aspnet_rid in ('centos.9-x64', 'linux-x64'):
            entries = {
                f'sdk/{self.sdk}/.version': version_file + self.sdk,
                f'sdk/{self.sdk}/.toolsetversion': version_file + self.sdk,
                f'sdk/{self.sdk}/dotnet.dll': 'sdk payload',
            }
            for framework, rid, assembly in (
                ('Microsoft.NETCore.App', 'centos.9-x64', 'System.Private.CoreLib.dll'),
                ('Microsoft.AspNetCore.App', aspnet_rid, 'Microsoft.AspNetCore.dll'),
            ):
                prefix = f'shared/{framework}/{self.runtime}/'
                entries[prefix + '.version'] = version_file + self.runtime
                entries[prefix + assembly] = 'framework payload'
                entries[prefix + framework + '.deps.json'] = json.dumps({
                    'libraries': {f'{framework}.Runtime.{rid}/{self.runtime}': {}},
                })
            with tarfile.open(archive, 'w:gz') as package:
                for name, value in entries.items():
                    content = value.encode()
                    entry = tarfile.TarInfo(name)
                    entry.size = len(content)
                    package.addfile(entry, io.BytesIO(content))
            if aspnet_rid == 'centos.9-x64':
                verify_products('dotnet', [archive], self.source, self.runtime)
            else:
                with self.assertRaisesRegex(ValueError, 'does not describe'):
                    verify_products('dotnet', [archive], self.source, self.runtime)

    def test_iis_companion_requires_x64_modules_and_registration_schema(self):
        archive = self.files / f'aspnetcore-ancm-{self.runtime}-win-x64.zip'

        def pe_module(machine):
            header = bytearray(64)
            header[:2] = b'MZ'
            header[0x3c] = 64
            return bytes(header) + b'PE\x00\x00' + machine.to_bytes(2, 'little')

        for machine, error in ((0x8664, None), (0x14c, 'not a Windows x64 module'), (None, 'companion layout')):
            with self.subTest(machine=machine), zipfile.ZipFile(archive, 'w') as package:
                for name in ('LICENSE.txt', 'THIRD-PARTY-NOTICES.txt', 'README.md'):
                    package.writestr(name, 'text')
                package.writestr('aspnetcore_schema_v2.xml',
                                 '<configSchema><sectionSchema name="system.webServer/aspNetCore"/></configSchema>')
                package.writestr('aspnetcorev2.dll', pe_module(0x8664))
                package.writestr('aspnetcorev2_inprocess.dll', pe_module(0x8664))
                if machine is not None:
                    package.writestr('aspnetcorev2_outofprocess.dll', pe_module(machine))
            if error:
                with self.assertRaisesRegex(ValueError, error):
                    verify_iis_companion(archive)
            else:
                verify_iis_companion(archive)

    def test_prepare_binds_windows_receipt_to_source_and_final_exe(self):
        stage = self.root / "stage"
        exe = stage / "files" / "dotnet-sdk-8.0.134-forever.1161-win-x64.exe"
        exe.parent.mkdir(parents=True)
        exe.write_bytes(b"fixture for receipt verification")
        source = "e"*40
        signer = "CN=Project"
        bundle = {"status": "Valid", "signer": signer, "timestamp": "CN=TSA",
                  "sha256": hashlib.sha256(exe.read_bytes()).hexdigest().upper()}
        signature = dict(bundle, engine=dict(bundle, sha256="d"*64))
        receipt = stage / "evidence" / "installer-signing.json"
        receipt.parent.mkdir()
        with patch("packages.verify_products"):
            for n, version in enumerate(("10.0.16", "10.0.16-r1", "10.0.17")):
                with self.assertRaisesRegex(ValueError, "requires a Windows signing receipt"):
                    prepare(stage, self.root / str(n), "marius-bughiu/installer", source, "Forever", version)
            receipt.write_text(json.dumps({"source": "a"*40, "authenticode": signature}))
            with self.assertRaisesRegex(ValueError, "receipt source"):
                prepare(stage, self.root / "wrong-source", "marius-bughiu/installer", source, "Forever", "10.0.16-r1")
            receipt.write_text(json.dumps({"source": source, "authenticode": signature}))
            out = self.root / "signed"
            prepare(stage, out, "marius-bughiu/installer", source, "Forever", "10.0.16-r1")
            report = json.loads((out / "inventory.json").read_text())
            self.assertEqual(report["authenticode"], signature)
            self.assertEqual(set(report["sha256"]), {"files/" + exe.name, "files/SHA256SUMS"})
            exe.write_bytes(b"different product bytes")
            with self.assertRaisesRegex(ValueError, "does not match the final EXE"):
                prepare(stage, self.root / "wrong-exe", "marius-bughiu/installer", source, "Forever", "10.0.16-r1")

    def test_patch_bounds(self):
        self.assertEqual(train_product_version('10.0.1'), '8.0.1010')
        self.assertEqual(train_product_version('10.0.99'), '8.0.1990')
        for version in ('10.0.0', '10.0.100', '10.0.01', '10.0.-1', '9.0.16'):
            with self.subTest(version=version), self.assertRaises(ValueError):
                train_product_version(version)

    def runtime_archive(self, deps_version):
        archive = self.files / f'dotnet-runtime-{self.runtime}-linux-x64.tar.gz'
        prefix = f'shared/Microsoft.NETCore.App/{self.runtime}/'
        deps = {'libraries': {f'Microsoft.NETCore.App.Runtime.linux-x64/{deps_version}': {}}}
        with tarfile.open(archive, 'w:gz') as tar:
            for name, data in {'.version': 'a'*40+'\n'+self.runtime,
                               'System.Private.CoreLib.dll': 'payload',
                               'Microsoft.NETCore.App.deps.json': json.dumps(deps)}.items():
                item = tarfile.TarInfo('./'+prefix+name)
                content = data.encode()
                item.size = len(content)
                tar.addfile(item, io.BytesIO(content))
        return archive

    def test_runtime_source_and_embedded_manifests_must_agree(self):
        self.source_version('ProductVersion', self.runtime)
        archive = self.runtime_archive(self.runtime)
        verify_products('runtime',[archive],self.source,self.runtime)
        self.runtime_archive('8.0.34')
        with self.assertRaisesRegex(ValueError, 'does not describe'):
            verify_products('runtime',[archive],self.source,self.runtime)
        self.source_version('ProductVersion', '8.0.34')
        with self.assertRaisesRegex(ValueError, 'runtime source ProductVersion'):
            verify_products('runtime',[archive],self.source,self.runtime)

    def test_train_updates_cross_repo_dependency_and_preserves_external_range(self):
        stage = self.root/'stage'
        packages = stage/'packages'
        packages.mkdir(parents=True)
        manifest = """<package><metadata><id>NuGet.Protocol</id><version>6.8.2</version>
          <dependencies><group targetFramework="net8.0">
            <dependency id="system.formats.cbor" version="[8.0.0,9.0.0)"/>
            <dependency id="Other.Library" version="[1.2.0,2.0.0)"/>
          </group></dependencies></metadata></package>"""
        with zipfile.ZipFile(packages/'NuGet.Protocol.6.8.2.nupkg','w') as package:
            package.writestr('NuGet.Protocol.nuspec',manifest)
        out = self.root/'out'
        prepare(stage,out,'marius-bughiu/NuGet.Client','a'*40,'Forever','10.0.16')
        with zipfile.ZipFile(out/'nuget-org/Forever.NuGet.Protocol.8.0.1160.nupkg') as package:
            _,_,meta,_,_=metadata(package)
            deps={d.get('id'):d.get('version') for d in meta.findall('.//{*}dependency')}
            self.assertEqual(deps,{'Forever.System.Formats.Cbor':'[8.0.1160]','Other.Library':'[1.2.0,2.0.0)'})

    def test_sdk_internal_identity_and_source_baseline(self):
        self.source_version('VersionPrefix', '8.0.134')
        archive = self.files/f'dotnet-toolset-internal-{self.sdk}.zip'
        for version in (self.sdk,'8.0.134'):
            with zipfile.ZipFile(archive,'w') as bundle:
                bundle.writestr('dotnet.dll', b'payload')
                bundle.writestr('.version', 'a'*40+'\n'+self.sdk)
                bundle.writestr('.toolsetversion', 'a'*40+'\n'+version)
            if version == self.sdk:
                verify_products('sdk',[archive],self.source,self.runtime)
            else:
                with self.assertRaisesRegex(ValueError, 'toolsetversion'):
                    verify_products('sdk',[archive],self.source,self.runtime)
        self.source_version('VersionPrefix','8.0.135')
        with self.assertRaisesRegex(ValueError, 'release archives'):
            verify_products('sdk',[archive],self.source,self.runtime)


if __name__ == '__main__':
    unittest.main()
