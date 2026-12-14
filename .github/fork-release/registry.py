import base64
import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path
from xml.etree import ElementTree as ET

from packages import metadata

def contents(path):
    with zipfile.ZipFile(path) as z:
        hashes = {}
        for n in z.namelist():
            if n==".signature.p7s" or n.endswith("/"):
                continue
            data=z.read(n)
            # nuget.org adds a repository signature and may register its content type.
            if n=="[Content_Types].xml":
                items=ET.fromstring(data)
                data=repr(sorted((e.tag,tuple(sorted(e.attrib.items()))) for e in items
                                 if e.get("Extension","").lower()!="p7s" and e.get("PartName")!="/.signature.p7s")).encode()
            hashes[n]=hashlib.sha256(data).hexdigest()
        return hashes

def normalized(version):
    core,sep,label = version.split("+",1)[0].lower().partition("-")
    fields = [str(int(n)) for n in core.split(".")]
    fields += ["0"]*max(0,3-len(fields))
    if len(fields)==4 and fields[-1]=="0":
        fields.pop()
    return ".".join(fields)+sep+label

def verify_duplicate(path,feed,token,channel):
    def request(url):
        req=urllib.request.Request(url)
        if channel=="github-packages" and urllib.parse.urlsplit(url).hostname=="nuget.pkg.github.com":
            auth=base64.b64encode((os.environ["GITHUB_ACTOR"]+":"+token).encode()).decode()
            req.add_unredirected_header("Authorization","Basic "+auth)
        return urllib.request.urlopen(req,timeout=60)
    with request(feed) as response:
        index=json.load(response)
    def is_package_base(resource):
        types = resource.get("@type", [])
        if isinstance(types, str):
            types = [types]
        return any(t.startswith("PackageBaseAddress/") for t in types)
    base=next(r["@id"] for r in index["resources"] if is_package_base(r)).rstrip("/")
    with zipfile.ZipFile(path) as z:
        *_,pkg_id,version=metadata(z)
    name=pkg_id.lower()
    version=normalized(version)
    url=f"{base}/{name}/{version}/{name}.{version}.nupkg"
    with tempfile.TemporaryDirectory() as tmp:
        existing=Path(tmp)/"existing.nupkg"
        # A feed may return conflict before its download endpoint serves the
        # indexed package. Only a verified match can complete this retry.
        delays = (2, 5, 10, 20, 40, 60, 60)
        for attempt in range(len(delays) + 1):
            try:
                with request(url) as remote, existing.open("wb") as target:
                    shutil.copyfileobj(remote,target)
                break
            except urllib.error.HTTPError as error:
                if error.code not in (404, 408, 429, 500, 502, 503, 504) or attempt == len(delays):
                    raise
                retry_after = error.headers.get("Retry-After", "")
                delay = min(60, int(retry_after)) if retry_after.isdigit() else delays[attempt]
                time.sleep(delay)
        if contents(existing)!=contents(path):
            raise RuntimeError(f"A different {pkg_id} {version} already exists on {channel}; bump the source package version")

def push(path,destination,channel):
    token=os.environ["PACKAGE_TOKEN"]
    with tempfile.TemporaryDirectory() as tmp:
        # A named source lets NuGet authenticate discovery as well as the upload.
        cfg=Path(tmp)/"NuGet.Config"
        cfg.write_text(f'<configuration><packageSources><clear/><add key="release" value="{destination}"/></packageSources></configuration>')
        env=os.environ.copy()
        if channel=="github-packages":
            env["NuGetPackageSourceCredentials_release"]="Username="+env["GITHUB_ACTOR"]+";Password="+token+";ValidAuthenticationTypes=Basic"
        result=subprocess.run(["dotnet","nuget","push",str(path),"--source","release","--api-key",token,"--no-symbols"],
                              capture_output=True,text=True,cwd=tmp,env=env)
    if result.returncode:
        message=(result.stdout+result.stderr).replace(token,"[redacted]")
        if "409" not in message and "already exists" not in message.lower():
            raise RuntimeError(message)
        verify_duplicate(path,destination,token,channel)
    print(f"{channel}: {path.name}",flush=True)
