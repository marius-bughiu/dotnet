"""Verify build origin and publish staged GitHub assets and NuGet packages."""
import json
import os
import re
import subprocess
import sys
from pathlib import Path
from urllib.parse import quote

from packages import PRODUCTS, sha

def cmd(*args):
    p = subprocess.run(args,capture_output=True,text=True)
    if p.returncode:
        raise RuntimeError(p.stderr.strip() or p.stdout.strip())
    return p.stdout.strip()

def gh(path, optional=False):
    p = subprocess.run(["gh","api",path],capture_output=True,text=True)
    if optional and p.returncode and "(HTTP 404)" in p.stderr:
        return None
    if p.returncode:
        raise RuntimeError(p.stderr)
    return json.loads(p.stdout)

def source():
    repo = os.environ["GITHUB_REPOSITORY"]
    org,name = repo.split("/")
    if org!="marius-bughiu" or name not in PRODUCTS:
        raise ValueError("Unexpected fork")
    return repo,name

def release_input():
    repo,name = source()
    run_id = os.environ["INPUT_RUN"]
    if not re.fullmatch(r"[1-9][0-9]*",run_id):
        raise ValueError("Expected a numeric build run ID")
    tag = os.environ["INPUT_TAG"]
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]{0,100}",tag) or tag.endswith((".",".lock")) or ".." in tag:
        raise ValueError("Expected a release tag, e.g. community-8.0.35.1")
    branches = {"runtime":"release/8.0","aspnetcore":"release/8.0","NuGet.Client":"net8-servicing","diagnostics":"net8-servicing"}
    branch = branches.get(name,"release/8.0.1xx")
    run = gh(f"repos/{repo}/actions/runs/{run_id}")
    expected = {"event":"workflow_dispatch","status":"completed","conclusion":"success",
                "head_branch":branch,"path":".github/workflows/fork-build.yml"}
    if (any(run[k]!=v for k,v in expected.items()) or run["head_repository"]["full_name"]!=repo
            or run["repository"]["full_name"]!=repo or os.environ["GITHUB_REF"]!="refs/heads/"+branch):
        raise ValueError("Expected a successful fork build and a publish dispatch on its servicing branch")
    name = "release-input-"+str(run["run_attempt"])
    artifacts = gh(f"repos/{repo}/actions/runs/{run_id}/artifacts?name={name}&per_page=100")["artifacts"]
    matches = [a for a in artifacts if a["name"]==name and not a["expired"]]
    if len(matches)!=1:
        raise ValueError("Build candidate is absent or expired; validation-only runs cannot be published")
    if not re.fullmatch(r"[0-9a-f]{40}",run["head_sha"]):
        raise ValueError("Invalid source commit on the build run")
    with open(os.environ["GITHUB_OUTPUT"],"a") as out:
        print("commit="+run["head_sha"],"artifact="+name,
              "artifact_id="+str(int(matches[0]["id"])),sep="\n",file=out)

def verify_inventory(out):
    meta = json.loads((out/"inventory.json").read_text())
    repo,_ = source()
    if meta["repository"]!=repo or meta["commit"]!=os.environ["SOURCE_COMMIT"]:
        raise ValueError("Prepared inventory source mismatch")
    actual = {str(p.relative_to(out)):sha(p) for p in out.rglob("*") if p.is_file() and p!=out/"inventory.json"}
    if actual!=meta["sha256"]:
        raise ValueError("Prepared inventory checksum mismatch")

def check_tag(repo, tag, commit):
    ref = gh(f"repos/{repo}/git/ref/tags/{quote(tag,safe='')}",optional=True)
    if ref:
        obj = ref["object"]
        while obj["type"]=="tag":
            obj = gh(f"repos/{repo}/git/tags/{obj['sha']}")["object"]
        if obj["type"]!="commit" or obj["sha"]!=commit:
            raise ValueError("Tag already identifies another commit")
    return ref is not None

