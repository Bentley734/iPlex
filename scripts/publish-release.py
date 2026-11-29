#!/usr/bin/env python3
"""Validate all four iPlex builds, then publish a complete GitHub release."""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import plistlib
import re
import stat
import subprocess
import sys
import zipfile


PACKAGES = {
    "Windows": "iPlex.Windows.zip",
    "macOS": "iPlex.macOS.zip",
    "iOS": "iPlex.iOS.Unsigned.ipa",
    "tvOS": "iPlex.tvOS.Unsigned.ipa",
}
MANIFESTS = {"Windows": "build-provenance.json", **{
    platform: f"iPlex.{platform}.validation.json" for platform in ("macOS", "iOS", "tvOS")
}}
NOTICES = {
    "HLS-js-LICENSE.txt", "VideoLAN-LICENSE.txt", "VideoLAN-SOURCE.txt",
    "WebView2-LICENSE.txt", "WebView2-NOTICE.txt", "COPYING.LGPLv2.1", "ThirdParty.txt",
}


class ReleaseError(Exception):
    """A validation or publication failure that must leave the release unpublished."""


def require(condition, message):
    if not condition:
        raise ReleaseError(message)


def sha256(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def json_file(path):
    try:
        value = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError) as error:
        raise ReleaseError(f"Invalid manifest {path.name}: {error}") from error
    require(isinstance(value, dict), f"Manifest {path.name} must be a JSON object.")
    return value


def validate_archive(path, platform, version, build):
    """Independently check archive paths, CRCs, app identity and mobile layout."""
    try:
        with zipfile.ZipFile(path) as archive:
            entries = archive.infolist()
            require(entries and len(entries) <= 100000, f"Invalid entry count in {path.name}.")
            names = [entry.filename for entry in entries]
            require(len(names) == len(set(names)), f"Duplicate ZIP members in {path.name}.")
            require(sum(entry.file_size for entry in entries) <= 2 * 1024**3,
                    f"Archive is unexpectedly large: {path.name}.")
            for entry in entries:
                name = entry.filename
                parts = PurePosixPath(name).parts
                require(name and not name.startswith("/") and "\\" not in name and ":" not in name
                        and ".." not in parts and "." not in parts,
                        f"Unsafe ZIP member in {path.name}: {name!r}.")
                require(not stat.S_ISLNK(entry.external_attr >> 16),
                        f"Symbolic links are not accepted in {path.name}: {name}.")
                require(not entry.flag_bits & 1, f"Encrypted ZIP member in {path.name}: {name}.")
                require(entry.compress_type in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED),
                        f"Unsupported ZIP compression in {path.name}: {name}.")
                require("__MACOSX" not in parts and not any(part.startswith("._") for part in parts),
                        f"Resource fork in {path.name}: {name}.")
            require(archive.testzip() is None, f"ZIP CRC verification failed: {path.name}.")
            if platform == "Windows":
                required = {"iPlex.exe", "Icons/Prismatic Note Dark.ico"}
                required.update("Notices/" + notice for notice in NOTICES)
                require(required <= set(names), f"Missing Windows executable, dark icon, or notices in {path.name}.")
                require(path.stat().st_size <= 128 * 1024**2 and archive.getinfo("iPlex.exe").file_size <= 128 * 1024**2,
                        "Windows package exceeds the existing app updater limits.")
                for name in names:
                    require(name == "iPlex.exe" or name in ("Icons/", "Notices/", "Icons/Prismatic Note Dark.ico")
                            or name.startswith("Notices/"), f"Unexpected Windows ZIP member: {name}.")
                with archive.open("iPlex.exe") as executable:
                    require(executable.read(2) == b"MZ", "Windows package does not contain a Windows executable.")
                return

            prefix = "iPlex.app/" if platform == "macOS" else "Payload/iPlex.app/"
            for name in names:
                require(name.startswith(prefix) or (platform != "macOS" and name == "Payload/"),
                        f"Unexpected {platform} archive root: {name}.")
            info_name = prefix + ("Contents/Info.plist" if platform == "macOS" else "Info.plist")
            require(info_name in names, f"Missing app Info.plist in {path.name}.")
            require(archive.getinfo(info_name).file_size <= 1024 * 1024, "App Info.plist is unexpectedly large.")
            try:
                info = plistlib.loads(archive.read(info_name))
            except (ValueError, plistlib.InvalidFileException) as error:
                raise ReleaseError(f"Invalid app Info.plist in {path.name}.") from error
            expected_id = "net.bentley734.musicroom" + ("" if platform == "macOS" else "." + platform.lower())
            require(info.get("CFBundleIdentifier") == expected_id, f"Wrong bundle ID in {path.name}.")
            require(info.get("CFBundleShortVersionString") == version, f"Wrong packaged version in {path.name}.")
            require(str(info.get("CFBundleVersion")) == build, f"Wrong packaged build in {path.name}.")
            require(info.get("CFBundleExecutable") == "iPlex", f"Wrong executable identity in {path.name}.")
            if platform == "macOS":
                require(prefix + "Contents/MacOS/iPlex" in names, "Missing macOS app executable.")
                require((archive.getinfo(prefix + "Contents/MacOS/iPlex").external_attr >> 16) & 0o111,
                        "macOS app executable has lost its executable permissions.")
                require(prefix + "Contents/Frameworks/libVLCKit.dylib" in names, "Missing macOS VLC runtime.")
                require(path.stat().st_size <= 128 * 1024**2 and sum(e.file_size for e in entries) <= 512 * 1024**2,
                        "macOS package exceeds the existing app updater limits.")
            else:
                require(prefix + "iPlex" in names, f"Missing {platform} app executable.")
                sdk = "iphoneos" if platform == "iOS" else "appletvos"
                require(info.get("DTPlatformName") == sdk, f"{platform} package must be a device build.")
                vlc = "MobileVLCKit" if platform == "iOS" else "TVVLCKit"
                for framework in ("ToolDriveMobile", vlc):
                    base = prefix + f"Frameworks/{framework}.framework/"
                    require(base + framework in names and base + "Info.plist" in names,
                            f"Missing {framework} framework in {path.name}.")
                require(not any("_CodeSignature" in PurePosixPath(name).parts or name.endswith("embedded.mobileprovision")
                                for name in names), f"{platform} IPA must be unsigned and have no provisioning profile.")
    except (OSError, zipfile.BadZipFile, RuntimeError) as error:
        raise ReleaseError(f"Invalid archive {path.name}: {error}") from error


