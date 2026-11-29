"""Offline publication tests: no test can call GitHub or upload a real asset."""
import contextlib
import importlib.util
import io
import json
from pathlib import Path
import plistlib
import stat
import subprocess
import tempfile
import unittest
from unittest import mock
import zipfile


SPEC = importlib.util.spec_from_file_location("publish_release", Path(__file__).parents[1] / "publish-release.py")
release = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(release)
TAG, VERSION, BUILD, SHA = "v0.1.59", "0.1.59", "60", "a" * 40


def write_json(path, value):
    path.write_text(json.dumps(value), encoding="utf-8")


def zip_write(archive, name, data, executable=False, symlink=False):
    info = zipfile.ZipInfo(name)
    info.create_system = 3
    info.external_attr = ((stat.S_IFLNK | 0o777) if symlink else (stat.S_IFREG | (0o755 if executable else 0o644))) << 16
    archive.writestr(info, data)


def make_inputs(root):
    for platform, name in release.PACKAGES.items():
        with zipfile.ZipFile(root / name, "w", zipfile.ZIP_DEFLATED) as archive:
            if platform == "Windows":
                zip_write(archive, "iPlex.exe", b"MZfixture")
                zip_write(archive, "Icons/Prismatic Note Dark.ico", b"icon")
                for notice in release.NOTICES:
                    zip_write(archive, "Notices/" + notice, b"license")
            else:
                prefix = "iPlex.app/" if platform == "macOS" else "Payload/iPlex.app/"
                info = {
                    "CFBundleIdentifier": "net.bentley734.musicroom" + ("" if platform == "macOS" else "." + platform.lower()),
                    "CFBundleExecutable": "iPlex", "CFBundleShortVersionString": VERSION, "CFBundleVersion": BUILD,
                }
                if platform == "macOS":
                    zip_write(archive, prefix + "Contents/Info.plist", plistlib.dumps(info))
                    zip_write(archive, prefix + "Contents/MacOS/iPlex", b"universal fixture", executable=True)
                    zip_write(archive, prefix + "Contents/Frameworks/libVLCKit.dylib", b"vlc")
                else:
                    info["DTPlatformName"] = "iphoneos" if platform == "iOS" else "appletvos"
                    zip_write(archive, prefix + "Info.plist", plistlib.dumps(info))
                    zip_write(archive, prefix + "iPlex", b"arm64 fixture", executable=True)
                    vlc = "MobileVLCKit" if platform == "iOS" else "TVVLCKit"
                    for framework in ("ToolDriveMobile", vlc):
                        base = prefix + f"Frameworks/{framework}.framework/"
                        zip_write(archive, base + "Info.plist", plistlib.dumps({"CFBundleExecutable": framework}))
                        zip_write(archive, base + framework, b"framework", executable=True)
        path = root / name
        if platform == "Windows":
            manifest = {"application_version": VERSION + ".0", "source_commit": SHA,
                        "built_zip_sha256": release.sha256(path)}
        else:
            manifest = {"platform": platform, "version": VERSION, "build": BUILD,
                        "source_commit": SHA, "artifact": name, "artifact_sha256": release.sha256(path),
                        "artifact_bytes": path.stat().st_size}
        write_json(root / release.MANIFESTS[platform], manifest)


