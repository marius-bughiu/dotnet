"""One reviewed Forever CLR train per upstream .NET 10 servicing release."""
import argparse
import base64
import hashlib
import io
import concurrent.futures
from functools import lru_cache
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import urllib.request
import zipfile
from urllib.parse import quote

from installer_signing import installer_digest, published_unsigned_inventory, verify_authenticode
from packages import sha as file_sha
from train_products import parse_train, train_product_version

OWNER = "marius-bughiu"
CENTRAL = OWNER + "/dotnet"
BRANCHES = {"dotnet": "release/8.0.1xx", "runtime": "release/8.0", "aspnetcore": "release/8.0",
            "sdk": "release/8.0.1xx", "installer": "release/8.0.1xx",
            "NuGet.Client": "release/8.0", "diagnostics": "release/8.0"}
UPSTREAM = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/{channel}/releases.json"
BASELINE_DATE = "2026-11-10"
SHA = re.compile(r"[a-f0-9]{40}")
DIGEST = re.compile(r"[a-f0-9]{64}")
ADVISORY = re.compile(r"(CVE-[0-9]{4}-[0-9]{4,}|GHSA-[a-z0-9]{4}-[a-z0-9]{4}-[a-z0-9]{4})(?:\s|$)")
INTEGRATES = {"runtime": ("dotnet", "installer"), "aspnetcore": ("dotnet", "installer"),
              "NuGet.Client": ("sdk", "dotnet", "installer"), "sdk": ("dotnet", "installer")}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def train_tag(version):
    return "forever-" + train_product_version(version)


def call(args):
    p = subprocess.run(args, text=True, capture_output=True)
    if p.returncode:
        raise RuntimeError(p.stderr.strip() or p.stdout.strip())
    return p.stdout.strip()


@lru_cache(maxsize=2048)
def api(path, *, pages=False):
    args = ["gh", "api", "--hostname", "github.com"]
    if pages:
        args += ["--paginate", "--slurp"]
    value = json.loads(call([*args, path]))
    return [entry for page in value for entry in page] if pages else value


def plan_at(version, supplied_sha=None):
    upstream, _, revision = parse_train(version)
    path = f".github/fork-release/trains/{version}.json"
    prefix = f"repos/{CENTRAL}"
    ref = quote(BRANCHES["dotnet"], safe="")
    commits = api(f"{prefix}/commits?sha={ref}&path={path}&per_page=1")
    require(commits, f"Commit a reviewed train plan at {CENTRAL}/{path}")
    sha = commits[0]["sha"]
    require(SHA.fullmatch(sha) and (supplied_sha is None or sha == supplied_sha),
            "Train approval is stale: the current reviewed plan commit differs")
    content = api(f"{prefix}/contents/{path}?ref={sha}")
    plan = json.loads(base64.b64decode(content["content"]))
    plan_revision = plan.get("revision", 0)
    require(plan.get("upstream") == upstream and type(plan_revision) is int and plan_revision == revision
            and set(plan.get("candidates", {})) == set(BRANCHES),
            "Plan must match the requested upstream release and revision and include all seven candidates")
    require(isinstance(plan.get("advisories"), list), "Missing advisory records")
    return sha, plan


def upstream_releases():
    def read(channel):
        with urllib.request.urlopen(UPSTREAM.format(channel=channel), timeout=30) as resp:
            return channel, json.load(resp)["releases"]
    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:
        return dict(pool.map(read, ("9.0", "10.0", "11.0")))


