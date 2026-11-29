"""Exercise release metadata preparation and immutable source resolution."""
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import tempfile
import unittest


REPOSITORY = Path(__file__).resolve().parents[2]
MODULE_PATH = REPOSITORY / "scripts" / "prepare-release.py"
SPEC = importlib.util.spec_from_file_location("prepare_release", MODULE_PATH)
prepare_release = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(prepare_release)

METADATA = (
    "Info.plist",
    "Windows/Bootstrap.cs",
    "project.yml",
    "MusicRoom.xcodeproj/project.pbxproj",
    "Mobile/iOS-Info.plist",
    "Mobile/tvOS-Info.plist",
)


class ReleaseInputTests(unittest.TestCase):
    def test_accepts_canonical_versions_and_assembly_limit(self):
        for tag in ("v0.0.0", "v0.1.59", "v1.20.300", "v65534.65534.65534"):
            with self.subTest(tag=tag):
                self.assertEqual(prepare_release.release_version(tag), tag[1:])

    def test_rejects_noncanonical_or_unsafe_tags(self):
        for tag in (
            "", "0.1.59", "V0.1.59", "refs/tags/v0.1.59", "v01.1.59",
            "v0.01.59", "v0.1.059", "v0.1", "v0.1.59.0", "v0.1.59-beta",
            "v0.1.59+build", " v0.1.59", "v0.1.59\n", "v0.1.59;echo bad",
            "v0.1.$(command)", "v-1.0.0", "v65535.0.0", "v0.65535.0",
            "v0.0.65535", "v999999999999.1.0",
        ):
            with self.subTest(tag=tag):
                with self.assertRaises(ValueError):
                    prepare_release.release_version(tag)

    def test_build_number_must_be_canonical_positive_integer(self):
        for value in ("1", "60", "2147483647"):
            with self.subTest(value=value):
                self.assertEqual(prepare_release.build_value(value), value)
        for value in ("0", "-1", "060", "1.0", " 60", "60\n", "2147483648", True):
            with self.subTest(value=value):
                with self.assertRaises(ValueError):
                    prepare_release.build_value(value)


class ReleaseFixtureTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="iplex-release-test-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        for relative in METADATA:
            destination = self.root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(REPOSITORY / relative, destination)
        self.git_environment = dict(os.environ)
        self.git_environment.update({
            "GIT_AUTHOR_NAME": "iPlex Release Tests",
            "GIT_AUTHOR_EMAIL": "release-tests@example.invalid",
            "GIT_COMMITTER_NAME": "iPlex Release Tests",
            "GIT_COMMITTER_EMAIL": "release-tests@example.invalid",
        })
        self.git("init", "--initial-branch=main")
        self.git("add", ".")
        self.git("commit", "-m", "Release metadata fixture")
        self.initial_commit = self.git("rev-parse", "HEAD")

    def git(self, *arguments):
        return subprocess.check_output(
            ["git", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false",
             "-C", str(self.root), *arguments],
            env=self.git_environment, text=True, stderr=subprocess.STDOUT,
        ).strip()

    def snapshot(self):
        return {relative: (self.root / relative).read_bytes() for relative in METADATA}

    def advance_branch(self):
        (self.root / "branch-marker.txt").write_text("new branch state\n", encoding="utf-8")
        self.git("add", "branch-marker.txt")
        self.git("commit", "-m", "Advance source branch")
        return self.git("rev-parse", "HEAD")

    def test_normalizes_all_metadata_and_records_exact_prepared_hashes(self):
        xcode_before = (self.root / "MusicRoom.xcodeproj/project.pbxproj").read_text(encoding="utf-8")
        framework_builds = xcode_before.count("CURRENT_PROJECT_VERSION = 1;")
        self.assertGreater(framework_builds, 0, "Fixture must include ToolDrive build overrides")
        manifest = self.root / "dist/release-preparation.json"
        result = prepare_release.prepare(self.root, "v0.1.59", "60", manifest)

        self.assertEqual(result["release_tag"], "v0.1.59")
        self.assertEqual(result["version"], "0.1.59")
        self.assertEqual(result["build"], "60")
        self.assertEqual(result["source_commit"], self.initial_commit)
        self.assertTrue(result["metadata_derived_from_tag"])
        self.assertEqual(json.loads(manifest.read_text(encoding="utf-8")), result)
        self.assertEqual(set(result["prepared_files_sha256"]), set(METADATA))
        for relative, expected in result["prepared_files_sha256"].items():
            self.assertEqual(hashlib.sha256((self.root / relative).read_bytes()).hexdigest(), expected)

        info = plistlib.loads((self.root / "Info.plist").read_bytes())
        self.assertEqual(info["CFBundleShortVersionString"], "0.1.59")
        self.assertEqual(info["CFBundleVersion"], "60")
        bootstrap = (self.root / "Windows/Bootstrap.cs").read_text(encoding="utf-8")
        self.assertIn('[assembly: AssemblyVersion("0.1.59.0")]', bootstrap)
        self.assertIn('[assembly: AssemblyFileVersion("0.1.59.0")]', bootstrap)
        yaml = (self.root / "project.yml").read_text(encoding="utf-8")
        self.assertIn("  MARKETING_VERSION: 0.1.59\n", yaml)
        self.assertIn("  CURRENT_PROJECT_VERSION: 60\n", yaml)
        xcode = (self.root / "MusicRoom.xcodeproj/project.pbxproj").read_text(encoding="utf-8")
        self.assertEqual(xcode.count("CURRENT_PROJECT_VERSION = 1;"), framework_builds)
        self.assertEqual(xcode.count("MARKETING_VERSION = 0.1.59;"), xcode_before.count("MARKETING_VERSION ="))
        self.assertEqual(xcode.count("CURRENT_PROJECT_VERSION = 60;"), xcode_before.count("MARKETING_VERSION ="))
        for platform in ("iOS", "tvOS"):
            mobile = plistlib.loads((self.root / "Mobile" / (platform + "-Info.plist")).read_bytes())
            self.assertEqual(mobile["CFBundleShortVersionString"], "$(MARKETING_VERSION)")
            self.assertEqual(mobile["CFBundleVersion"], "$(CURRENT_PROJECT_VERSION)")

    def test_missing_late_expected_field_leaves_all_inputs_unchanged(self):
        project = self.root / "MusicRoom.xcodeproj/project.pbxproj"
        text = project.read_text(encoding="utf-8")
        text = text.replace("CURRENT_PROJECT_VERSION =", "MISSING_PROJECT_VERSION =")
        project.write_text(text, encoding="utf-8")
        before = self.snapshot()
        manifest = self.root / "dist/release-preparation.json"
        with self.assertRaisesRegex(ValueError, "Xcode build number"):
            prepare_release.prepare(self.root, "v0.1.59", "60", manifest)
        self.assertEqual(self.snapshot(), before)
        self.assertFalse(manifest.exists())

    def test_invalid_final_mobile_plist_leaves_prior_metadata_unchanged(self):
        mobile = self.root / "Mobile/tvOS-Info.plist"
        mobile.write_bytes(b"this is not a plist")
        before = self.snapshot()
        with self.assertRaises(plistlib.InvalidFileException):
            prepare_release.prepare(self.root, "v0.1.59", "60")
        self.assertEqual(self.snapshot(), before)

    def test_existing_lightweight_tag_wins_over_newer_source_branch(self):
        self.git("tag", "v0.1.59")
        branch_commit = self.advance_branch()
        self.assertNotEqual(branch_commit, self.initial_commit)
        result = prepare_release.resolve(self.root, "v0.1.59", "main", "60")
        self.assertEqual(result["commit"], self.initial_commit)

    def test_annotated_tag_is_peeled_to_application_commit(self):
        self.git("tag", "-a", "v0.1.59", "-m", "Annotated release fixture")
        tag_object = self.git("rev-parse", "refs/tags/v0.1.59")
        self.assertNotEqual(tag_object, self.initial_commit)
        self.advance_branch()
        result = prepare_release.resolve(self.root, "v0.1.59", "main", "60", require_tag=True)
        self.assertEqual(result["commit"], self.initial_commit)

    def test_manual_dry_run_can_resolve_source_without_creating_a_tag(self):
        result = prepare_release.resolve(self.root, "v0.1.59", "main", "60")
        self.assertEqual(result["commit"], self.initial_commit)
        self.assertEqual(self.git("tag", "--list"), "")

    def test_push_resolution_requires_existing_tag_even_with_valid_branch(self):
        with self.assertRaisesRegex(ValueError, "does not resolve"):
            prepare_release.resolve(self.root, "v0.1.59", "main", "60", require_tag=True)
        self.assertEqual(self.git("tag", "--list"), "")


if __name__ == "__main__":
    unittest.main()