def validate_inputs(tag, source_commit, assets_dir):
    """Return the exact upload set, writing deterministic metadata after validation."""
    require(re.fullmatch(r"v(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)", tag),
            "--tag must be a stable version such as v0.1.59.")
    require(re.fullmatch(r"[0-9a-f]{40}", source_commit), "--source-commit must be a full lowercase Git commit SHA.")
    root = Path(assets_dir)
    required_names = sorted(set(PACKAGES.values()) | set(MANIFESTS.values()))
    missing = [name for name in required_names if not (root / name).is_file() or (root / name).is_symlink()]
    require(not missing, "Release remains unpublished; missing required build files: " + ", ".join(missing))
    version = tag[1:]
    manifests, files, apple_builds = {}, {}, set()
    for platform, package_name in PACKAGES.items():
        package, manifest_path = root / package_name, root / MANIFESTS[platform]
        manifest = json_file(manifest_path)
        manifests[platform] = manifest
        require(manifest.get("source_commit") == source_commit, f"Source commit mismatch in {manifest_path.name}.")
        actual_hash = sha256(package)
        if platform == "Windows":
            require(manifest.get("application_version") == version + ".0", "Windows application version does not match the release tag.")
            require(manifest.get("built_zip_sha256") == actual_hash, "Checksum mismatch for iPlex.Windows.zip.")
        else:
            require(manifest.get("platform") == platform, f"Platform mismatch in {manifest_path.name}.")
            require(manifest.get("version") == version, f"Version mismatch in {manifest_path.name}.")
            build = str(manifest.get("build", ""))
            require(re.fullmatch(r"[1-9]\d*", build), f"Invalid build number in {manifest_path.name}.")
            apple_builds.add(build)
            require(manifest.get("artifact") == package_name, f"Artifact name mismatch in {manifest_path.name}.")
            require(manifest.get("artifact_sha256") == actual_hash, f"Checksum mismatch for {package_name}.")
            require(type(manifest.get("artifact_bytes")) is int and manifest["artifact_bytes"] == package.stat().st_size,
                    f"Artifact size mismatch in {manifest_path.name}.")
        files[package_name] = {"sha256": actual_hash, "bytes": package.stat().st_size, "platform": platform}
        files[manifest_path.name] = {"sha256": sha256(manifest_path), "bytes": manifest_path.stat().st_size, "platform": platform}
    require(len(apple_builds) == 1, "Apple platform build numbers do not match.")
    build = next(iter(apple_builds))
    for platform, package_name in PACKAGES.items():
        validate_archive(root / package_name, platform, version, build)
    windows_validation = root / "iPlex.Windows.validation.json"
    if windows_validation.is_file():
        validation = json_file(windows_validation)
        expected = {"platform": "Windows", "version": version, "build": build, "source_commit": source_commit,
                    "application_version": version + ".0", "artifact": PACKAGES["Windows"],
                    "artifact_sha256": files[PACKAGES["Windows"]]["sha256"],
                    "artifact_bytes": files[PACKAGES["Windows"]]["bytes"]}
        for key, value in expected.items():
            require(validation.get(key) == value, f"Windows validation mismatch for {key}.")
        manifests["WindowsValidation"] = validation
    preparations = {}
    for platform in PACKAGES:
        path = root / f"iPlex.{platform}.preparation.json"
        if path.is_file():
            preparation = json_file(path)
            for key, value in {"platform": platform, "version": version, "build": build,
                               "source_commit": source_commit, "tag": tag, "release_tag": tag}.items():
                if key in preparation:
                    require(preparation[key] == value, f"Preparation metadata mismatch for {key} in {path.name}.")
            preparations[platform] = preparation
    provenance = {
        "schema_version": 1, "tag": tag, "version": version, "apple_build": build,
        "source_commit": source_commit, "platforms": list(PACKAGES), "files": files,
        "manifests": manifests, "preparations": preparations,
    }
    provenance_path = root / "release-provenance.json"
    provenance_path.write_text(json.dumps(provenance, sort_keys=True, indent=2) + "\n", encoding="utf-8")
    uploads = {name: root / name for name in PACKAGES.values()}
    uploads[provenance_path.name] = provenance_path
    checksum_path = root / "SHA256SUMS"
    checksum_path.write_text("".join(f"{sha256(path)}  {name}\n" for name, path in sorted(uploads.items())), encoding="utf-8")
    uploads[checksum_path.name] = checksum_path
    return uploads


