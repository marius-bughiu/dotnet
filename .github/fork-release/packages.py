"""Prepare two NuGet feeds without rebuilding or modifying assemblies."""
import argparse
import copy
import hashlib
import json
import re
import shutil
import zipfile
from pathlib import Path, PurePosixPath
from xml.dom import minidom
from xml.etree import ElementTree as ET

PRODUCTS = {"dotnet", "runtime", "aspnetcore", "sdk", "installer", "NuGet.Client", "diagnostics"}
ARCHIVES = (".tar.gz", ".tgz", ".zip", ".exe", ".msi", ".pkg", ".deb", ".rpm")
PUBLIC_LIBRARY_IDS = {
    "system.formats.cbor", "system.security.cryptography.cose", "system.net.http.winhttphandler",
    "microsoft.aspnetcore.mvc.newtonsoftjson", "microsoft.aspnetcore.jsonpatch",
    "microsoft.aspnetcore.grpc.jsontranscoding", "microsoft.diagnostics.netcore.client",
    "microsoft.dotnet.apicompat.tool", "microsoft.dotnet.apicompat.task", "microsoft.net.build.containers",
    "dotnet-dump", "dotnet-sos", "dotnet-trace", "dotnet-counters", "dotnet-gcdump",
    "dotnet-stack", "dotnet-symbol", "dotnet-dsrouter", "dotnet-diagnostic",
}
ID = re.compile(r"[A-Za-z0-9_]+(?:[.-][A-Za-z0-9_]+)*")
VERSION = re.compile(r"[0-9]+(?:\.[0-9]+){0,3}(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?")

def sha(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024*1024),b""):
            digest.update(block)
    return digest.hexdigest()

def child(parent, name):
    return parent.find("{*}" + name)

def qname(parent, name):
    return parent.tag.rpartition("}")[0] + "}" + name if "}" in parent.tag else name

def xml(root):
    # NuGet and OPC consumers expect a default namespace, rather than prefixed elements.
    if "}" in root.tag:
        ET.register_namespace("", root.tag[1:].split("}",1)[0])
    return ET.tostring(root, encoding="utf-8", xml_declaration=True)

def metadata(z):
    entries = z.namelist()
    if len({s.casefold() for s in entries}) != len(entries):
        raise ValueError("Duplicate or case-colliding NuGet entry")
    if any(n.lower() == ".signature.p7s" for n in entries):
        raise ValueError("Expected an unsigned package built by this fork")
    if any(PurePosixPath(n).is_absolute() or ".." in PurePosixPath(n).parts or "\\" in n for n in entries):
        raise ValueError("Invalid NuGet entry path")
    manifests = [n for n in entries if "/" not in n and n.lower().endswith(".nuspec")]
    if len(manifests) != 1:
        raise ValueError("Expected one root nuspec")
    manifest = manifests[0]
    root = ET.fromstring(z.read(manifest))
    meta = child(root, "metadata")
    pkg_id, version = child(meta, "id").text, child(meta, "version").text
    if not ID.fullmatch(pkg_id) or not VERSION.fullmatch(version):
        raise ValueError("Invalid package identity")
    return manifest, root, meta, pkg_id, version

def public_product(component, pkg_id):
    return (pkg_id.lower() in PUBLIC_LIBRARY_IDS or
            (component == "NuGet.Client" and pkg_id.lower().startswith("nuget.")))

def rename_core_identifier(data, old_id, new_id):
    # Keep namespace prefixes that can appear in xsi:type attribute values.
    props = minidom.parseString(data)
    for node in props.getElementsByTagNameNS("http://purl.org/dc/elements/1.1/", "identifier"):
        if node.firstChild and node.firstChild.nodeValue == old_id:
            node.firstChild.nodeValue = new_id
    return props.toxml(encoding="utf-8")

