#!/bin/bash
# Prepare the exact iOS runtime and pure-Python packages used by the app.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
deps="$root/artifacts/ios-deps"
mkdir -p "$deps"
cd "$deps"

fetch() {
    local name="$1" digest="$2" url="$3"
    if ! echo "$digest  $name" | shasum -a 256 --status -c 2>/dev/null; then
        curl --fail --location --silent --show-error --retry 3 "$url" -o "$name.tmp"
        echo "$digest  $name.tmp" | shasum -a 256 -c -
        mv "$name.tmp" "$name"
    fi
}

fetch python.tgz 543c275cf92687e6a89d11e30ffe864ce2cddfd66329103d692dc7aec2fb1a47 \
    https://github.com/beeware/Python-Apple-support/releases/download/3.14-b15/Python-3.14-iOS-support.b15.tar.gz
fetch yt-dlp.whl 76b13e5485f34841bf10807be1103bb9d8e0551c0aef9aedbfd0e8eb69d9d974 \
    https://files.pythonhosted.org/packages/c8/b0/648ddb4e9c0a03af66f85e363f8034def1ca281c48e73118238e00676299/yt_dlp-2026.12.12-py3-none-any.whl
fetch certifi.whl 7422df25243767b9877031a2248cb14d09ddac9beee846f4cef3d5c9191d488f \
    https://files.pythonhosted.org/packages/6d/39/5eec3296860b94ac20bb8ed807725b88f6adfab3f343df592afd975f5f86/certifi-2026.11.20-py3-none-any.whl
fetch ejs.whl 26645e3c6ef8cf9fe1ecd99fbbc56c4e2571ee00d0e405bf042b8ceeed55659b \
    https://files.pythonhosted.org/packages/96/5b/283da7401a1450e3da44781dc95c6877ffb66769094e4cccf2a3f5443a66/yt_dlp_ejs-0.9.0-py3-none-any.whl
fetch ffmpeg.tar.xz 8155bdaf6640bfcec206d543a152832d1737a225eb64edf7d9e4f912f0f04bac \
    https://ffmpeg.org/releases/ffmpeg-8.1.4.tar.xz

rm -rf Python.xcframework packages
tar -xzf python.tgz Python.xcframework VERSIONS
mkdir packages
for wheel in yt-dlp.whl certifi.whl ejs.whl; do unzip -q "$wheel" -d packages; done

tar -xf ffmpeg.tar.xz
for sdk in iphoneos iphonesimulator; do
    framework="$deps/$sdk/ClipDockRemux.framework"
    mkdir -p "$framework"
    slices=()
    archs=(arm64)
    platform=iPhoneOS
    if [[ "$sdk" == iphonesimulator ]]; then archs+=(x86_64); platform=iPhoneSimulator; fi
    for arch in "${archs[@]}"; do
        slice="$deps/$sdk/$arch/ClipDockRemux"
        bash "$root/scripts/ios/build-remux.sh" "$deps/ffmpeg-8.1.4" "$sdk" "$arch" "$slice"
        slices+=("$slice")
    done
    lipo -create "${slices[@]}" -output "$framework/ClipDockRemux"
    cat > "$framework/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>app.clipdock.remux</string>
<key>CFBundleName</key><string>ClipDockRemux</string>
<key>CFBundleExecutable</key><string>ClipDockRemux</string>
<key>CFBundlePackageType</key><string>FMWK</string>
<key>CFBundleVersion</key><string>1</string>
<key>CFBundleShortVersionString</key><string>1.0</string>
<key>CFBundleSupportedPlatforms</key><array><string>$platform</string></array>
<key>MinimumOSVersion</key><string>26.0</string>
</dict></plist>
PLIST
done
rm -rf "$deps/ClipDockRemux.xcframework"
xcodebuild -create-xcframework -framework "$deps/iphoneos/ClipDockRemux.framework" \
    -framework "$deps/iphonesimulator/ClipDockRemux.framework" -output "$deps/ClipDockRemux.xcframework"

# Use the same artwork as the desktop app.
icons="$deps/Assets.xcassets/AppIcon.appiconset"
mkdir -p "$icons"
cp "$root/src/ClipDock.Mac/icon.png" "$icons/ClipDock.png"
sips -s format png "$root/src/ClipDock.iOS/Artwork/ClipDockDark.svg" --out "$icons/ClipDockDark.png" >/dev/null
cat > "$icons/Contents.json" <<'JSON'
{
  "images": [
    {"filename":"ClipDock.png","idiom":"universal","platform":"ios","size":"1024x1024"},
    {"appearances":[{"appearance":"luminosity","value":"dark"}],"filename":"ClipDockDark.png","idiom":"universal","platform":"ios","size":"1024x1024"}
  ],
  "info":{"author":"xcode","version":1}
}
JSON
echo '{"info":{"author":"xcode","version":1}}' > "$deps/Assets.xcassets/Contents.json"
