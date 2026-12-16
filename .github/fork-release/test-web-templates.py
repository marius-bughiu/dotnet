"""Generate and restore .NET 8 applications using a candidate web template pack or installed SDK."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dotnet", help="Path to the SDK's dotnet executable")
    parser.add_argument("--pack", type=Path, help="Install the specified pack in an isolated template hive")
    args = parser.parse_args()
    dotnet = Path(shutil.which(args.dotnet) or args.dotnet).resolve(strict=True)
    pack = args.pack.resolve(strict=True) if args.pack else None
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        env = dict(os.environ, DOTNET_CLI_HOME=str(root / "cli"), NUGET_PACKAGES=str(root / "packages"),
                   DOTNET_NOLOGO="1", DOTNET_GENERATE_ASPNET_CERTIFICATE="false", DOTNET_CLI_TELEMETRY_OPTOUT="1")

        def run(*cmd):
            subprocess.run([str(dotnet), *map(str, cmd)], cwd=root, env=env, check=True)

        hive = ["--debug:custom-hive", str(root / "hive")]
        if pack:
            hive.append("--debug:disable-sdk-templates")
            run("new", "install", pack, *hive)
        for template, auth in (("webapp", "SingleOrg"), ("mvc", "SingleOrg"), ("webapi", "SingleOrg"),
                               ("webapp", "None")):
            directory = root / (template + auth)
            options = ["--calls-graph"] if auth == "SingleOrg" else []
            run("new", template, "--auth", auth, "--framework", "net8.0", "--language", "C#",
                "--no-restore", "-o", directory, *options, *hive)
            project, = directory.glob("*.csproj")
            refs = {e.attrib["Include"]: e.attrib["Version"] for e in ET.parse(project).iter("PackageReference")}
            expected = {}
            if auth == "SingleOrg":
                expected = {key: "3.16.0" for key in ("Microsoft.Identity.Web", "Microsoft.Identity.Web.GraphServiceClient",
                                                        "Microsoft.Identity.Web.DownstreamApi")}
                if template != "webapi":
                    expected["Microsoft.Identity.Web.UI"] = "3.16.0"
                expected["System.Security.Cryptography.Pkcs"] = "9.0.21"
            relevant = {name: version for name, version in refs.items()
                        if name.startswith("Microsoft.Identity.Web") or name == "System.Security.Cryptography.Pkcs"}
            if relevant != expected:
                raise ValueError(f"{project.name} has {relevant}, expected {expected}")
            run("restore", project, "--source", "https://api.nuget.org/v3/index.json")
            assets = json.loads((directory / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
            resolved = assets["targets"]["net8.0"]
            for name, version in expected.items():
                if f"{name}/{version}" not in resolved:
                    raise ValueError(f"{project.name} did not resolve {name} {version}")
            print(f"Verified {template} --auth {auth}: {sorted(relevant.items())}", flush=True)


if __name__ == "__main__":
    main()
