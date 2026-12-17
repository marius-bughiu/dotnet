"""Publish the reviewed seven-component release after all package jobs have succeeded."""
import errno
import json
import os
import re
import shutil
import tempfile
import zipfile
from pathlib import Path
from urllib.parse import quote

from installer_signing import installer_digest, published_unsigned_inventory, verify_authenticode
from packages import PRODUCTS, PROJECT_URL, metadata, sha
from release import check_tag, cmd, release_info
from train_products import parse_train, train_product_version


CENTRAL = "marius-bughiu/dotnet"


def collect(out, version, tag, plan_sha, plan, artifacts):
    plan_path = f".github/fork-release/trains/{version}.json"
    upstream, _, revision = parse_train(version)
    index = {
        "tag": tag, "upstream": upstream, "revision": revision, "plan_commit": plan_sha,
        "plan_url": f"{PROJECT_URL}/blob/{plan_sha}/{plan_path}",
        "advisories": plan["advisories"], "components": {},
    }
    sums = {}
    for repo in sorted(PRODUCTS):
        root = Path(artifacts[repo])
        candidate = plan["candidates"][repo]
        inventory = root/"inventory.json"
        digest = sha(inventory)
        if digest != candidate["inventory_sha256"]:
            raise ValueError(f"{repo}: inventory does not match the reviewed plan")
        data = json.loads(inventory.read_text())
        url = f"https://github.com/marius-bughiu/{repo}"
        commit = data["commit"]
        if data["repository"] != "marius-bughiu/"+repo or not re.fullmatch(r"[0-9a-f]{40}", commit):
            raise ValueError(f"{repo}: invalid source repository or commit")
        inventory_name = f"{repo}--inventory.json"
        shutil.copyfile(inventory, out/inventory_name)
        sums[inventory_name] = digest
        component = {
            "commit": commit, "source": f"{url}/commit/{commit}",
            "build": f"{url}/actions/runs/{candidate['build']}",
            "preview": f"{url}/actions/runs/{candidate['preview']}",
            "inventory": inventory_name, "inventory_sha256": digest, "assets": [], "packages": [],
        }
        if repo == "installer" and not published_unsigned_inventory(version, digest):
            verify_authenticode(data.get("authenticode"), installer_digest(data["sha256"]), candidate.get("authenticode_signer"))
            component["authenticode"] = data["authenticode"]
        index["components"][repo] = component
        for relative, expected in sorted(data["sha256"].items()):
            parts = relative.split("/")
            if len(parts) != 2 or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.+_-]*", parts[1]):
                raise ValueError(f"{repo}: invalid artifact path {relative}")
            kind, name = parts
            path = root/kind/name
            if kind not in {"files", "github-packages", "nuget-org"} or path.is_symlink() or sha(path) != expected:
                raise ValueError(f"{repo}: invalid artifact or digest at {relative}")
            if kind == "files":
                if name == "SHA256SUMS":
                    continue
                asset = f"{repo}--{name}"
                try:
                    os.link(path, out/asset)
                except OSError as exc:
                    if exc.errno != errno.EXDEV:
                        raise
                    shutil.copyfile(path, out/asset)
                sums[asset] = expected
                component["assets"].append(asset)
            else:
                with zipfile.ZipFile(path) as package:
                    _, _, _, package_id, package_version = metadata(package)
                package_url = (f"https://www.nuget.org/packages/{quote(package_id)}/{quote(package_version)}"
                               if kind == "nuget-org" else f"{url}/pkgs/nuget/{quote(package_id)}")
                component["packages"].append({"feed": kind, "id": package_id, "version": package_version,
                                              "sha256": expected, "url": package_url})
    if "release_tracker" in plan:
        index["tracker_url"] = f"{PROJECT_URL}/issues/{plan['release_tracker']['number']}"
    index_file = out/"train-index.json"
    index_file.write_text(json.dumps(index, indent=2, sort_keys=True)+"\n", encoding="utf-8")
    sums[index_file.name] = sha(index_file)
    checksums = out/"SHA256SUMS"
    checksums.write_text("".join(f"{digest}  {name}\n" for name,digest in sorted(sums.items())), encoding="utf-8")
    sums[checksums.name] = sha(checksums)
    return index, sums


def state(tag, plan_sha, sums):
    tag_exists = check_tag(CENTRAL, tag, plan_sha)
    info = release_info(CENTRAL, tag)
    if info is None:
        return None
    if not tag_exists and (not info["isDraft"] or info["targetCommitish"] != plan_sha):
        raise ValueError("Existing release does not target the reviewed plan")
    uploaded = {item["name"]: item.get("digest") for item in info["assets"]}
    if any(name not in sums or digest != "sha256:"+sums[name] for name,digest in uploaded.items()):
        raise ValueError("Existing release assets differ from the reviewed train")
    if not info["isDraft"] and uploaded.keys() != sums.keys():
        raise ValueError("Published release is incomplete")
    return info