def cadence(version, metadata):
    upstream, patch, revision = parse_train(version)
    rows = {r["release-version"]: r for r in metadata["10.0"]
            if re.fullmatch(r"10\.0\.[0-9]+", r["release-version"]) and r["release-date"] > BASELINE_DATE}
    require(upstream in rows, f"{upstream} is not a published stable .NET 10 servicing release after .NET 8 EOL")
    earlier = sorted((s for s in rows if int(s.rsplit(".", 1)[1]) < patch),
                     key=lambda s: int(s.rsplit(".", 1)[1]))
    previous_date = BASELINE_DATE + "T23:59:59Z"
    start_date = rows[earlier[-1]]["release-date"] if earlier else BASELINE_DATE
    previous = None
    if earlier or revision:
        public = {r["tag_name"]: r for r in api(f"repos/{CENTRAL}/releases?per_page=100", pages=True)
                  if not r["draft"] and not r["prerelease"] and r.get("published_at")}
        for prior in earlier:
            tag = train_tag(prior)
            require(tag in public, f"Previous .NET 10 servicing release {prior} requires central {tag}")
        if revision:
            newer = {train_tag(s) for s in rows if patch < int(s.rsplit(".", 1)[1]) <= 99}
            require(newer.isdisjoint(public), f"A newer Forever CLR train supersedes {upstream}")
            previous_tags = [train_tag(upstream)] + [train_tag(f"{upstream}-r{i}") for i in range(1, revision)]
            for tag in previous_tags:
                require(tag in public, f"Previous corrective release requires central {tag}")
            previous = public[previous_tags[-1]]
        else:
            prior = earlier[-1]
            previous_tags = [train_tag(f"{prior}-r{i}") for i in range(9, 0, -1)] + [train_tag(prior)]
            previous = next(public[tag] for tag in previous_tags if tag in public)
        previous_date = previous["published_at"]
    ids = {e["cve-id"] for releases in metadata.values() for release in releases
           if re.fullmatch(r"[0-9]+\.0\.[0-9]+", release["release-version"])
           and start_date < release["release-date"] <= rows[upstream]["release-date"] for e in release["cve-list"]}
    ids.update(e["cve-id"] for e in rows[upstream]["cve-list"])
    return ids, previous_date, previous


def issue_inventory():
    def fetch(repo):
        return api(f"repos/{OWNER}/{repo}/issues?state=all&labels=net8-servicing&per_page=100", pages=True)
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        return {issue["html_url"]: issue for issues in pool.map(fetch, BRANCHES) for issue in issues
                if "pull_request" not in issue and ADVISORY.match(issue["title"])}


def tracker_status(plan, required_ids, cutoff, issues):
    records = {}
    errors = []
    for row in plan["advisories"]:
        url = row["issue"]
        require(url not in records, "Duplicate tracker: " + url)
        records[url] = row
        issue = issues.get(url)
        if not issue or ADVISORY.match(issue["title"])[1] != row["id"]:
            errors.append(f"{row['id']}: missing matching net8-servicing issue {url}")
        elif issue["state"] != "closed" or row["disposition"] not in ("fixed", "unaffected"):
            errors.append(f"{row['id']}: {row['disposition']} / {issue['state']} {url}")
        elif row["disposition"] == "fixed" and issue.get("state_reason") == "not_planned":
            errors.append("Fixed issue closed as not planned: " + url)
    for url, issue in issues.items():
        if url not in records and (issue["state"] == "open" or (issue.get("closed_at") or "") > cutoff):
            errors.append("Unreviewed tracked advisory: " + url)
    missing = required_ids - {row["id"] for row in records.values()}
    errors.extend("Missing Microsoft advisory: " + key for key in sorted(missing))
    return errors


def release_tracker_status(plan):
    tracker = plan.get("release_tracker")
    if tracker is None:
        return []
    require(type(tracker.get("number")) is int and tracker["number"] > 0
            and isinstance(tracker.get("work_items"), list), "Invalid release tracker")
    url = f"https://github.com/{CENTRAL}/issues/{tracker['number']}"
    children = api(f"repos/{CENTRAL}/issues/{tracker['number']}/sub_issues?per_page=100", pages=True)
    by_url = {issue["html_url"]: issue for issue in children}
    required = {row["issue"] for row in plan["advisories"]} | set(tracker["work_items"])
    missing = [f"Missing sub-issue on {url}: {item}" for item in sorted(required - by_url.keys())]
    return missing + [f"Open release work: {item}" for item, issue in sorted(by_url.items()) if issue["state"] != "closed"]


def valid_run(repo, run_id, workflow=None):
    require(type(run_id) is int and run_id > 0, f"{repo}: invalid workflow run ID")
    name = f"{OWNER}/{repo}"
    run = api(f"repos/{name}/actions/runs/{run_id}")
    require(run["head_repository"]["full_name"] == name and run["repository"]["full_name"] == name
            and run["head_branch"] == BRANCHES[repo] and run["conclusion"] == "success"
            and run["status"] == "completed" and SHA.fullmatch(run["head_sha"]),
            f"Expected a successful servicing run: https://github.com/{name}/actions/runs/{run_id}")
    if workflow:
        require(run["event"] == "workflow_dispatch" and run["path"] == f".github/workflows/{workflow}.yml",
                f"{repo}: unexpected workflow/event for {run_id}")
    return run


def artifact_info(repo, run, prefix):
    name = prefix + str(run["run_attempt"])
    result = api(f"repos/{OWNER}/{repo}/actions/runs/{run['id']}/artifacts?name={name}&per_page=100")
    hits = [a for a in result["artifacts"] if a["name"] == name and not a["expired"]]
    require(len(hits) == 1, f"{repo} run {run['id']} needs one unexpired {name} artifact")
    return hits[0]