class FakeGh:
    """Stateful subprocess.run replacement exercising real gh argument construction."""
    def __init__(self, existing=None, tagged=True):
        self.release = existing
        self.tag_sha = SHA if tagged else None
        self.remote = {}
        self.events = []
        self.corrupt_upload = False
        self.tag_queries = 0
        self.change_tag_before_publish = False
        self.latest = None
        self.tag_kind = "commit"

    def run(self, command, input=None, **kwargs):
        assert command[0] == "gh"
        if command[1:3] == ["release", "upload"]:
            assert self.release["draft"], "Publication helper tried to upload to a published release"
            assert "--clobber" not in command
            path = Path(command[4])
            self.events.append(("upload", path.name))
            self.remote[path.name] = {
                "name": path.name, "size": path.stat().st_size, "state": "uploaded",
                "digest": "sha256:" + ("0" * 64 if self.corrupt_upload else release.sha256(path)),
            }
            return subprocess.CompletedProcess(command, 0, "Uploaded asset\n", "")
        assert command[1] == "api"
        endpoint = command[2].removeprefix("repos/Bentley734/iPlex/")
        method = command[command.index("--method") + 1]
        payload = json.loads(input) if input else None
        self.events.append((method, endpoint, payload))
        result, status = None, 0
        if endpoint == f"commits/{SHA}":
            result = {"sha": SHA}
        elif endpoint == f"git/ref/tags/{TAG}":
            self.tag_queries += 1
            if self.change_tag_before_publish and self.tag_queries > 1:
                self.tag_sha = "b" * 40
            result = {"ref": "refs/tags/" + TAG, "object": {
                "type": self.tag_kind, "sha": self.tag_sha if self.tag_kind == "commit" else "c" * 40,
            }} if self.tag_sha else None
            status = 0 if result else 1
        elif endpoint == f"commits/tags/{TAG}":
            result = {"sha": self.tag_sha} if self.tag_sha else None
            status = 0 if result else 1
        elif endpoint == f"releases/tags/{TAG}":
            result = self.release
            status = 0 if result else 1
        elif endpoint == "releases/latest":
            result = self.latest
            status = 0 if result else 1
        elif endpoint == "releases" and method == "POST":
            assert payload["draft"] is True and payload["target_commitish"] == SHA
            self.release = {"id": 7, **payload, "html_url": "https://github.com/Bentley734/iPlex/releases/tag/" + TAG}
            # New release drafts can leave tag creation until publication.
            result = self.release
        elif endpoint.startswith("releases/7/assets?"):
            result = list(self.remote.values())
        elif endpoint == "releases/7" and method == "GET":
            result = self.release
        elif endpoint == "releases/7" and method == "PATCH":
            assert payload == {"draft": False, "prerelease": False, "make_latest": "true"}
            self.release.update(payload)
            result = self.release
        else:
            raise AssertionError(f"Unexpected gh command: {command}")
        return subprocess.CompletedProcess(command, status, json.dumps(result) if not status else "", "HTTP 404: Not Found" if status else "")

    def github(self):
        return release.GitHub("Bentley734/iPlex", self.run)


class PublishReleaseTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        make_inputs(self.root)

    def validated(self):
        return release.validate_inputs(TAG, SHA, self.root)

    def change_manifest(self, platform, **changes):
        path = self.root / release.MANIFESTS[platform]
        data = json.loads(path.read_text())
        data.update(changes)
        write_json(path, data)

    def add_member(self, platform, name, symlink=False):
        path = self.root / release.PACKAGES[platform]
        with zipfile.ZipFile(path, "a") as archive:
            zip_write(archive, name, b"bad", symlink=symlink)
        changes = {"built_zip_sha256": release.sha256(path)} if platform == "Windows" else {
            "artifact_sha256": release.sha256(path), "artifact_bytes": path.stat().st_size}
        self.change_manifest(platform, **changes)

    def test_missing_each_platform_stops_before_any_github_call_or_outputs(self):
        for platform, name in release.PACKAGES.items():
            with self.subTest(platform=platform):
                path = self.root / name
                data = path.read_bytes()
                path.unlink()
                with mock.patch.object(release.subprocess, "run") as gh, contextlib.redirect_stderr(io.StringIO()):
                    code = release.main(["--tag", TAG, "--source-commit", SHA, "--assets-dir", str(self.root), "--repo", "Bentley734/iPlex"])
                self.assertEqual(code, 1)
                gh.assert_not_called()
                self.assertFalse((self.root / "SHA256SUMS").exists())
                self.assertFalse((self.root / "release-provenance.json").exists())
                path.write_bytes(data)

    def test_windows_and_apple_checksum_mismatches_are_rejected(self):
        for platform in ("Windows", "iOS"):
            with self.subTest(platform=platform):
                path = self.root / release.PACKAGES[platform]
                original = path.read_bytes()
                path.write_bytes(original + b"changed")
                with self.assertRaisesRegex(release.ReleaseError, "Checksum mismatch"):
                    self.validated()
                path.write_bytes(original)

    def test_source_commit_mismatch_is_rejected(self):
        self.change_manifest("tvOS", source_commit="b" * 40)
        with self.assertRaisesRegex(release.ReleaseError, "Source commit mismatch"):
            self.validated()

    def test_builds_must_match(self):
        self.change_manifest("iOS", build="61")
        with self.assertRaisesRegex(release.ReleaseError, "build numbers do not match"):
            self.validated()

    def test_manifest_version_mismatch_is_rejected(self):
        self.change_manifest("macOS", version="0.1.58")
        with self.assertRaisesRegex(release.ReleaseError, "Version mismatch"):
            self.validated()

    def test_archive_traversal_is_rejected_even_with_matching_manifest_hash(self):
        self.add_member("macOS", "iPlex.app/../../outside")
        with self.assertRaisesRegex(release.ReleaseError, "Unsafe ZIP member"):
            self.validated()

    def test_archive_symlink_is_rejected(self):
        self.add_member("macOS", "iPlex.app/link", symlink=True)
        with self.assertRaisesRegex(release.ReleaseError, "Symbolic links"):
            self.validated()

    def test_mobile_provisioning_is_rejected(self):
        self.add_member("tvOS", "Payload/iPlex.app/embedded.mobileprovision")
        with self.assertRaisesRegex(release.ReleaseError, "must be unsigned"):
            self.validated()

    def test_dry_run_makes_no_github_calls_and_emits_six_deterministic_uploads(self):
        args = ["--tag", TAG, "--source-commit", SHA, "--assets-dir", str(self.root), "--dry-run"]
        with mock.patch.object(release.subprocess, "run") as gh, contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(release.main(args), 0)
        gh.assert_not_called()
        uploads = self.validated()
        before = {name: path.read_bytes() for name, path in uploads.items()}
        self.assertEqual(len(uploads), 6)
        self.assertNotIn("build-provenance.json", uploads)
        provenance = json.loads((self.root / "release-provenance.json").read_text())
        self.assertEqual(set(provenance["manifests"]), set(release.PACKAGES))
        self.validated()
        self.assertEqual(before, {name: path.read_bytes() for name, path in uploads.items()})

    def test_publish_creates_draft_uploads_verifies_then_publishes_latest(self):
        fake = FakeGh(tagged=False)
        uploads = self.validated()
        result = release.publish(TAG, SHA, uploads, fake.github())
        self.assertFalse(result["draft"])
        kinds = [event[0] for event in fake.events]
        self.assertEqual(kinds.count("POST"), 1)
        self.assertEqual(kinds.count("upload"), 6)
        self.assertEqual(kinds[-1], "PATCH")
        publish_index = kinds.index("PATCH")
        self.assertTrue(all(index < publish_index for index, kind in enumerate(kinds) if kind == "upload"))
        self.assertEqual(fake.events[publish_index - 1][1], "git/ref/tags/" + TAG)
        self.assertIsNone(fake.tag_sha)

    def test_new_tag_conflict_appearing_during_upload_keeps_draft(self):
        fake = FakeGh(tagged=False)
        fake.change_tag_before_publish = True
        with self.assertRaisesRegex(release.ReleaseError, "tag changed during upload"):
            release.publish(TAG, SHA, self.validated(), fake.github())
        self.assertTrue(fake.release["draft"])
        self.assertFalse(any(event[0] == "PATCH" for event in fake.events))

    def test_existing_tag_changed_during_upload_keeps_draft(self):
        fake = FakeGh()
        fake.change_tag_before_publish = True
        with self.assertRaisesRegex(release.ReleaseError, "tag changed during upload"):
            release.publish(TAG, SHA, self.validated(), fake.github())
        self.assertFalse(any(event[0] == "PATCH" for event in fake.events))

    def test_bad_github_digest_keeps_draft_unpublished(self):
        fake = FakeGh()
        fake.corrupt_upload = True
        with self.assertRaisesRegex(release.ReleaseError, "GitHub digest/size mismatch"):
            release.publish(TAG, SHA, self.validated(), fake.github())
        self.assertTrue(fake.release["draft"])
        self.assertFalse(any(event[0] == "PATCH" for event in fake.events))

    def test_existing_partial_draft_only_uploads_missing_assets(self):
        fake = FakeGh({"id": 7, "tag_name": TAG, "target_commitish": SHA, "draft": True, "prerelease": False})
        uploads = self.validated()
        first_name, first_path = next(iter(uploads.items()))
        fake.remote[first_name] = {"name": first_name, "size": first_path.stat().st_size,
                                   "digest": "sha256:" + release.sha256(first_path), "state": "uploaded"}
        release.publish(TAG, SHA, uploads, fake.github())
        self.assertEqual(sum(event[0] == "upload" for event in fake.events), 5)
        self.assertFalse(any(event[0] == "POST" for event in fake.events))

    def test_matching_published_retry_is_read_only(self):
        fake = FakeGh({"id": 7, "tag_name": TAG, "target_commitish": SHA, "draft": False, "prerelease": False})
        uploads = self.validated()
        fake.remote = {name: {"name": name, "size": path.stat().st_size, "digest": "sha256:" + release.sha256(path), "state": "uploaded"}
                       for name, path in uploads.items()}
        release.publish(TAG, SHA, uploads, fake.github())
        self.assertTrue(all(event[0] == "GET" for event in fake.events))

    def test_incomplete_published_release_fails_without_mutation(self):
        fake = FakeGh({"id": 7, "tag_name": TAG, "target_commitish": SHA, "draft": False, "prerelease": False})
        with self.assertRaisesRegex(release.ReleaseError, "already published and incomplete"):
            release.publish(TAG, SHA, self.validated(), fake.github())
        self.assertTrue(all(event[0] == "GET" for event in fake.events))

    def test_existing_tag_source_mismatch_fails_without_mutation(self):
        fake = FakeGh()
        fake.tag_sha = "b" * 40
        with self.assertRaisesRegex(release.ReleaseError, "tag resolves to a different"):
            release.publish(TAG, SHA, self.validated(), fake.github())
        self.assertTrue(all(event[0] == "GET" for event in fake.events))

    def test_older_version_fails_before_any_github_mutation(self):
        fake = FakeGh(tagged=False)
        fake.latest = {"id": 99, "tag_name": "v0.2.0", "draft": False, "prerelease": False}
        with self.assertRaisesRegex(release.ReleaseError, "must be newer than"):
            release.publish(TAG, SHA, self.validated(), fake.github())
        self.assertIsNone(fake.release)
        self.assertTrue(all(event[0] == "GET" for event in fake.events))

    def test_annotated_tag_is_peeled_to_source_commit(self):
        fake = FakeGh()
        fake.tag_kind = "tag"
        self.assertEqual(release.resolve_tag(TAG, fake.github()), {"sha": SHA})
        self.assertEqual([event[1] for event in fake.events], ["git/ref/tags/" + TAG, "commits/tags/" + TAG])

    def test_http_422_is_not_treated_as_an_absent_tag(self):
        def rejected(command, **kwargs):
            return subprocess.CompletedProcess(command, 1, "", "gh: No commit found for SHA (HTTP 422)")
        github = release.GitHub("Bentley734/iPlex", rejected)
        with self.assertRaisesRegex(release.ReleaseError, "HTTP 422"):
            github.api("commits/tags/absent", missing_ok=True)


if __name__ == "__main__":
    unittest.main()