def release_notes(index, stage_runs):
    lines = [
        "Forever CLR continued servicing of .NET 8 after end of support (post-EOL).",
        f"This release tracks .NET {index['upstream']} and carries Forever CLR revision {index['revision']}.",
        "", f"[Reviewed release plan and advisory dispositions]({index['plan_url']}) · [Project status]({PROJECT_URL}#readme)",
        "", "Download the assets for your component and platform. `SHA256SUMS` covers the release files, "
        "and `train-index.json` identifies their source commits, package IDs, versions and feeds.",
    ]
    if tracker := index.get("tracker_url"):
        lines.extend(["", f"[Release tracker]({tracker})"])
    if "authenticode" in index["components"]["installer"]:
        lines.extend(["", "## Code signing policy", "",
                      "The Windows x64 SDK installer and its embedded Burn engine carry timestamped Authenticode "
                      "signatures. The release manifest records the publisher and the SHA-256 of each.",
                      "Free code signing provided by [SignPath.io](https://about.signpath.io/), "
                      "certificate by [SignPath Foundation](https://signpath.org/). "
                      f"[Code signing policy]({PROJECT_URL}/blob/{index['plan_commit']}/README.md#code-signing-policy)"])
    asset_root = f"{PROJECT_URL}/releases/download/{index['tag']}"
    download_choices = (
        ("installer", r"dotnet-sdk-.*-win-x64\.exe", "Windows x64 SDK installer"),
        ("installer", r"dotnet-sdk-.*-win-x64\.zip", "Windows x64 SDK ZIP"),
        ("installer", r"aspnetcore-ancm-.*-win-x64\.zip", "Windows x64 IIS module companion"),
        ("dotnet", r"dotnet-sdk-.*-x64\.tar\.gz", "Linux x64 SDK archive"),
        ("runtime", r"dotnet-runtime-.*-x64\.tar\.gz", "Linux x64 .NET runtime archive"),
        ("aspnetcore", r"aspnetcore-shared-framework-.*-linux-x64\.tar\.gz", "Linux x64 ASP.NET Core runtime archive"),
    )
    lines.extend(["", "## Downloads", ""])
    for repo, pattern, label in download_choices:
        for asset in index["components"][repo]["assets"]:
            if re.fullmatch(pattern, asset[len(repo) + 2:]):
                lines.append(f"- [{label}]({asset_root}/{quote(asset)})")
    lines.extend([f"- [Checksums]({asset_root}/SHA256SUMS)",
                  f"- [Release manifest and package links]({asset_root}/train-index.json)",
                  "- [Forever packages on NuGet.org](https://www.nuget.org/profiles/marius.bughiu)",
                  "", "## Component builds", "",
                  "| Component | Source | Build | Preview | Package stage |", "| --- | --- | --- | --- | --- |"])
    for repo, item in index["components"].items():
        stage = f"https://github.com/marius-bughiu/{repo}/actions/runs/{stage_runs[repo]}"
        lines.append(f"| {PRODUCTS[repo]} | [Commit]({item['source']}) | [Build]({item['build']}) "
                     f"| [Preview]({item['preview']}) | [Stage]({stage}) |")
    return "\n".join(lines)


def publish(version, tag, plan_sha, plan, artifacts, stage_runs):
    repos = set(PRODUCTS)
    if any(set(items) != repos for items in (artifacts, stage_runs, plan["candidates"])):
        raise ValueError("The release requires all seven components")
    if any(type(run) is not int or run < 1 for run in stage_runs.values()):
        raise ValueError("Every component needs a successful package-stage run")
    upstream, _, revision = parse_train(version)
    if (upstream != plan["upstream"] or revision != plan.get("revision", 0)
            or not re.fullmatch(r"[0-9a-f]{40}", plan_sha)):
        raise ValueError("Invalid reviewed plan identity")
    if tag != "forever-" + train_product_version(version):
        raise ValueError("Invalid reviewed release tag")
    with tempfile.TemporaryDirectory() as tmp:
        out = Path(tmp)
        index, sums = collect(out, version, tag, plan_sha, plan, artifacts)
        info = state(tag, plan_sha, sums)
        if info is None:
            cmd("gh", "release", "create", tag, "-R", CENTRAL, "--target", plan_sha, "--draft",
                "--title", f"Forever CLR .NET 8 ({tag})", "--notes", release_notes(index, stage_runs))
            info = state(tag, plan_sha, sums)
            if info is None:
                raise RuntimeError("New release draft could not be read")
        if not info["isDraft"]:
            return
        uploaded = {item["name"] for item in info["assets"]}
        for name in sorted(sums.keys()-uploaded):
            cmd("gh", "release", "upload", tag, str(out/name), "-R", CENTRAL)
        info = state(tag, plan_sha, sums)
        if info is None or {item["name"] for item in info["assets"]} != sums.keys():
            raise ValueError("Release assets are incomplete")
        if info["isDraft"]:
            cmd("gh", "release", "edit", tag, "-R", CENTRAL, "--draft=false")
        public = state(tag, plan_sha, sums)
        if public is None or public["isDraft"]:
            raise RuntimeError("Public release could not be verified")