def has_artifact(repo, run, prefix):
    return artifact_info(repo, run, prefix)["name"]


def read_installer_evidence(artifact, member):
    # These are small JSON receipts. Validate the server's envelope and bound the member
    # before reading it; never extract a workflow archive onto the release operator's host.
    limit = 2 * 1024 * 1024
    require(0 < artifact["size_in_bytes"] <= limit, "Unexpected Windows evidence artifact size")
    raw = subprocess.check_output(["gh", "api", "--hostname", "github.com",
                                   f"repos/{OWNER}/installer/actions/artifacts/{artifact['id']}/zip"])
    require(len(raw) == artifact["size_in_bytes"] and
            "sha256:" + hashlib.sha256(raw).hexdigest() == artifact["digest"], "Windows evidence archive digest mismatch")
    with zipfile.ZipFile(io.BytesIO(raw)) as archive:
        entries = [item for item in archive.infolist() if item.filename == member]
        require(len(entries) == 1 and 0 < entries[0].file_size <= limit, f"Expected one bounded Windows {member}")
        return archive.read(entries[0])


def signed_installer(info, build, preview, marker, version):
    signer = info.get("authenticode_signer")
    inventory_raw = read_installer_evidence(artifact_info("installer", preview, marker), "inventory.json")
    require(hashlib.sha256(inventory_raw).hexdigest() == info["inventory_sha256"],
            "Installer preview evidence differs from the reviewed inventory")
    inventory = json.loads(inventory_raw)
    require((inventory.get("repository"), inventory.get("commit"), inventory.get("train_version"), inventory.get("product_version"))
            == (OWNER + "/installer", build["head_sha"], version, train_product_version(version)),
            "Installer preview evidence has a different repository, source or version")
    signature = inventory.get("authenticode")
    verify_authenticode(signature, installer_digest(inventory["sha256"]), signer)
    raw = read_installer_evidence(artifact_info("installer", build, "windows-installer-receipt-"), "installer-receipt.json")
    receipt = json.loads(raw)
    require(receipt.get("source") == build["head_sha"] and receipt.get("authenticode") == signature,
            "Installer preview does not match the Authenticode result from the approved Windows build")


def candidate(repo, info, version):
    require(isinstance(info, dict) and DIGEST.fullmatch(str(info.get("inventory_sha256", ""))),
            f"{repo}: record the inspected inventory SHA-256")
    build = valid_run(repo, info["build"], "fork-build")
    has_artifact(repo, build, "release-input-")
    preview = valid_run(repo, info["preview"], "fork-publish")
    artifact = has_artifact(repo, preview, "prepared-release-")
    marker = f"train-inspected-{version}-{info['build']}-{info['inventory_sha256']}-"
    if repo == "installer" and not published_unsigned_inventory(version, info["inventory_sha256"]):
        signed_installer(info, build, preview, marker, version)
    else:
        has_artifact(repo, preview, marker)
    return build["head_sha"], artifact


def ancestry(repo, older, newer):
    require(isinstance(older, str) and SHA.fullmatch(older) and SHA.fullmatch(newer),
            f"{repo}: expected full immutable commit IDs")
    if older != newer:
        pair = api(f"repos/{OWNER}/{repo}/compare/{older}...{newer}")
        require(pair["status"] in ("ahead", "identical"), f"{repo}: {older} is absent from {newer}")


def source_evidence(repo, url, candidate_sha):
    match = re.fullmatch(r"https://github\.com/" + re.escape(f"{OWNER}/{repo}") +
                         r"/blob/([a-f0-9]{40})/([^?#]+)(?:#L[0-9]+(?:-L[0-9]+)?)?", str(url))
    require(match, f"{repo}: provide an immutable source link")
    ancestry(repo, match[1], candidate_sha)
    data = api(f"repos/{OWNER}/{repo}/contents/{quote(match[2],safe='/')}?ref={match[1]}")
    require(isinstance(data, dict) and data.get("type") == "file", "Expected an existing reviewed source file")


