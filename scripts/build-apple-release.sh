#!/bin/bash
# Usage: bash scripts/build-apple-release.sh macOS|iOS|tvOS [application-source-root]
# The optional source root lets CI keep release tooling separate from a pinned tag.
set -euo pipefail

platform="${1:-}"
case "$platform" in macOS|iOS|tvOS) ;; *) echo "Usage: $0 macOS|iOS|tvOS [application-source-root]" >&2; exit 2 ;; esac
tooling="$(cd "$(dirname "$0")" && pwd)/$(basename "$0")"
project="$(cd "${2:-$(dirname "$tooling")/..}" && pwd -P)"
[[ "$(uname -s)" == Darwin ]] || { echo 'Apple release builds require macOS and Xcode.' >&2; exit 1; }
for command in xcodebuild xcrun lipo plutil codesign ditto python3 git file; do
    command -v "$command" >/dev/null || { echo "Missing build tool: $command" >&2; exit 1; }
done
export COPYFILE_DISABLE=1
export COPY_EXTENDED_ATTRIBUTES_DISABLE=1
version="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$project/Info.plist")"
build="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleVersion' "$project/Info.plist")"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ && "$build" =~ ^[0-9]+$ ]] || { echo 'Invalid source release version/build.' >&2; exit 1; }
source_commit="$(git -C "$project" rev-parse HEAD)"
mkdir -p "$project/dist" "$project/build"
work="$(mktemp -d "$project/build/apple-${platform}.XXXXXX")"
echo "Building $platform $version ($build) from $source_commit"
xcodebuild -version

if [[ "$platform" == macOS ]]; then
    # build.sh downloads the pinned VLCKit, compiles ToolDrive into each slice,
    # combines arm64/x86_64, and ad hoc signs the flat no-symlink app bundle.
    bash "$project/build.sh"
    app="$project/dist/iPlex.app"
    executable="$app/Contents/MacOS/iPlex"
    info="$app/Contents/Info.plist"
    bundle_id='net.bentley734.musicroom'
    artifact="$project/dist/iPlex.macOS.zip"
    /usr/bin/xattr -cr "$app"
    codesign --verify --deep --strict "$app"
    codesign -dv --verbose=4 "$app" 2>&1 | tee "$work/signature.txt"
    grep -q '^Signature=adhoc$' "$work/signature.txt"
    lipo "$executable" -verify_arch arm64 x86_64
    lipo "$app/Contents/Frameworks/libVLCKit.dylib" -verify_arch arm64 x86_64
    file "$executable" "$app/Contents/Frameworks/libVLCKit.dylib"
    # Existing iPlex updaters reject symlinks; no resource forks or AppleDouble.
    python3 - "$app" <<'PY'
import pathlib, sys
app = pathlib.Path(sys.argv[1])
links = [str(p) for p in app.rglob('*') if p.is_symlink()]
if links:
    raise SystemExit('macOS updater rejects symbolic links: ' + ', '.join(links))
PY
    rm -f "$artifact"
    ditto -c -k --norsrc --noextattr --noqtn --keepParent "$app" "$artifact"
    archive_prefix='iPlex.app/'