def release_info(repo, tag):
    p = subprocess.run(["gh","release","view",tag,"-R",repo,
                        "--json","isDraft,assets,targetCommitish"],capture_output=True,text=True)
    if p.returncode:
        # gh release view finds drafts too. Auth, network, and API errors must
        # never be mistaken for permission to create a new release.
        if p.stderr.strip().lower() == "release not found":
            return None
        raise RuntimeError(p.stderr.strip() or p.stdout.strip())
    return json.loads(p.stdout)

def check_release(out, repo, tag, commit):
    tag_exists = check_tag(repo,tag,commit)
    info = release_info(repo,tag)
    if info is None:
        return None
    if not tag_exists and (not info["isDraft"] or info["targetCommitish"]!=commit):
        raise ValueError("Existing release does not target the candidate commit")
    intended = [out/"inventory.json",*sorted((out/"files").glob("*"))]
    expected = {p.name:"sha256:"+sha(p) for p in intended}
    actual = {a["name"]:a.get("digest") for a in info["assets"]}
    if actual.keys()-expected.keys():
        raise ValueError("Existing release has unexpected assets")
    for name,digest in actual.items():
        if digest!=expected[name]:
            raise ValueError("Existing release asset differs: "+name)
    if not info["isDraft"] and expected.keys()!=actual.keys():
        raise ValueError("Published release is missing an expected artifact")
    return info

def preflight():
    out = Path("prepared")
    verify_inventory(out)
    repo,_ = source()
    return check_release(out,repo,os.environ["INPUT_TAG"],os.environ["SOURCE_COMMIT"])

def release():
    info = preflight()
    repo,_ = source()
    out = Path("prepared")
    tag,commit = os.environ["INPUT_TAG"],os.environ["SOURCE_COMMIT"]
    if info is None:
        notes = f"Forever CLR build from {repo} at {commit}.\n\n[Build run]({os.environ['GITHUB_SERVER_URL']}/{repo}/actions/runs/{os.environ['INPUT_RUN']})."
        cmd("gh","release","create",tag,"-R",repo,"--target",commit,"--draft","--title",tag,"--notes",notes)
        info = check_release(out,repo,tag,commit)
        if info is None:
            raise RuntimeError("The newly created release could not be read")
    assets = {a["name"] for a in info["assets"]}
    intended = [out/"inventory.json",*sorted((out/"files").glob("*"))]
    for path in intended:
        if path.name not in assets:
            cmd("gh","release","upload",tag,str(path),"-R",repo)
    verified = check_release(out,repo,tag,commit)
    if verified is None or {a["name"] for a in verified["assets"]}!={p.name for p in intended}:
        raise ValueError("GitHub release asset verification failed")
    if verified["isDraft"]:
        cmd("gh","release","edit",tag,"-R",repo,"--draft=false")
    if not check_tag(repo,tag,commit):
        raise ValueError("Published release has no tag for its source commit")

def feed(channel):
    out = Path("prepared")
    if channel=="github-packages":
        preflight()
    else:
        verify_inventory(out)
    files = sorted((out/channel).glob("*.nupkg"))
    if not files:
        print("No selected packages for "+channel)
        return
    repo,_ = source()
    dest = ("https://nuget.pkg.github.com/"+repo.split("/")[0]+"/index.json"
            if channel=="github-packages" else "https://api.nuget.org/v3/index.json")
    # Registry duplicate responses are accepted only after checking the payload below.
    # Work in a clean directory, outside the upstream SDK's global.json and NuGet.Config.
    from registry import push
    for path in files:
        push(path.resolve(),dest,channel)

if __name__=="__main__":
    operation = sys.argv[1]
    if operation=="source":
        release_input()
    elif operation=="check":
        preflight()
    elif operation=="release":
        release()
    elif operation in ("github-packages","nuget-org"):
        feed(operation)
    else:
        raise ValueError(operation)