def tested_fix(repo, change, candidate_sha):
    match = re.fullmatch(r"https://github\.com/" + re.escape(f"{OWNER}/{repo}") + r"/actions/runs/([1-9][0-9]*)",
                         str(change.get("test", "")))
    require(match and str(change.get("coverage", "")).strip(), f"{repo}: specify the successful regression run and what it tested")
    run = valid_run(repo, int(match[1]))
    require(run["path"] not in (".github/workflows/fork-build.yml", ".github/workflows/fork-publish.yml",
                                ".github/workflows/fork-train.yml"), "Packaging and gate runs are not regression test evidence")
    jobs = api(f"repos/{OWNER}/{repo}/actions/runs/{run['id']}/attempts/{run['run_attempt']}/jobs?per_page=100")
    require(any(j["name"] == change.get("job") and j["conclusion"] == "success"
                and any(s["name"] == change.get("step") and s["conclusion"] == "success" for s in j["steps"])
                for j in jobs["jobs"]), f"{repo}: named regression job/step did not succeed")
    source_evidence(repo, change.get("test_source"), run["head_sha"])
    ancestry(repo, change.get("commit"), run["head_sha"])
    ancestry(repo, run["head_sha"], candidate_sha)


def evidence(row, candidates):
    repo = row["issue"].split("/")[4]
    require(repo in BRANCHES, "Unexpected issue repository")
    if row["disposition"] == "unaffected":
        require(str(row.get("rationale", "")).strip(), f"{row['id']}: record reviewed applicability rationale")
        source_evidence(repo, row.get("source"), candidates[repo][0])
    else:
        tested_fix(repo, row, candidates[repo][0])
        for consuming in INTEGRATES.get(repo, ()):
            require(consuming in row.get("integrations", {}), f"{row['id']}: missing {consuming} integration evidence")
            tested_fix(consuming, row["integrations"][consuming], candidates[consuming][0])


def previous_sources(previous, candidates):
    if not previous:
        return
    matches = [a for a in previous["assets"] if a["name"] == "train-index.json"]
    require(len(matches) == 1, "Previous train is missing its canonical train-index.json")
    asset = matches[0]
    with urllib.request.urlopen(asset["browser_download_url"], timeout=30) as resp:
        data = resp.read()
    require("sha256:" + hashlib.sha256(data).hexdigest() == asset["digest"], "Previous train index checksum mismatch")
    components = json.loads(data)["components"]
    require(set(components) == set(BRANCHES), "Previous train index must include all components")
    for repo in BRANCHES:
        ancestry(repo, components[repo]["commit"], candidates[repo][0])


def gate(version, supplied_sha=None):
    api.cache_clear()
    sha, plan = plan_at(version, supplied_sha)
    ids, cutoff, previous = cadence(version, upstream_releases())
    issues = issue_inventory()
    blockers = tracker_status(plan, ids, cutoff, issues)
    blockers.extend(release_tracker_status(plan))
    blockers.extend(f"{repo}: missing tested build and versioned preview" for repo, c in plan["candidates"].items() if not c)
    require(not blockers, "Release blocked:\n" + "\n".join(blockers))
    resolved = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        tasks = {r:pool.submit(candidate, r, value, version) for r, value in plan["candidates"].items()}
        resolved = {r:task.result() for r, task in tasks.items()}
    previous_sources(previous, resolved)
    for row in plan["advisories"]:
        evidence(row, resolved)
    return sha, plan, resolved


def verify_inventory(repo, folder, expected, commit, version):
    path = folder / "inventory.json"
    require(path.is_file() and file_sha(path) == expected,
            f"{repo}: prepared inventory differs from the approved versioned preview")
    inv = json.loads(path.read_text())
    require((inv.get("train_version"), inv.get("product_version")) == (version, train_product_version(version)), f"{repo}: expected a version-verified {version} preview")
    require(inv["repository"] == f"{OWNER}/{repo}" and inv["commit"] == commit,
            f"{repo}: preview inventory is not from the approved source build")
    found = {}
    for p in folder.rglob("*"):
        require(not p.is_symlink(), "Unexpected preview symlink")
        if p.is_file() and p != path:
            found[p.relative_to(folder).as_posix()] = file_sha(p)
    require(bool(found) and found == inv["sha256"], f"{repo}: downloaded artifact checksum mismatch")


def authorize(args):
    sha, plan, resolved = gate(args.version, args.plan_sha)
    require(args.tag == train_tag(args.version), "Train tag must match the upstream release")
    repo = args.repository.removeprefix(OWNER + "/")
    require(args.repository == f"{OWNER}/{repo}" and repo in BRANCHES, "Unexpected release repository")
    info = plan["candidates"][repo]
    require(args.run == info["build"], "Candidate build does not match the reviewed train")
    require(args.inventory.name == "inventory.json", "Expected a prepared inventory")
    verify_inventory(repo, args.inventory.parent, info["inventory_sha256"], resolved[repo][0], args.version)
    print(f"Authorized {args.repository} candidate {args.run} in plan {sha}")