class GitHub:
    def __init__(self, repo, runner=None):
        require(repo and re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repo),
                "Set GITHUB_REPOSITORY or pass --repo OWNER/REPO.")
        self.repo, self.runner = repo, runner or subprocess.run

    def run(self, args, payload=None, missing_ok=False, expect_json=True):
        result = self.runner(["gh", *args], input=None if payload is None else json.dumps(payload),
                             text=True, capture_output=True, check=False)
        if result.returncode:
            if missing_ok and "HTTP 404" in result.stderr:
                return None
            raise ReleaseError("GitHub command failed: " + (result.stderr.strip() or f"exit {result.returncode}")[:1000])
        if not expect_json or not result.stdout.strip():
            return None
        try:
            return json.loads(result.stdout)
        except ValueError as error:
            raise ReleaseError("GitHub returned an invalid JSON response.") from error

    def api(self, endpoint, method="GET", payload=None, missing_ok=False):
        args = ["api", f"repos/{self.repo}/{endpoint}", "--method", method,
                "--header", "Accept: application/vnd.github+json", "--header", "X-GitHub-Api-Version: 2022-11-28"]
        if payload is not None:
            args += ["--input", "-"]
        return self.run(args, payload, missing_ok)

    def assets(self, release_id):
        values, page = [], 1
        while True:
            batch = self.api(f"releases/{release_id}/assets?per_page=100&page={page}")
            require(isinstance(batch, list), "GitHub returned an invalid release asset list.")
            values.extend(batch)
            if len(batch) < 100:
                return values
            page += 1

    def upload(self, tag, path):
        # Never use --clobber: neither drafts nor published assets are replaced.
        self.run(["release", "upload", tag, str(path.resolve()), "--repo", self.repo], expect_json=False)


def remote_assets(assets):
    result = {}
    for asset in assets:
        name = asset.get("name")
        require(name not in result, f"GitHub release contains duplicate assets named {name}.")
        result[name] = asset
    return result


def verify_remote(asset, path):
    require(asset.get("state") == "uploaded", f"GitHub asset is not fully uploaded: {path.name}. Retry after inspecting the draft.")
    require(asset.get("size") == path.stat().st_size and asset.get("digest") == "sha256:" + sha256(path),
            f"GitHub digest/size mismatch for {path.name}. No overwrite was attempted; inspect the existing release or use a new tag.")


def require_newer_than_latest(tag, github):
    latest = github.api("releases/latest", missing_ok=True)
    if latest is None:
        return
    latest_tag = latest.get("tag_name", "")
    require(re.fullmatch(r"v?\d+\.\d+\.\d+", latest_tag),
            f"Cannot compare current latest release {latest_tag!r}; inspect its version before publishing.")
    proposed = tuple(int(part) for part in tag.removeprefix("v").split("."))
    existing = tuple(int(part) for part in latest_tag.removeprefix("v").split("."))
    require(proposed > existing,
            f"Refusing to move Latest backward or republish its version: {tag} must be newer than {latest_tag}.")


