"""Build, re-ID, restore, and execute a two-package fixture without contacting a feed."""
import json
import os
import subprocess
import tempfile
import zipfile
from pathlib import Path
from xml.etree import ElementTree as ET
from packages import PROJECT_URL, child, metadata, prepare

def dotnet(path, *args):
    subprocess.run(["dotnet",*args],cwd=path,check=True)

def check(tmp):
    major = os.environ.get("FORK_VALIDATION_SDK_MAJOR")
    if major:
        if not major.isdecimal():
            raise ValueError("Expected an SDK major version")
        (tmp/"global.json").write_text(json.dumps({"sdk": {"version": major+".0.100", "rollForward": "latestFeature"}}))
    else:
        major = subprocess.check_output(["dotnet", "--version"], cwd=tmp, text=True).strip().split(".")[0]
    target = "net" + major + ".0"
    stage=tmp/"stage"
    packages=stage/"packages"
    packages.mkdir(parents=True)
    (tmp/"NuGet.Config").write_text("<configuration><packageSources><clear/></packageSources></configuration>")
    for name in ("One","Two"):
        folder=tmp/name
        folder.mkdir()
        dependency = '<ItemGroup><ProjectReference Include="../One/One.csproj"/></ItemGroup>' if name=="Two" else ""
        props = '<ItemGroup><None Update="NuGet.TestOne.props" Pack="true" PackagePath="buildTransitive/"/></ItemGroup>' if name=="One" else ""
        (folder/f"{name}.csproj").write_text(f'''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
        <TargetFramework>{target}</TargetFramework><PackageId>NuGet.Test{name}</PackageId>
        <PackageTags>fixture NET8</PackageTags><Copyright>Upstream copyright</Copyright>
        <PackageProjectUrl>https://example.test/</PackageProjectUrl><PackageLicenseExpression>MIT</PackageLicenseExpression>
        <AssemblyName>Original.{name}</AssemblyName><Version>1.0.0</Version></PropertyGroup>{dependency}{props}</Project>''')
        (folder/"Code.cs").write_text('public class A {public static string Value => "ok";}' if name=="One" else
                                     'public class B {public static string Value => A.Value;}')
        if name=="One":
            (folder/"NuGet.TestOne.props").write_text('<Project><PropertyGroup><PrefixImport>ok</PrefixImport></PropertyGroup></Project>')
        dotnet(folder,"pack","-c","Release","-o",str(packages))
    out=tmp/"out"
    prepare(stage,out,"marius-bughiu/NuGet.Client","a"*40,"TestPrefix")
    for source in packages.glob("*.nupkg"):
        for channel,prefix in [("github-packages",""),("nuget-org","TestPrefix.")]:
            with zipfile.ZipFile(source) as a, zipfile.ZipFile(out/channel/(prefix+source.name)) as b:
                _, _, original, original_id, _ = metadata(a)
                _, _, prepared, prepared_id, _ = metadata(b)
                assert prepared_id == prefix + original_id
                for key in ("authors", "copyright", "license"):
                    assert child(prepared,key).text == child(original,key).text
                assert child(prepared,"title").text == "Forever CLR build of " + original_id
                assert child(prepared,"description").text == (
                    f"Forever CLR community build of {original_id} for .NET 8 post-EOL maintenance. "
                    + child(original,"description").text)
                assert child(prepared,"projectUrl").text == PROJECT_URL
                assert child(prepared,"tags").text.split() == ["fixture","NET8","ForeverCLR","dotnet-8","post-EOL"]
                assert child(prepared,"repository").get("url") == "https://github.com/marius-bughiu/NuGet.Client"
                assert child(prepared,"repository").get("commit") == "a"*40
                for n in a.namelist():
                    if n.endswith(".dll"):
                        assert a.read(n)==b.read(n),n
    app=tmp/"Consumer"
    app.mkdir()
    (app/"Consumer.csproj").write_text(f'''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
        <OutputType>Exe</OutputType><TargetFramework>{target}</TargetFramework></PropertyGroup>
        <ItemGroup><PackageReference Include="TestPrefix.NuGet.TestTwo" Version="1.0.0"/></ItemGroup>
        <Target Name="VerifyImport" BeforeTargets="CoreCompile"><Error Condition="'$(PrefixImport)' != 'ok'" Text="Package props missing"/></Target></Project>''')
    (app/"Program.cs").write_text('return B.Value=="ok" && typeof(A).Assembly.GetName().Name=="Original.One" && typeof(B).Assembly.GetName().Name=="Original.Two" ? 0 : 1;')
    dotnet(app,"restore","--source",str(out/"nuget-org"),"--packages",str(tmp/"cache"))
    dotnet(app,"run","--no-restore")
    trained=tmp/"train"
    prepare(stage,trained,"marius-bughiu/NuGet.Client","a"*40,"Forever","10.0.16")
    report=json.loads((trained/"inventory.json").read_text())
    assert report["train_version"]=="10.0.16" and report["product_version"]=="8.0.1160"
    for original in packages.glob("*.nupkg"):
        with zipfile.ZipFile(original) as before:
            *_, old_id, old_version=metadata(before)
            with zipfile.ZipFile(trained/"github-packages"/original.name) as gh:
                assert metadata(gh)[-2:]==(old_id,old_version)
            with zipfile.ZipFile(trained/"nuget-org"/("Forever."+old_id+".8.0.1160.nupkg")) as after:
                _,_,meta,pkg_id,version=metadata(after)
                assert (pkg_id,version)==("Forever."+old_id,"8.0.1160")
                properties=next(n for n in after.namelist() if n.endswith(".psmdcp"))
                core=ET.fromstring(after.read(properties))
                assert child(core,"identifier").text==pkg_id and child(core,"version").text==version
                for item in before.namelist():
                    if item.endswith(".dll"): assert before.read(item)==after.read(item)
                if old_id=="NuGet.TestTwo":
                    dep=meta.find(".//{*}dependency")
                    assert dep.get("id")=="Forever.NuGet.TestOne" and dep.get("version")=="[8.0.1160]"
    project=app/"Consumer.csproj"
    project.write_text(project.read_text().replace("TestPrefix.NuGet.TestTwo", "Forever.NuGet.TestTwo").replace('Version="1.0.0"', 'Version="8.0.1160"'))
    dotnet(app,"restore","--source",str(trained/"nuget-org"),"--packages",str(tmp/"train-cache"))
    dotnet(app,"run","--no-restore")
    print("Both ordinary and train packages restore and run with their original assemblies.")

if __name__=="__main__":
    with tempfile.TemporaryDirectory() as d:
        os.environ["DOTNET_CLI_HOME"]=d
        check(Path(d))