def wait_for_stage(repo, run_id):
    endpoint = f"repos/{OWNER}/{repo}/actions/runs/{run_id}"
    while True:
        run = json.loads(call(["gh", "api", "--hostname", "github.com", endpoint]))
        if run["status"] == "completed":
            require(run["conclusion"] == "success", f"Package stage {run['html_url']} ended with {run['conclusion']}")
            return
        time.sleep(20)


def stage_jobs(repo, run_id, output):
    run = valid_run(repo, run_id, "fork-publish")
    jobs = api(f"repos/{OWNER}/{repo}/actions/runs/{run_id}/attempts/{run['run_attempt']}/jobs?per_page=100")["jobs"]
    results = {job["name"]: job["conclusion"] for job in jobs}
    expected = {"prepare": "success"}
    for job, directory in (("github", "github-packages"), ("nuget", "nuget-org")):
        expected[job] = "success" if any((output/directory).glob("*.nupkg")) else "skipped"
    require(all(results.get(name) == state for name, state in expected.items()),
            f"{repo}: package backend results {results} do not match approved inventory {expected}")


def central_complete(version, tag, plan_sha, plan, artifacts):
    from release import release_info
    from train_publish import collect, state

    if release_info(CENTRAL, tag) is None:
        return False
    with tempfile.TemporaryDirectory() as directory:
        _, sums = collect(Path(directory), version, tag, plan_sha, plan, artifacts)
        info = state(tag, plan_sha, sums)
    return bool(info and not info["isDraft"])


def promote(version):
    from train_publish import publish
    from release import check_tag
    sha, plan, resolved = gate(version)
    tag = train_tag(version)
    check_tag(CENTRAL, tag, sha)
    for repo in BRANCHES:
        require(api(f"repos/{OWNER}/{repo}").get("permissions", {}).get("push"),
                f"Release operator needs push/Actions access in {OWNER}/{repo}")
    with tempfile.TemporaryDirectory(prefix="forever-clr-") as directory:
        root = Path(directory)
        def download(repo):
            dest = root / repo
            info = plan["candidates"][repo]
            call(["gh", "run", "download", str(info["preview"]), "--repo", f"{OWNER}/{repo}",
                  "--name", resolved[repo][1], "--dir", str(dest)])
            verify_inventory(repo, dest, info["inventory_sha256"], resolved[repo][0], version)
            return dest
        with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:
            artifacts = dict(zip(BRANCHES, pool.map(download, BRANCHES)))
        if central_complete(version, tag, sha, plan, artifacts):
            print(f"The verified central release {tag} is already public")
            return
        # Every candidate and all reviewed checksums have passed before the first registry dispatch.
        def stage(repo):
            info = plan["candidates"][repo]
            name = f"{OWNER}/{repo}"
            raw = call(["gh","workflow","run","fork-publish.yml","--repo",name,"--ref",BRANCHES[repo],
                        "-f", "destination=train-stage", "-f", f"build_run={info['build']}", "-f", f"release_tag={tag}",
                        "-f", f"train_version={version}", "-f", f"plan_sha={sha}"])
            match = re.search(r"https://github\.com/" + re.escape(name) + r"/actions/runs/([0-9]+)", raw)
            require(match, "Use a recent gh CLI that returns the dispatched workflow run URL: " + name)
            run_id = int(match[1])
            print(f"{repo}: {match[0]}", flush=True)
            wait_for_stage(repo, run_id)
            stage_jobs(repo, run_id, artifacts[repo])
            return run_id
        with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
            stage_runs = dict(zip(BRANCHES, pool.map(stage, BRANCHES)))
        gate(version, sha)
        publish(version, tag, sha, plan, artifacts, stage_runs)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    for op in ("check", "publish"):
        sub.add_parser(op).add_argument("version")
    auth = sub.add_parser("authorize")
    for option in ("version", "plan-sha", "repository", "tag"):
        auth.add_argument("--" + option, required=True)
    auth.add_argument("--run", type=int, required=True)
    auth.add_argument("--inventory", type=Path, required=True)
    args = parser.parse_args()
    if args.command == "check":
        sha, _, _ = gate(args.version)
        print(f"Train {train_tag(args.version)} passed at {sha}")
    elif args.command == "authorize":
        authorize(args)
    else:
        promote(args.version)


if __name__ == "__main__":
    try:
        main()
    except (OSError, RuntimeError, ValueError, KeyError) as exc:
        sys.exit(str(exc))
