"""Verify the servicing inputs in an SDK transport, archive, or installed SDK folder."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import re
import tarfile
import zipfile


def digest(data):
    return hashlib.sha256(data).hexdigest()


def fingerprints(bundle):
    pattern = re.compile(rb"-----BEGIN CERTIFICATE-----(.*?)-----END CERTIFICATE-----", re.S)
    if pattern.sub(b"", bundle).strip():
        raise ValueError("Unexpected content outside PEM certificates")
    certs = pattern.findall(bundle)
    values = sorted(digest(base64.b64decode(b"".join(cert.split()), validate=True)) for cert in certs)
    if not values or len(set(values)) != len(values):
        raise ValueError("Missing or repeated certificate")
    return len(values), digest(("\n".join(values) + "\n").encode("ascii"))


# SHA256 of the sorted certificates' DER fingerprints from Microsoft SDK v10.0.405.
ROOTS = {
    "trustedroots/codesignctl.pem": (306, "2103d4d5c8344278c57051399a079e9e0af56602f7bf9d4bbf3584fbd36d2bfa"),
    "trustedroots/timestampctl.pem": (328, "e6766a906a4da32a48e954c0931d6fccfa8ee512e06c7e670c9185560f1b2727"),
}
FORMAT = "DotnetTools/dotnet-format/dotnet-format.dll"
FILES = {*ROOTS, FORMAT}


def read_payloads(path, version):
    prefix = "sdk/" + version + "/"
    result = {}
    def member(name, read):
        name = name.removeprefix("./")
        if name.startswith(prefix):
            name = name[len(prefix):]
        if name in FILES:
            if name in result:
                raise ValueError("Duplicate payload: " + name)
            result[name] = read()
    if path.is_dir():
        sdk = path / "sdk" / version
        sdk = sdk if sdk.is_dir() else path
        return {name: (sdk / name).read_bytes() for name in FILES}
    if zipfile.is_zipfile(path):
        with zipfile.ZipFile(path) as archive:
            for info in archive.infolist():
                member(info.filename, lambda: archive.read(info))
    else:
        with tarfile.open(path, "r|gz") as archive:
            for info in archive:
                if info.isfile():
                    member(info.name, lambda: archive.extractfile(info).read())
    if set(result) != FILES:
        raise ValueError("Missing SDK payloads: " + str(FILES - set(result)))
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sdk", type=Path)
    parser.add_argument("--version", default="8.0.134-forever.1160")
    parser.add_argument("--format-package", type=Path)
    parser.add_argument("--expected-format-sha256")
    parser.add_argument("--receipt", type=Path)
    args = parser.parse_args()
    if not args.format_package and not args.expected_format_sha256:
        parser.error("supply the tested formatter package or its independently verified DLL SHA-256")
    payloads = read_payloads(args.sdk, args.version)
    actual = {name: fingerprints(payloads[name]) for name in ROOTS}
    if actual != ROOTS:
        raise ValueError(f"Unexpected NuGet trust list fingerprints: {actual}")
    formatter = payloads[FORMAT]
    if b"GetProjectsThatThisProjectTransitivelyDependsOn\x00" not in formatter:
        raise ValueError("The formatter does not reference the serviced Roslyn graph operation")
    format_sha = digest(formatter)
    if args.format_package:
        with zipfile.ZipFile(args.format_package) as package:
            built = package.read("tools/net8.0/any/dotnet-format.dll")
        if formatter != built:
            raise ValueError("The bundled formatter differs from the tested private package")
    if args.expected_format_sha256 and format_sha != args.expected_format_sha256:
        raise ValueError("The installed formatter differs from its toolset receipt")
    receipt = {"roots": actual, "formatter_sha256": format_sha}
    print(json.dumps(receipt, indent=2))
    if args.receipt:
        args.receipt.write_text(json.dumps(receipt, indent=2) + "\n")


if __name__ == "__main__":
    main()
