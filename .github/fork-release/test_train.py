"""Nonpublishing tests for release eligibility, candidate binding and orchestration."""
import io
import hashlib
import copy
import zipfile
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import train
from installer_signing import FIRST_INVENTORY_SHA256


class TrainTests(unittest.TestCase):
    def test_numeric_scheme(self):
        self.assertEqual(train.train_tag("10.0.13"), "forever-8.0.1130")
        self.assertEqual(train.train_tag("10.0.99"), "forever-8.0.1990")
        self.assertEqual(train.train_tag("10.0.16-r1"), "forever-8.0.1161")
        self.assertEqual(train.train_tag("10.0.16-r9"), "forever-8.0.1169")
        self.assertLess(train.train_tag("10.0.16-r9"), train.train_tag("10.0.17"))
        for version in ("10.0.0", "10.0.100", "11.0.1", "10.0.013", "10.0.16-preview", "10.0.16-r0", "10.0.16-r10"):
            with self.assertRaises(ValueError):
                train.train_tag(version)

    def test_upstream_cadence_uses_published_versions_and_neighboring_channels(self):
        def row(version, date, cves):
            return {"release-version": version,"release-date":date,"cve-list":[{"cve-id":v} for v in cves]}
        rows = {"9.0":[row("9.0.40","2026-12-05",["nine"])],
                "10.0":[row("10.0.15","2026-11-10",["old"]),row("10.0.16","2026-12-08",["ten"]),
                        row("10.0.18","2027-01-12",["next"])],
                "11.0":[row("11.0.1","2026-12-08",["eleven"]),row("11.0.2-rc","2026-12-08",["rc"])]}
        self.assertEqual(train.cadence("10.0.16",rows)[0], {"nine","ten","eleven"})
        with patch.object(train,"api",return_value=[]), self.assertRaisesRegex(ValueError,"Previous"):
            train.cadence("10.0.18",rows)
        releases = [{"tag_name":"forever-8.0.1160","prerelease":False,"draft":False,"published_at":"2026-12-12"}]
        with patch.object(train,"api",return_value=releases):
            self.assertEqual(train.cadence("10.0.18",rows)[0], {"next"})
        with self.assertRaises(ValueError):
            train.cadence("10.0.17",rows)

    def test_correction_requires_previous_release_and_cannot_follow_a_newer_train(self):
        rows = {"10.0": [
            {"release-version": "10.0.16", "release-date": "2026-12-08", "cve-list": [{"cve-id": "first-cve"}]},
            {"release-version": "10.0.17", "release-date": "2027-01-12", "cve-list": []},
        ]}
        public = [{"tag_name": tag, "prerelease": False, "draft": False, "published_at": date} for tag, date in (
            ("forever-8.0.1160", "2026-12-10"), ("forever-8.0.1161", "2026-12-12"),
            ("forever-8.0.1170", "2027-01-13"),
        )]
        with patch.object(train, "api", return_value=public[:1]):
            self.assertEqual(train.cadence("10.0.16-r1", rows), ({"first-cve"}, "2026-12-10", public[0]))
            with self.assertRaisesRegex(ValueError, "1161"):
                train.cadence("10.0.16-r2", rows)
        with patch.object(train, "api", return_value=public[:2]):
            self.assertEqual(train.cadence("10.0.16-r2", rows)[2], public[1])
            self.assertEqual(train.cadence("10.0.17", rows)[2], public[1])
        with patch.object(train, "api", return_value=public):
            with self.assertRaisesRegex(ValueError, "supersedes"):
                train.cadence("10.0.16-r2", rows)

    def test_tracked_issue_gate(self):
        url = "https://github.com/marius-bughiu/runtime/issues/1"
        key = "CVE-2026-1234"
        row = {"id":key,"issue":url,"disposition":"pending"}
        issues = {url:{"state":"open","title":key+" — test","closed_at":None}}
        plan={"advisories":[row]}
        self.assertTrue(train.tracker_status(plan,{key},"2026",issues))
        self.assertTrue(train.tracker_status({"advisories":[]},{key},"2026",issues))
        issues[url].update(state="closed",closed_at="2026-12-15")
        self.assertTrue(train.tracker_status(plan,{key},"2026",issues))
        row["disposition"] = "fixed"
        self.assertEqual(train.tracker_status(plan,{key},"2026",issues),[])
        issues[url]["state_reason"]="not_planned"
        self.assertTrue(train.tracker_status(plan,{key},"2026",issues))

    def test_release_tracker_checks_open_work_and_requires_reviewed_relationships(self):
        advisory = "https://github.com/marius-bughiu/runtime/issues/1"
        work = "https://github.com/marius-bughiu/installer/issues/2"
        extra = "https://github.com/marius-bughiu/sdk/issues/5"
        plan = {"advisories": [{"issue": advisory}], "release_tracker": {"number": 34, "work_items": [work]}}
        children = [
            {"html_url": advisory, "state": "closed"},
            {"html_url": extra, "state": "open"},
        ]
        with patch.object(train, "api", return_value=children):
            self.assertEqual(len(train.release_tracker_status(plan)), 2)
            children.append({"html_url": work, "state": "closed"})
            self.assertEqual(train.release_tracker_status(plan), [f"Open release work: {extra}"])
            children[1]["state"] = "closed"
            self.assertEqual(train.release_tracker_status(plan), [])

    def test_fix_needs_an_actual_regression_and_integration(self):
        repo="runtime"
        sha="a"*40
        row={"id":"CVE-2026-1234","issue":f"https://github.com/{train.OWNER}/{repo}/issues/1",
             "disposition":"fixed","coverage":"Tests boundary cases","commit":sha,"test_source":"source",
             "job":"test-runtime","step":"Regression tests","test":f"https://github.com/{train.OWNER}/{repo}/actions/runs/10"}
        with patch.object(train,"valid_run",return_value={"path":".github/workflows/fork-build.yml"}), self.assertRaisesRegex(ValueError,"Packaging"):
            train.tested_fix(repo,row,sha)
        run={"path":".github/workflows/security-tests.yml","head_sha":sha,"id":10,"run_attempt":1}
        job={"name":"test-runtime","conclusion":"success","steps":[{"name":"Regression tests","conclusion":"skipped"}]}
        with patch.object(train,"valid_run",return_value=run),patch.object(train,"api",return_value={"jobs":[job]}), self.assertRaisesRegex(ValueError,"job/step"):
            train.tested_fix(repo,row,sha)
        with patch.object(train,"tested_fix"), self.assertRaisesRegex(ValueError,"integration"):
            train.evidence(row,{name:(sha,"a") for name in train.BRANCHES})
        row["integrations"]={k:dict(row) for k in ("dotnet","installer")}
        with patch.object(train,"tested_fix") as check:
            train.evidence(row,{name:(sha,"a") for name in train.BRANCHES})
            self.assertEqual(check.call_count,3)
        row["disposition"]="unaffected"
        with self.assertRaisesRegex(ValueError,"rationale"):
            train.evidence(row,{repo:(sha,"a")})

    def test_prior_train_ancestry(self):
        old="a"*40
        new="b"*40
        raw=json.dumps({"components":{r:{"commit":old} for r in train.BRANCHES}}).encode()
        asset={"name":"train-index.json","browser_download_url":"https://example.test/x",
               "digest":"sha256:"+hashlib.sha256(raw).hexdigest()}
        with patch("urllib.request.urlopen",return_value=io.BytesIO(raw)),patch.object(train,"api",return_value={"status":"behind"}), self.assertRaisesRegex(ValueError,"absent"):
            train.previous_sources({"assets":[asset]},{r:(new,"x") for r in train.BRANCHES})

    def test_candidate_binding(self):
        sha="1"*40
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)
            out=path/"files"
            out.mkdir()
            (out/"tool.zip").write_bytes(b"sample")
            inv={"repository":"marius-bughiu/dotnet","commit":sha,"train_version":"10.0.16","product_version":"8.0.1160",
                 "sha256":{"files/tool.zip":train.file_sha(out/"tool.zip")}}
            (path/"inventory.json").write_text(json.dumps(inv))
            digest=train.file_sha(path/"inventory.json")
            train.verify_inventory("dotnet",path,digest,sha,"10.0.16")
            with self.assertRaisesRegex(ValueError,"version-verified"):
                train.verify_inventory("dotnet",path,digest,sha,"10.0.17")
            (out/"tool.zip").write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError,"checksum"):
                train.verify_inventory("dotnet",path,digest,sha,"10.0.16")

    def test_failed_gate_never_dispatches_or_creates_release(self):
        with patch.object(train,"gate",side_effect=ValueError("pending")),patch.object(train,"call") as call, \
                patch("train_publish.publish") as release, self.assertRaisesRegex(ValueError,"pending"):
            train.promote("10.0.16")
        call.assert_not_called()
        release.assert_not_called()

    def test_preview_marker_binds_candidate_and_reviewed_digest(self):
        digest = "f"*64
        info = {"build": 21, "preview": 22, "inventory_sha256":digest}
        with patch.object(train,"valid_run",return_value={"id":21,"run_attempt":1,"head_sha":"1"*40}), \
                patch.object(train,"has_artifact",return_value="prepared-release-1") as inspect:
            train.candidate("runtime",info,"10.0.16")
        self.assertEqual(inspect.call_args.args[-1],f"train-inspected-10.0.16-21-{digest}-")

    def test_windows_gate_compares_build_receipt_preview_inventory_and_reviewed_signer(self):
        source = "a"*40
        exe_hash = "b"*64
        signer = "CN=Project"
        bundle = {"status": "Valid", "signer": signer, "timestamp": "CN=TSA", "sha256": exe_hash}
        signature = dict(bundle, engine=dict(bundle, sha256="c"*64))
        build = {"id": 21, "run_attempt": 1, "head_sha": source}
        preview = {"id": 22, "run_attempt": 2, "head_sha": "d"*40}

        def check(edit_inventory=None, edit_receipt=None, edit_plan=None):
            inventory = {"repository": "marius-bughiu/installer", "commit": source, "train_version": "10.0.16-r1",
                         "product_version": "8.0.1161", "sha256": {"files/installer.exe": exe_hash},
                         "authenticode": copy.deepcopy(signature)}
            receipt = {"source": source, "authenticode": copy.deepcopy(signature)}
            if edit_inventory:
                edit_inventory(inventory)
            if edit_receipt:
                edit_receipt(receipt)
            raw = json.dumps(inventory).encode()
            info = {"build": 21, "preview": 22, "inventory_sha256": hashlib.sha256(raw).hexdigest(),
                    "authenticode_signer": signer}
            if edit_plan:
                edit_plan(info)
            marker = f"train-inspected-10.0.16-r1-21-{info['inventory_sha256']}-"
            with patch.object(train, "valid_run", side_effect=[build, preview]), patch.object(train, "has_artifact"), \
                 patch.object(train, "artifact_info") as lookup, patch.object(train, "read_installer_evidence",
                 side_effect=[raw, json.dumps(receipt).encode()]) as read:
                self.assertEqual(train.candidate("installer", info, "10.0.16-r1")[0], source)
                self.assertEqual([call.args for call in lookup.call_args_list],
                                 [("installer", preview, marker), ("installer", build, "windows-installer-receipt-")])
                self.assertEqual([call.args[-1] for call in read.call_args_list], ["inventory.json", "installer-receipt.json"])

        check()
        for edit in (lambda x: x.pop("authenticode"), lambda x: x.update(commit="d"*40),
                     lambda x: x["sha256"].update({"files/installer.exe": "d"*64}),
                     lambda x: x["authenticode"].update(status="NotSigned"),
                     lambda x: x["authenticode"].update(timestamp=None),
                     lambda x: x["authenticode"]["engine"].update(signer="CN=Unreviewed"),
                     lambda x: x["authenticode"]["engine"].update(status="NotTrusted"),
                     lambda x: x["authenticode"]["engine"].update(timestamp=" "),
                     lambda x: x["authenticode"]["engine"].update(sha256=exe_hash)):
            with self.assertRaises(ValueError):
                check(edit_inventory=edit)
        for edit in (lambda x: x.update(source="d"*40), lambda x: x["authenticode"]["engine"].update(sha256="e"*64)):
            with self.assertRaisesRegex(ValueError, "approved Windows build"):
                check(edit_receipt=edit)
        for edit in (lambda x: x.pop("authenticode_signer"), lambda x: x.update(authenticode_signer="CN=Other"),
                     lambda x: x.update(inventory_sha256="d"*64)):
            with self.assertRaises(ValueError):
                check(edit_plan=edit)

    def test_only_the_published_unsigned_installer_inventory_is_grandfathered(self):
        build = {"id": 21, "run_attempt": 1, "head_sha": "a"*40}
        for version, digest, signing_required in (
                ("10.0.16", FIRST_INVENTORY_SHA256, False), ("10.0.16", "c"*64, True),
                ("10.0.16-r1", FIRST_INVENTORY_SHA256, True), ("10.0.17", FIRST_INVENTORY_SHA256, True)):
            info = {"build": 21, "preview": 22, "inventory_sha256": digest}
            with patch.object(train, "valid_run", return_value=build), patch.object(train, "has_artifact"), \
                 patch.object(train, "signed_installer") as signing:
                train.candidate("installer", info, version)
            self.assertEqual(signing.called, signing_required)

    def test_windows_receipt_is_read_only_from_verified_artifact(self):
        raw = io.BytesIO()
        with zipfile.ZipFile(raw, "w") as archive:
            archive.writestr("installer-receipt.json", b"receipt")
        data = raw.getvalue()
        artifact = {"id": 42, "size_in_bytes": len(data), "digest": "sha256:" + hashlib.sha256(data).hexdigest()}
        with patch("subprocess.check_output", return_value=data):
            self.assertEqual(train.read_installer_evidence(artifact, "installer-receipt.json"), b"receipt")
            with self.assertRaisesRegex(ValueError, "Expected one"):
                train.read_installer_evidence(artifact, "inventory.json")
            with self.assertRaisesRegex(ValueError, "digest mismatch"):
                train.read_installer_evidence(dict(artifact, digest="sha256:" + "a"*64), "installer-receipt.json")

    def test_all_stage_runs_complete_before_one_canonical_release(self):
        events=[]
        resolved={repo:("1"*40,"prepared-release-1") for repo in train.BRANCHES}
        plan={"candidates":{repo:{"build":2,"preview":3,"inventory_sha256":"a"*64} for repo in train.BRANCHES}}
        answer=("f"*40,plan,resolved)
        def local_gh(args):
            name=args[args.index("--repo")+1]
            if args[1:3]==["run","download"]:
                events.append("download")
                return ""
            if args[1:3]==["workflow","run"]:
                self.assertEqual(events.count("download"),7)
                events.append("stage")
                return f"https://github.com/{name}/actions/runs/99"
            raise AssertionError(args)
        with patch.object(train,"gate",return_value=answer) as gate, patch("release.check_tag"), \
                patch.object(train,"api",return_value={"permissions":{"push":True}}), \
                patch.object(train,"call",side_effect=local_gh), patch.object(train,"wait_for_stage",side_effect=lambda *args: events.append("success")), patch.object(train,"stage_jobs"), patch.object(train,"central_complete",return_value=False), \
                patch.object(train,"verify_inventory"), patch("train_publish.publish") as release:
            train.promote("10.0.16")
            self.assertEqual(events.count("success"),7)
            self.assertEqual(events.count("stage"),7)
            self.assertEqual(gate.call_count,2)
            release.assert_called_once()
            self.assertEqual(set(release.call_args.args[-1]),set(train.BRANCHES))
        events.clear()
        with patch.object(train,"gate",side_effect=[answer,ValueError("reopened")]), patch("release.check_tag"), \
                patch.object(train,"api",return_value={"permissions":{"push":True}}), \
                patch.object(train,"call",side_effect=local_gh), patch.object(train,"wait_for_stage",side_effect=lambda *args: events.append("success")), patch.object(train,"stage_jobs"), patch.object(train,"central_complete",return_value=False), \
                patch.object(train,"verify_inventory"), patch("train_publish.publish") as release:
            with self.assertRaisesRegex(ValueError,"reopened"):
                train.promote("10.0.16")
            release.assert_not_called()

    def test_stage_rejects_skipped_registry_job(self):
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)
            feed=path/"nuget-org"
            feed.mkdir()
            (feed/"Forever.test.nupkg").touch()
            jobs=[{"name":"prepare","conclusion":"success"},{"name":"github","conclusion":"skipped"},
                  {"name":"nuget","conclusion":"skipped"}]
            with patch.object(train,"valid_run",return_value={"run_attempt":1}),patch.object(train,"api",return_value={"jobs":jobs}), self.assertRaisesRegex(ValueError,"backend results"):
                train.stage_jobs("runtime",1,path)
            jobs[-1]["conclusion"]="success"
            with patch.object(train,"valid_run",return_value={"run_attempt":1}),patch.object(train,"api",return_value={"jobs":jobs}):
                train.stage_jobs("runtime",1,path)


if __name__ == "__main__":
    unittest.main()