else
    bash "$project/fetch-video-dependencies.sh" apple
    if [[ "$platform" == iOS ]]; then
        scheme='MusicRoom-iOS'; sdk='iphoneos'
        bundle_id='net.bentley734.musicroom.ios'; vlc='MobileVLCKit'
    else
        scheme='MusicRoom-tvOS'; sdk='appletvos'
        bundle_id='net.bentley734.musicroom.tvos'; vlc='TVVLCKit'
    fi
    # Targets work even when a source tag has no shared Xcode schemes.
    xcodebuild -list -json -project "$project/MusicRoom.xcodeproj" > "$work/xcode-project.json"
    xcodebuild build -project "$project/MusicRoom.xcodeproj" -target "$scheme" \
        -configuration Release -sdk "$sdk" ARCHS=arm64 ONLY_ACTIVE_ARCH=NO \
        SYMROOT="$work/products" OBJROOT="$work/objects" \
        CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO CODE_SIGN_IDENTITY= \
        DEVELOPMENT_TEAM= MARKETING_VERSION="$version" CURRENT_PROJECT_VERSION="$build"
    built_app="$work/products/Release-$sdk/iPlex.app"
    [[ -d "$built_app" ]] || { echo "Missing built app: $built_app" >&2; exit 1; }
    mkdir -p "$work/package/Payload"
    app="$work/package/Payload/iPlex.app"
    ditto --norsrc --noextattr --noqtn "$built_app" "$app"
    info="$app/Info.plist"
    executable="$app/iPlex"
    # Older checked-in mobile plists hardcode 1.0/1. Normalize the generated
    # bundle only, preserving the exact tagged application source checkout.
    /usr/libexec/PlistBuddy -c "Set :CFBundleShortVersionString $version" "$info"
    /usr/libexec/PlistBuddy -c "Set :CFBundleVersion $build" "$info"
    [[ -d "$app/Frameworks/ToolDriveMobile.framework" && -d "$app/Frameworks/$vlc.framework" ]] || {
        echo 'Missing embedded ToolDrive or VLC framework.' >&2; exit 1;
    }
    # A downloaded vendor framework may carry a signature even with signing
    # disabled in Xcode. Remove signatures from these build output copies.
    python3 - "$app" <<'PY'
import pathlib, shutil, subprocess, sys
app = pathlib.Path(sys.argv[1])
for p in app.rglob('*'):
    if p.is_file() and not p.is_symlink():
        kind = subprocess.check_output(['file', '-b', str(p)], text=True)
        if 'Mach-O' in kind:
            signed = subprocess.run(['codesign', '-dv', str(p)], capture_output=True).returncode == 0
            if signed:
                subprocess.run(['codesign', '--remove-signature', str(p)], check=True)
for p in sorted(app.rglob('_CodeSignature'), key=lambda p: len(p.parts), reverse=True):
    if p.is_dir():
        shutil.rmtree(p)
for p in app.rglob('embedded.mobileprovision'):
    p.unlink()
PY
    /usr/bin/xattr -cr "$app"
    lipo "$executable" -verify_arch arm64
    file "$executable"
    artifact="$project/dist/iPlex.$platform.Unsigned.ipa"
    rm -f "$artifact"
    ditto -c -k --norsrc --noextattr --noqtn --keepParent "$work/package/Payload" "$artifact"
    archive_prefix='Payload/iPlex.app/'
fi