def resolve_tag(tag, github):
    # The ref endpoint returns 404 for an absent tag. The commits endpoint can
    # return 422 for that case, which must not be mistaken for a generic absence.
    ref = github.api(f"git/ref/tags/{tag}", missing_ok=True)
    if ref is None:
        return None
    target = ref.get("object", {})
    require(ref.get("ref") == f"refs/tags/{tag}" and target.get("type") in ("commit", "tag"),
            "GitHub returned an invalid tag reference.")
    # GitHub peels annotated tags, including chains of tag objects, to a commit.
    commit = github.api(f"commits/tags/{tag}")
    require(commit and re.fullmatch(r"[0-9a-f]{40}", commit.get("sha", "")),
            "GitHub could not resolve the tag to a commit.")
    require(target["type"] != "commit" or target.get("sha") == commit["sha"],
            "Tag reference changed while its source commit was being resolved.")
    return commit


def publish(tag, source_commit, uploads, github):
    commit = github.api(f"commits/{source_commit}")
    require(commit and commit.get("sha") == source_commit, "GitHub could not verify the supplied source commit.")
    tagged = resolve_tag(tag, github)
    require(tagged is None or tagged.get("sha") == source_commit, "Existing GitHub tag resolves to a different source commit.")
    release = github.api(f"releases/tags/{tag}", missing_ok=True)
    if release is None or release.get("draft"):
        require_newer_than_latest(tag, github)
    if release is None:
        release = github.api("releases", "POST", {
            "tag_name": tag, "target_commitish": source_commit, "name": "iPlex " + tag[1:],
            "draft": True, "prerelease": False, "generate_release_notes": True,
        })
    require(isinstance(release, dict) and release.get("id"), "GitHub did not return a valid release.")
    require(release.get("tag_name") == tag and not release.get("prerelease"), "Existing release has a different tag or is a prerelease.")
    require(release.get("target_commitish") == source_commit or (not release.get("draft") and tagged is not None),
            "Existing draft does not target the exact source commit. Inspect its target before retrying.")
    current = remote_assets(github.assets(release["id"]))
    missing = [name for name in uploads if name not in current]
    for name, path in uploads.items():
        if name in current:
            verify_remote(current[name], path)
    if not release.get("draft"):
        require(not missing, "Release is already published and incomplete: " + ", ".join(missing)
                + ". No assets were changed. Publish a new version or resolve this release manually.")
        return release
    for name in missing:
        github.upload(tag, uploads[name])
    current = remote_assets(github.assets(release["id"]))
    for name, path in uploads.items():
        require(name in current, f"Draft is still missing {name}; it was not published. Retry the workflow.")
        verify_remote(current[name], path)
    # GitHub may defer creating a new tag until its draft is published. An
    # existing tag must remain unchanged; a still-absent new tag is allowed only
    # while the draft still targets the exact verified source commit.
    fresh_release = github.api(f"releases/{release['id']}")
    require(fresh_release and fresh_release.get("tag_name") == tag and not fresh_release.get("prerelease"),
            "Release identity changed during upload; publication stopped.")
    if tagged is None:
        source = github.api(f"commits/{source_commit}")
        require(source and source.get("sha") == source_commit, "Source commit could not be reverified before publication.")
    if fresh_release.get("draft"):
        require_newer_than_latest(tag, github)
    fresh_tag = resolve_tag(tag, github)
    require((fresh_tag is not None and fresh_tag.get("sha") == source_commit)
            or (tagged is None and fresh_tag is None and fresh_release.get("draft") is True
                and fresh_release.get("target_commitish") == source_commit),
            "Release tag changed during upload; the draft was not published.")
    if fresh_release.get("draft") is False:
        return fresh_release
    published = github.api(f"releases/{release['id']}", "PATCH", {
        "draft": False, "prerelease": False, "make_latest": "true",
    })
    require(published and published.get("draft") is False and published.get("prerelease") is False,
            "GitHub did not confirm stable publication. Inspect the release before retrying.")
    return published


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tag", required=True)
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--assets-dir", type=Path, required=True)
    parser.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY"))
    parser.add_argument("--dry-run", action="store_true", help="Validate locally and write checksums/provenance; make no GitHub calls.")
    args = parser.parse_args(argv)
    try:
        uploads = validate_inputs(args.tag, args.source_commit, args.assets_dir)
        if args.dry_run:
            print(f"Validated all four platform builds and {len(uploads)} release files. No GitHub changes made.")
        else:
            release = publish(args.tag, args.source_commit, uploads, GitHub(args.repo))
            print("Verified complete stable release: " + release.get("html_url", args.tag))
        return 0
    except (ReleaseError, OSError) as error:
        print(f"Release publication stopped: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