def rewrite(source, destination, repo, commit, names):
    with zipfile.ZipFile(source) as zin:
        manifest, root, meta, old_id, version = metadata(zin)
        new_id = names.get(old_id.casefold(), old_id)
        if len(new_id) > 100:
            raise ValueError("Public package ID exceeds NuGet's 100-character limit: " + new_id)
        rebrand = old_id != new_id
        new_manifest = new_id+".nuspec" if rebrand else manifest
        child(meta, "id").text = new_id
        origin = child(meta, "repository")
        if origin is None:
            origin = ET.SubElement(meta, qname(meta,"repository"))
        origin.attrib.update(type="git",url="https://github.com/"+repo,commit=commit)
        for dep in meta.findall(".//{*}dependency"):
            actual = dep.get("id","")
            if actual.casefold() in names:
                dep.set("id",names[actual.casefold()])
        if rebrand:
            title = child(meta, "title")
            if title is None:
                title = ET.SubElement(meta, qname(meta,"title"))
            title.text = f"Forever CLR build of {old_id}"
            description = child(meta, "description")
            if description is not None:
                description.text = f"Forever CLR build of {old_id} from {repo}. " + (description.text or "")
        output = destination/f"{new_id}.{version}.nupkg"
        if output.exists():
            raise ValueError("Duplicate staged package: "+str(output))
        with zipfile.ZipFile(output,"x",compression=zipfile.ZIP_DEFLATED) as zout:
            for info in zin.infolist():
                name = info.filename
                data = zin.read(name)
                outname = name
                if name == manifest:
                    outname, data = new_manifest, xml(root)
                elif rebrand and name == "_rels/.rels":
                    rels = ET.fromstring(data)
                    for rel in rels:
                        if rel.get("Type","").endswith("/manifest") and rel.get("Target","").lstrip("/") == manifest:
                            rel.set("Target","/"+new_manifest)
                    data = xml(rels)
                elif rebrand and name == "[Content_Types].xml":
                    types = ET.fromstring(data)
                    for entry in types:
                        if entry.get("PartName") == "/"+manifest:
                            entry.set("PartName","/"+new_manifest)
                    data = xml(types)
                elif rebrand and name.endswith(".psmdcp"):
                    data = rename_core_identifier(data, old_id, new_id)
                elif (rebrand and old_id.casefold() == "microsoft.net.build.containers" and
                      name.casefold().endswith("/microsoft.net.build.containers.targets")):
                    # The target detects a direct PackageReference by ID. Leave task,
                    # file and assembly names, including MSBuildThisFileName, intact.
                    element = b"<_ContainersPackageIdentity>" + old_id.encode() + b"</_ContainersPackageIdentity>"
                    data = data.replace(element, element.replace(old_id.encode(), new_id.encode()))
                dest_info = copy.copy(info)
                dest_info.filename = outname
                zout.writestr(dest_info,data)
                parts = PurePosixPath(name)
                if (rebrand and parts.parts and parts.parts[0].lower() in {"build","buildtransitive","buildmultitargeting"}
                        and parts.stem.casefold() == old_id.casefold() and parts.suffix.lower() in {".props",".targets"}):
                    alias = str(parts.with_name(new_id + parts.suffix))
                    if alias.casefold() in {n.casefold() for n in zin.namelist()}:
                        raise ValueError("MSBuild import already exists: "+alias)
                    project = ET.Element("Project", xmlns="http://schemas.microsoft.com/developer/msbuild/2003")
                    ET.SubElement(project,"Import",Project="$(MSBuildThisFileDirectory)"+parts.name)
                    aliasinfo = copy.copy(info)
                    aliasinfo.filename = alias
                    zout.writestr(aliasinfo,xml(project))
    return output

def inventory(stage):
    files = []
    for path in sorted(stage.rglob("*")):
        if path.is_symlink():
            raise ValueError("Symlinks must be inside a release archive")
        if path.is_dir():
            continue
        relative = path.relative_to(stage)
        if len(relative.parts)!=2 or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._+-]*",path.name):
            raise ValueError("Unexpected staged path: "+str(relative))
        kind = relative.parts[0]
        if not ((kind=="files" and path.name.lower().endswith(ARCHIVES)) or
                (kind=="packages" and path.name.lower().endswith(".nupkg") and not path.name.lower().endswith(".symbols.nupkg"))):
            raise ValueError("Unexpected artifact: "+str(relative))
        if not path.stat().st_size:
            raise ValueError("Empty artifact: "+str(relative))
        files.append(path)
    if not files:
        raise ValueError("No build products")
    return files

def prepare(stage, out, repo, commit, prefix):
    component = repo.split("/")[-1]
    if component not in PRODUCTS or not re.fullmatch("[0-9a-f]{40}",commit):
        raise ValueError("Unrecognized release source")
    if prefix and not ID.fullmatch(prefix):
        raise ValueError("Invalid public package prefix")
    paths = inventory(stage)
    for name in ("files","github-packages","nuget-org"):
        (out/name).mkdir(parents=True,exist_ok=False)
    packages = {}
    for path in paths:
        if path.parent.name=="files":
            shutil.copyfile(path,out/"files"/path.name)
        else:
            with zipfile.ZipFile(path) as z:
                *_,pkg_id,version = metadata(z)
            if pkg_id.casefold() in packages:
                raise ValueError("Duplicate package ID in candidate: "+pkg_id)
            packages[pkg_id.casefold()] = (pkg_id,path)
    names = {key:prefix+"."+pkg for key,(pkg,path) in packages.items() if prefix and public_product(component,pkg)}
    for key,(pkg,path) in packages.items():
        rewrite(path,out/"github-packages",repo,commit,{})
        if key in names:
            rewrite(path,out/"nuget-org",repo,commit,names)
    if any((out/"files").iterdir()):
        (out/"files"/"SHA256SUMS").write_text("".join(
            f"{sha(p)}  {p.name}\n" for p in sorted((out/"files").iterdir())))
    sums = {str(p.relative_to(out)):sha(p) for p in sorted(out.rglob("*")) if p.is_file()}
    (out/"inventory.json").write_text(json.dumps({"repository":repo,"commit":commit,"sha256":sums},indent=2)+"\n")
    print("\n".join(sums))

if __name__=="__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("stage",type=Path)
    parser.add_argument("out",type=Path)
    parser.add_argument("repository")
    parser.add_argument("commit")
    parser.add_argument("--prefix",default="")
    args = parser.parse_args()
    prepare(args.stage,args.out,args.repository,args.commit,args.prefix)
