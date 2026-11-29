#!/usr/bin/env python3
"""Resolve immutable release source and derive build metadata from a version tag."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import plistlib
import re
import subprocess


def release_version(tag):
    match = re.fullmatch(r"v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)", tag)
    if not match or any(int(part) > 65534 for part in match.groups()):
        raise ValueError("Use a stable version tag such as v0.1.59 (components 0–65534).")
    return tag[1:]


def build_value(value):
    if not re.fullmatch(r"[1-9][0-9]*", str(value)) or int(value) > 2147483647:
        raise ValueError("Build number must be a positive integer below 2147483648.")
    return str(value)


def git_commit(root, ref, required=True):
    result = subprocess.run(
        ["git", "-C", str(root), "rev-parse", "--verify", "--end-of-options", ref + "^{commit}"],
        capture_output=True, text=True,
    )
    if result.returncode:
        if required:
            raise ValueError("The requested source reference does not resolve to a commit.")
        return None
    commit = result.stdout.strip()
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        raise ValueError("Expected a full immutable Git commit SHA.")
    return commit


def resolve(root, tag, source_ref, build_number, require_tag=False):
    version = release_version(tag)
    build_number = build_value(build_number)
    tagged = git_commit(root, "refs/tags/" + tag, required=require_tag)
    commit = tagged or git_commit(root, source_ref, required=False)
    if not commit:
        commit = git_commit(root, "refs/remotes/origin/" + source_ref)
    return {"tag": tag, "version": version, "commit": commit, "build_number": build_number}


def replaced(text, pattern, value, label, minimum=1):
    updated, count = re.subn(pattern, lambda match: match[1] + value + match[2], text, flags=re.MULTILINE)
    if count < minimum:
        raise ValueError("Missing release metadata: " + label)
    return updated


def prepare(root, tag, build_number, manifest=None):
    root = Path(root).resolve()
    version = release_version(tag)
    build_number = build_value(build_number)
    commit = git_commit(root, "HEAD")
    planned = {}
    info_path = root / "Info.plist"
    info = plistlib.loads(info_path.read_bytes())
    info["CFBundleShortVersionString"] = version
    info["CFBundleVersion"] = build_number
    planned[info_path] = plistlib.dumps(info, sort_keys=False)

    bootstrap = root / "Windows/Bootstrap.cs"
    text = bootstrap.read_text(encoding="utf-8")
    text = replaced(text, r'(\[assembly: AssemblyVersion\(")[^"]+("\)\])', version + ".0", "AssemblyVersion")
    text = replaced(text, r'(\[assembly: AssemblyFileVersion\(")[^"]+("\)\])', version + ".0", "AssemblyFileVersion")
    planned[bootstrap] = text.encode()

    project_yaml = root / "project.yml"
    text = project_yaml.read_text(encoding="utf-8")
    text = replaced(text, r"(\s*MARKETING_VERSION:\s*)[^\r\n]+(\r?$)", version, "project marketing version")
    text = replaced(text, r"(\s*CURRENT_PROJECT_VERSION:\s*)[^\r\n]+(\r?$)", build_number, "project build number")
    planned[project_yaml] = text.encode()

    xcode_project = root / "MusicRoom.xcodeproj/project.pbxproj"
    text = xcode_project.read_text(encoding="utf-8")
    updated_blocks = 0

    def update_settings(match):
        nonlocal updated_blocks
        block = match[0]
        if "MARKETING_VERSION =" not in block:
            return block
        updated_blocks += 1
        block = replaced(block, r"(MARKETING_VERSION = )[^;]+(;)", version, "Xcode marketing version")
        return replaced(block, r"(CURRENT_PROJECT_VERSION = )[^;]+(;)", build_number, "Xcode build number")

    text = re.sub(r"buildSettings = \{.*?\n\s*\};", update_settings, text, flags=re.DOTALL)
    if not updated_blocks:
        raise ValueError("Missing Xcode release version settings.")
    planned[xcode_project] = text.encode()

    for platform in ("iOS", "tvOS"):
        path = root / "Mobile" / (platform + "-Info.plist")
        info = plistlib.loads(path.read_bytes())
        info["CFBundleShortVersionString"] = "$(MARKETING_VERSION)"
        info["CFBundleVersion"] = "$(CURRENT_PROJECT_VERSION)"
        planned[path] = plistlib.dumps(info, sort_keys=False)

    # Validate every input before changing any files in the disposable build checkout.
    for path, data in planned.items():
        path.write_bytes(data)
    result = {
        "release_tag": tag, "version": version, "build": build_number,
        "source_commit": commit, "metadata_derived_from_tag": True,
        "prepared_files_sha256": {
            str(path.relative_to(root)).replace("\\", "/"): hashlib.sha256(data).hexdigest()
            for path, data in planned.items()
        },
    }
    if manifest:
        path = Path(manifest)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)
    for name in ("resolve", "prepare"):
        command = subparsers.add_parser(name)
        command.add_argument("--root", type=Path, required=True)
        command.add_argument("--tag", required=True)
        command.add_argument("--build-number", required=True)
    resolver = subparsers.choices["resolve"]
    resolver.add_argument("--source-ref", default="HEAD")
    resolver.add_argument("--require-tag", action="store_true")
    resolver.add_argument("--github-output", action="store_true")
    subparsers.choices["prepare"].add_argument("--manifest", type=Path)
    args = parser.parse_args()
    if args.command == "resolve":
        result = resolve(args.root, args.tag, args.source_ref, args.build_number, args.require_tag)
        if args.github_output:
            with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
                stream.write("".join(key + "=" + value + "\n" for key, value in result.items()))
    else:
        result = prepare(args.root, args.tag, args.build_number, args.manifest)
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, plistlib.InvalidFileException) as error:
        raise SystemExit(str(error))
