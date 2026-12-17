"""Verify canonical release assembly, interrupted uploads and retries without network access."""
import json
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

import train_publish as train


class TrainPublication(unittest.TestCase):
    def test_release_notes_include_shared_framework_download(self):
        tag = "forever-8.0.1160"
        asset = "aspnetcore--aspnetcore-shared-framework-8.0.1160-linux-x64.tar.gz"
        components = {repo: {"assets": [], "source": "", "build": "", "preview": ""} for repo in train.PRODUCTS}
        components["aspnetcore"]["assets"].append(asset)
        index = {"tag": tag, "upstream": "10.0.16", "revision": 0, "plan_url": "", "components": components}
        runs = dict.fromkeys(train.PRODUCTS, 1)
        self.assertIn(f"[Linux x64 ASP.NET Core runtime archive]({train.PROJECT_URL}/releases/download/{tag}/{asset})",
                      train.release_notes(index, runs))

    def test_partial_and_complete(self):
        version, tag, plan_sha = "10.0.16-r1", "forever-8.0.1161", "a"*40
        remote = {"info": None, "tag": None, "fail_upload": True, "uploads": 0}
        contents = {}
        created_notes = []

        def check_ref(repo, requested_tag, commit):
            self.assertEqual((repo, requested_tag, commit), (train.CENTRAL, tag, plan_sha))
            if remote["tag"] and remote["tag"] != commit:
                raise ValueError("Tag already identifies another commit")
            return bool(remote["tag"])

        def command(gh, release, action, requested_tag, *args):
            self.assertEqual((gh, release, requested_tag), ("gh", "release", tag))
            self.assertEqual(args[args.index("-R")+1], train.CENTRAL)
            if action == "create":
                self.assertIn("--draft", args)
                remote["info"] = {"isDraft": True, "targetCommitish": args[args.index("--target")+1], "assets": []}
                created_notes.append(args[args.index("--notes")+1])
            elif action == "upload":
                if remote["fail_upload"] and remote["uploads"] == 2:
                    raise IOError("Interrupted")
                path = Path(args[0])
                self.assertNotIn(path.name, contents)
                contents[path.name] = path.read_bytes()
                remote["info"]["assets"].append({"name": path.name, "digest": "sha256:"+train.sha(path)})
                remote["uploads"] += 1
            elif action == "edit":
                self.assertIn("--draft=false", args)
                self.assertIn("train-index.json", contents)
                self.assertIn("SHA256SUMS", contents)
                remote["info"]["isDraft"] = False
                remote["tag"] = plan_sha
            else:
                self.fail(action)

        with tempfile.TemporaryDirectory() as tmp:
            plan = {"upstream": "10.0.16", "revision": 1, "advisories": [], "candidates": {}}
            paths, runs = {}, {}
            for i, repo in enumerate(sorted(train.PRODUCTS), 1):
                root = paths[repo] = Path(tmp)/repo
                runs[repo] = 100+i
                (root/"files").mkdir(parents=True)
                binary = root/"files"/("product.exe" if repo == "installer" else "product.zip")
                binary.write_bytes(repo.encode())
                digests = {"files/" + binary.name: train.sha(binary)}
                if repo == "NuGet.Client":
                    dest = root/"nuget-org"
                    dest.mkdir()
                    pkg = dest/"ForeverCLR.NuGet.Test.1.0.0.nupkg"
                    with zipfile.ZipFile(pkg, "w") as archive:
                        archive.writestr("ForeverCLR.NuGet.Test.nuspec", "<package><metadata>"
                                         "<id>ForeverCLR.NuGet.Test</id><version>1.0.0</version></metadata></package>")
                    digests["nuget-org/"+pkg.name] = train.sha(pkg)
                inv = root/"inventory.json"
                inventory = {"repository": "marius-bughiu/"+repo, "commit": "b"*40, "sha256": digests}
                if repo == "installer":
                    bundle = {"status": "Valid", "signer": "CN=Project", "timestamp": "CN=TSA", "sha256": train.sha(binary)}
                    inventory["authenticode"] = dict(bundle, engine=dict(bundle, sha256="d"*64))
                inv.write_text(json.dumps(inventory))
                plan["candidates"][repo] = {"build": i, "preview": i+10, "inventory_sha256": train.sha(inv)}
            plan["candidates"]["installer"]["authenticode_signer"] = "CN=Project"
            args = (version, tag, plan_sha, plan, paths)
            with (patch.object(train, "check_tag", side_effect=check_ref),
                  patch.object(train, "release_info", side_effect=lambda *a: remote["info"]),
                  patch.object(train, "cmd", side_effect=command) as gh):
                with self.assertRaisesRegex(ValueError, "seven components"):
                    train.publish(*args, {})
                gh.assert_not_called()
                with self.assertRaisesRegex(IOError, "Interrupted"):
                    train.publish(*args, runs)
                self.assertTrue(remote["info"]["isDraft"])
                self.assertIsNone(remote["tag"])
                remote["fail_upload"] = False
                train.publish(*args, {repo: i+200 for repo,i in runs.items()})
                self.assertFalse(remote["info"]["isDraft"])
                self.assertEqual(remote["tag"], plan_sha)
                self.assertIn("/actions/runs/101", created_notes[0])
                index = json.loads(contents["train-index.json"])
                self.assertEqual(index["plan_commit"], plan_sha)
                self.assertEqual(index["components"]["installer"]["authenticode"]["engine"]["sha256"], "d"*64)
                self.assertIn("certificate by [SignPath Foundation]", created_notes[0])
                self.assertIn(f"/blob/{plan_sha}/README.md#code-signing-policy", created_notes[0])
                self.assertEqual(set(index["components"]), set(train.PRODUCTS))
                self.assertEqual(index["components"]["NuGet.Client"]["packages"][0]["id"], "ForeverCLR.NuGet.Test")
                self.assertEqual(contents["runtime--product.zip"], b"runtime")
                self.assertIn(b"runtime--inventory.json", contents["SHA256SUMS"])
                hashes = contents["SHA256SUMS"].decode().splitlines()
                self.assertEqual({row.split("  ")[1] for row in hashes}, contents.keys()-{"SHA256SUMS"})
                calls = gh.call_count
                train.publish(*args, runs)
                self.assertEqual(gh.call_count, calls)
                remote["info"]["assets"][0]["digest"] = "sha256:wrong"
                with self.assertRaisesRegex(ValueError, "differ"):
                    train.publish(*args, runs)
                remote["tag"] = "c"*40
                with self.assertRaisesRegex(ValueError, "another commit"):
                    train.publish(*args, runs)
                (paths["runtime"]/"files"/"product.zip").write_bytes(b"unexpected local change")
                with self.assertRaisesRegex(ValueError, "invalid artifact or digest"):
                    train.publish(*args, runs)
                self.assertEqual(gh.call_count, calls)


if __name__ == "__main__":
    unittest.main()