plutil -lint "$info"
[[ "$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$info")" == "$version" ]]
[[ "$(/usr/libexec/PlistBuddy -c 'Print :CFBundleVersion' "$info")" == "$build" ]]
[[ "$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$info")" == "$bundle_id" ]]

python3 - "$platform" "$project" "$tooling" "$source_commit" "$version" "$build" "$app" "$info" "$executable" "$artifact" "$bundle_id" "$archive_prefix" <<'PY'
import datetime, hashlib, json, os, pathlib, plistlib, stat, subprocess, sys, zipfile
platform, root, tooling, commit, version, build, app, info, executable, artifact, bundle_id, prefix = sys.argv[1:]
root, app, artifact = pathlib.Path(root), pathlib.Path(app), pathlib.Path(artifact)
def digest(path):
    sha = hashlib.sha256()
    with open(path, 'rb') as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            sha.update(chunk)
    return sha.hexdigest()
def run(*args):
    return subprocess.check_output(args, text=True, stderr=subprocess.STDOUT).strip()
def binary(path):
    return {'path': str(path.relative_to(app)), 'architectures': run('lipo', '-archs', str(path)).split(),
            'file': run('file', '-b', str(path)), 'sha256': digest(path)}
with open(info, 'rb') as stream:
    metadata = plistlib.load(stream)
assert metadata['CFBundleIdentifier'] == bundle_id
assert metadata['CFBundleShortVersionString'] == version
assert metadata['CFBundleVersion'] == build
assert metadata['CFBundleExecutable'] == 'iPlex'
binaries = [binary(pathlib.Path(executable))]
if platform == 'macOS':
    binaries.append(binary(app / 'Contents/Frameworks/libVLCKit.dylib'))
    assert all(set(b['architectures']) == {'arm64', 'x86_64'} for b in binaries)
    assert artifact.stat().st_size <= 128 * 1024 * 1024, 'macOS updater download size limit exceeded'
    signing = 'ad hoc'
else:
    expected_platform = 'iphoneos' if platform == 'iOS' else 'appletvos'
    assert metadata['DTPlatformName'] == expected_platform
    framework_names = ['ToolDriveMobile', 'MobileVLCKit' if platform == 'iOS' else 'TVVLCKit']
    for name in framework_names:
        framework = app / 'Frameworks' / (name + '.framework')
        with open(framework / 'Info.plist', 'rb') as stream:
            framework_info = plistlib.load(stream)
        binaries.append(binary(framework / framework_info['CFBundleExecutable']))
    assert all('arm64' in b['architectures'] for b in binaries)
    for p in app.rglob('*'):
        assert p.name not in ('embedded.mobileprovision', '_CodeSignature'), f'Unexpected signing artifact: {p}'
        if p.is_file() and not p.is_symlink() and 'Mach-O' in run('file', '-b', str(p)):
            assert subprocess.run(['codesign', '-dv', str(p)], capture_output=True).returncode != 0, f'Expected unsigned binary: {p}'
    signing = 'unsigned; device signing required before installation'
with zipfile.ZipFile(artifact) as archive:
    entries = archive.infolist()
    for entry in entries:
        path = pathlib.PurePosixPath(entry.filename)
        assert not path.is_absolute() and '..' not in path.parts, f'Unsafe archive path: {entry.filename}'
        assert entry.filename.startswith(prefix) or (platform != 'macOS' and entry.filename == 'Payload/'), f'Unexpected archive root: {entry.filename}'
        assert '__MACOSX' not in path.parts and not any(p.startswith('._') for p in path.parts), f'Resource fork: {entry.filename}'
        if platform == 'macOS':
            assert not stat.S_ISLNK(entry.external_attr >> 16), f'Archive symlink: {entry.filename}'
    if platform == 'macOS':
        assert sum(e.file_size for e in entries) <= 512 * 1024 * 1024, 'macOS updater uncompressed size limit exceeded'
    packaged_info = prefix + ('Contents/Info.plist' if platform == 'macOS' else 'Info.plist')
    packaged_metadata = plistlib.loads(archive.read(packaged_info))
    assert packaged_metadata == metadata, 'Packaged Info.plist differs from verified bundle'
    assert archive.testzip() is None, 'Archive CRC verification failed'
result = {
    'platform': platform, 'version': version, 'build': build, 'bundle_identifier': bundle_id,
    'source_commit': commit, 'release_tag': 'v' + version, 'tooling_script_sha256': digest(tooling),
    'dependency_fetch_script_sha256': digest(root / 'fetch-video-dependencies.sh'),
    'xcode': run('xcodebuild', '-version'), 'signing': signing, 'binaries': binaries,
    'artifact': artifact.name, 'artifact_sha256': digest(artifact), 'artifact_bytes': artifact.stat().st_size,
    'archive_entries': len(entries), 'archive_crc_verified': True, 'resource_forks': False,
    'validated_at_utc': datetime.datetime.now(datetime.timezone.utc).isoformat()
}
validation = root / 'dist' / ('iPlex.' + platform + '.validation.json')
validation.write_text(json.dumps(result, indent=2) + '\n')
(root / 'dist' / ('iPlex.' + platform + '.sha256')).write_text(result['artifact_sha256'] + '  ' + artifact.name + '\n')
print(json.dumps(result, indent=2))
PY

if [[ "$platform" == macOS ]]; then
    mkdir -p "$work/archive-check"
    ditto -x -k "$artifact" "$work/archive-check"
    codesign --verify --deep --strict "$work/archive-check/iPlex.app"
    lipo "$work/archive-check/iPlex.app/Contents/MacOS/iPlex" -verify_arch arm64 x86_64
fi
echo "Verified release artifact: $artifact"
