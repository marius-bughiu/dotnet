"""Verify component scope against the actual Windows or Linux SDK archive."""
import argparse
from pathlib import Path, PurePosixPath
import tarfile
import zipfile


OPTIONAL_PRODUCT_ASSEMBLIES = {
    "CVE-2026-128145": "System.Formats.Cbor.dll",
    "CVE-2026-133286": "System.Security.Cryptography.Cose.dll",
    "CVE-2026-133287": "System.Net.Http.WinHttpHandler.dll",
    "CVE-2026-133292": "Microsoft.AspNetCore.Mvc.NewtonsoftJson.dll",
    "CVE-2026-133295": "Microsoft.AspNetCore.Grpc.JsonTranscoding.dll",
}

LINUX_ONLY = {
    "CVE-2026-133284": "libSystem.Security.Cryptography.Native.OpenSsl.so",
    "CVE-2026-133290": "libSystem.Net.Security.Native.so",
}

WINDOWS_ONLY = {
    "CVE-2026-133288": "aspnetcorev2_outofprocess.dll",
    "CVE-2026-135352": "msquic.dll",
    "CVE-2026-139922": "msquic.dll",
}


def archive_members(archive, platform):
    if platform == "windows":
        with zipfile.ZipFile(archive) as package:
            return {entry.filename.removeprefix("./") for entry in package.infolist() if not entry.is_dir()}
    with tarfile.open(archive, "r|gz") as package:
        return {entry.name.removeprefix("./") for entry in package if entry.isfile()}


def verify(archive, platform, runtime, sdk):
    entries = archive_members(archive, platform)
    host = "dotnet.exe" if platform == "windows" else "dotnet"
    required = {host, f"sdk/{sdk}/dotnet.dll",
                f"shared/Microsoft.NETCore.App/{runtime}/System.Private.CoreLib.dll",
                f"shared/Microsoft.AspNetCore.App/{runtime}/Microsoft.AspNetCore.dll"}
    if missing := required - entries:
        raise ValueError(f"{archive.name} is missing the SDK's required payload: {sorted(missing)}")
    expected_absent = dict(OPTIONAL_PRODUCT_ASSEMBLIES)
    expected_absent.update(LINUX_ONLY if platform == "windows" else WINDOWS_ONLY)
    names = {PurePosixPath(name).name.casefold() for name in entries}
    for advisory, assembly in expected_absent.items():
        if assembly.casefold() in names:
            raise ValueError(f"{advisory} requires direct verification in the SDK because it includes {assembly}")
        print(f"{advisory}: {assembly} is absent from {archive.name}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("platform", choices=("linux", "windows"))
    parser.add_argument("--runtime", required=True)
    parser.add_argument("--sdk", required=True)
    arguments = parser.parse_args()
    verify(arguments.archive, arguments.platform, arguments.runtime, arguments.sdk)
