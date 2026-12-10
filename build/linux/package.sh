#!/usr/bin/env bash
# Builds the Linux packages of RemoteMan (the Avalonia app, src/RemoteMan.Desktop):
#   remoteman-<version>-linux-x64.tar.gz   self-contained app folder, runs on any x86-64 distribution
#   remoteman_<debver>_amd64.deb           Debian, Ubuntu, Mint, Pop!_OS…   (sudo apt install ./remoteman_….deb)
#   PKGBUILD                               Arch, Manjaro, EndeavourOS…      (makepkg -si next to the .tar.gz)
#   remoteman-<pkgver>-1-x86_64.pkg.tar.zst  when makepkg is available        (sudo pacman -U …)
#
# Usage: build/linux/package.sh <version> [output folder]     e.g. build/linux/package.sh 0.2.3-ci.42 dist
set -euo pipefail
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

version="${1:?version, e.g. 0.2.3}"
out="$(realpath -m "${2:-dist}")"
root="$(cd "$(dirname "$0")/../.." && pwd)"
here="$root/build/linux"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$out"

# Package managers order versions their own way: a test build (0.2.3-ci.42) has to sort below the release (0.2.3).
debver="${version/-/\~}"          # 0.2.3~ci.42 < 0.2.3 for dpkg
pkgver="${version//-/_}"          # pacman allows no '-' in pkgver

echo "== publish $version"
app="$work/remoteman"
dotnet publish "$root/src/RemoteMan.Desktop" -c Release -r linux-x64 --self-contained true \
  -p:Version="$version" -p:DebugType=none -p:DebugSymbols=false -o "$app"
mkdir -p "$app/share/icons"
cp "$here/remoteman.desktop" "$app/share/"
cp "$root"/src/RemoteMan.Desktop/Assets/icons/remoteman-*.png "$app/share/icons/"
chmod 755 "$app/remoteman"

echo "== tar.gz"
tarball="remoteman-$version-linux-x64.tar.gz"
tar -C "$work" -czf "$out/$tarball" remoteman

echo "== deb"
deb="$work/deb"
mkdir -p "$deb/DEBIAN" "$deb/opt" "$deb/usr/bin" "$deb/usr/share/applications"
cp -a "$app" "$deb/opt/remoteman"
ln -s /opt/remoteman/remoteman "$deb/usr/bin/remoteman"
cp "$here/remoteman.desktop" "$deb/usr/share/applications/"
for s in 16 24 32 48 64 128 256; do
  install -Dm644 "$app/share/icons/remoteman-$s.png" "$deb/usr/share/icons/hicolor/${s}x${s}/apps/remoteman.png"
done
size=$(du -sk "$deb" | cut -f1)
cat > "$deb/DEBIAN/control" <<CONTROL
Package: remoteman
Version: $debver
Architecture: amd64
Maintainer: RemoteMan <https://github.com/Langeboi/RemoteMan>
Installed-Size: $size
Depends: freerdp3-x11, libsecret-tools, libwebkit2gtk-4.1-0, xdg-utils, libx11-6, libice6, libsm6, libfontconfig1, coreutils, libicu76 | libicu74 | libicu72 | libicu71 | libicu70
Recommends: filezilla, x-terminal-emulator
Suggests: remmina, powershell
Section: net
Priority: optional
Homepage: https://github.com/Langeboi/RemoteMan
Description: Remote desktop manager
 RDP, SSH, Telnet, serial, VNC and web sessions in one window, with a shared
 entry tree, saved logins in the system keyring, and live presence for teams.
 RDP tabs use FreeRDP; web and terminal tabs use WebKitGTK.
CONTROL
cat > "$deb/DEBIAN/postinst" <<'POST'
#!/bin/sh
set -e
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database -q /usr/share/applications || true
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -q -t /usr/share/icons/hicolor || true
POST
cp "$deb/DEBIAN/postinst" "$deb/DEBIAN/postrm"
chmod 755 "$deb/DEBIAN/postinst" "$deb/DEBIAN/postrm"
dpkg-deb --root-owner-group -Zxz --build "$deb" "$out/remoteman_${debver}_amd64.deb"

echo "== PKGBUILD"
sha=$(sha256sum "$out/$tarball" | cut -d' ' -f1)
tag="${3:-v$version}"
sed -e "s|@PKGVER@|$pkgver|" -e "s|@SHA256@|$sha|" \
    -e "s|@SOURCE@|$tarball::https://github.com/Langeboi/RemoteMan/releases/download/$tag/$tarball|" \
    "$here/PKGBUILD.in" > "$out/PKGBUILD"

if command -v makepkg >/dev/null 2>&1; then
  echo "== pacman package"
  arch="$work/arch"
  mkdir -p "$arch"
  cp "$out/PKGBUILD" "$out/$tarball" "$arch/"
  (cd "$arch" && makepkg -f --noconfirm --nodeps --skipinteg)
  cp "$arch"/remoteman-*.pkg.tar.zst "$out/"
fi
ls -la "$out"
