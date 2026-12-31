#!/usr/bin/env bash
# Usage: bash build/linux-packages/build.sh <version> <linux RID> <AOT binary> <output directory>
# Requires artifacts/package-assets/NestDeck.png and <output directory>/LICENSES.txt.
set -euo pipefail

if [[ $# -ne 4 ]]; then
  echo 'Expected version, linux RID, AOT binary and output directory.' >&2
  exit 2
fi
version=$1
rid=$2
version_pattern='^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
if [[ ! $version =~ $version_pattern ]]; then
  echo 'Version must be MAJOR.MINOR.PATCH with an optional prerelease suffix.' >&2
  exit 2
fi
case "$rid" in
  linux-x64)
    arch=x86_64
    deb_arch=amd64
    tool_hash=ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0
    runtime_hash=617aa77314d57c8b8e4fae9c3f0b35af7b30d5529cb69e98f64f92510ed98a46
    ;;
  linux-arm64)
    arch=aarch64
    deb_arch=arm64
    tool_hash=f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158
    runtime_hash=9a72a744d221576c9347ec074243acc5c3c7568896b12714e0e82e9f0bf47900
    ;;
  *) echo 'Only linux-x64 and linux-arm64 are supported.' >&2; exit 2 ;;
esac
if [[ $(uname -s) != Linux || $(uname -m) != "$arch" ]]; then
  echo "Packaging and smoke tests require a native Linux $arch runner." >&2
  exit 2
fi
for command in realpath curl sha256sum dpkg-deb rpmbuild rpm2cpio cpio desktop-file-validate file timeout tar; do
  command -v "$command" >/dev/null || { echo "Required command is missing: $command" >&2; exit 1; }
done

script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repo_root=$(cd -- "$script_dir/../.." && pwd)
binary=$(realpath -- "$3")
if [[ ! -f $binary || ! -x $binary ]]; then
  echo "The AOT input must be an executable file: $binary" >&2
  exit 1
fi
mkdir -p -- "$4"
output=$(realpath -- "$4")
licenses="$output/LICENSES.txt"
icon="$repo_root/artifacts/package-assets/NestDeck.png"
if [[ ! -s $licenses || ! -s $icon ]]; then
  echo 'Generate LICENSES.txt and artifacts/package-assets/NestDeck.png before packaging.' >&2
  exit 1
fi
if [[ $(file --brief --mime-type -- "$icon") != image/png ]]; then
  echo "The shared application icon is not a PNG: $icon" >&2
  exit 1
fi
desktop-file-validate "$script_dir/nestdeck.desktop"

work=$(mktemp -d "$repo_root/artifacts/linux-package-$rid.XXXXXX")
trap 'rm -rf -- "$work"' EXIT
# Keep the package identity so dpkg and rpm recognize upgrades of existing installations.
package=remote
program="NestDeck-$rid"
root="$work/root"
install -Dm755 -- "$binary" "$root/opt/nestdeck/$program"
mkdir -p "$root/usr/bin"
ln -s "/opt/nestdeck/$program" "$root/usr/bin/nestdeck"
ln -s nestdeck "$root/usr/bin/remote"
install -Dm644 -- "$script_dir/nestdeck.desktop" "$root/usr/share/applications/nestdeck.desktop"
install -Dm644 -- "$icon" "$root/usr/share/icons/hicolor/256x256/apps/nestdeck.png"
install -Dm644 -- "$licenses" "$root/usr/share/doc/$package/LICENSES.txt"

# Package managers reserve '-' as a version/revision separator; '~' sorts before a stable release.
package_version=${version//-/\~}
deb="$output/nestdeck_${version}_${deb_arch}.deb"
rpm="$output/nestdeck-$version-1.$arch.rpm"
portable_name="NestDeck-$version-$rid"
archive="$output/$portable_name.tar.gz"
appimage="$output/NestDeck-$version-$arch.AppImage"

cp -a -- "$root" "$work/deb"
mkdir "$work/deb/DEBIAN"
cat > "$work/deb/DEBIAN/control" <<CONTROL
Package: $package
Version: $package_version
Architecture: $deb_arch
Maintainer: NestDeck contributors <maintainers@remote.invalid>
Section: net
Priority: optional
Depends: libc6, libgcc-s1, libstdc++6, zlib1g, libfontconfig1, libx11-6, libice6, libsm6, libsecret-tools, libicu76 | libicu74 | libicu72 | libicu70, libssl3t64 | libssl3
Description: Native AOT SSH SFTP and RDP client
 NestDeck runs without a system-wide .NET installation.
CONTROL
dpkg-deb --root-owner-group --build "$work/deb" "$deb"

cat > "$work/nestdeck.spec" <<SPEC
%global debug_package %{nil}
%global __os_install_post %{nil}
%global _build_id_links none
Name: $package
Version: $package_version
Release: 1
Summary: Native AOT SSH SFTP and RDP client
License: LicenseRef-NestDeck
BuildArch: $arch
Requires: libX11.so.6()(64bit), libICE.so.6()(64bit), libSM.so.6()(64bit), libfontconfig.so.1()(64bit), libz.so.1()(64bit), libstdc++.so.6()(64bit), libicu, openssl-libs, /usr/bin/secret-tool

%description
NestDeck runs without a system-wide .NET installation. The desktop requires
X11, Fontconfig, ICU and OpenSSL. Saving credentials requires secret-tool.
Distributed license notices are included in LICENSES.txt.

%install
mkdir -p "%{buildroot}"
cp -a "$root/." "%{buildroot}/"

%files
%defattr(-,root,root,-)
/opt/nestdeck
/usr/bin/nestdeck
/usr/bin/remote
/usr/share/applications/nestdeck.desktop
/usr/share/icons/hicolor/256x256/apps/nestdeck.png
%license /usr/share/doc/$package/LICENSES.txt
SPEC
rpmbuild -bb --target "$arch" --define "_topdir $work/rpm" "$work/nestdeck.spec"
built_rpm="$work/rpm/RPMS/$arch/$package-$package_version-1.$arch.rpm"
if [[ ! -s $built_rpm ]]; then
  echo "rpmbuild did not produce the expected package: $built_rpm" >&2
  exit 1
fi
cp -- "$built_rpm" "$rpm"

portable="$work/portable/$portable_name"
mkdir -p "$portable"
install -m755 -- "$binary" "$portable/$program"
ln -s "$program" "$portable/nestdeck"
install -m644 -- "$script_dir/nestdeck.desktop" "$portable/nestdeck.desktop"
install -m644 -- "$icon" "$portable/nestdeck.png"
install -m644 -- "$licenses" "$portable/LICENSES.txt"
tar -czf "$archive" -C "$work/portable" "$portable_name"

appdir="$work/AppDir"
mkdir -p "$appdir/usr/bin" "$appdir/usr/share/applications" "$appdir/usr/share/doc/nestdeck"
install -m755 -- "$binary" "$appdir/usr/bin/$program"
ln -s "$program" "$appdir/usr/bin/nestdeck"
install -m644 -- "$script_dir/nestdeck.desktop" "$appdir/nestdeck.desktop"
cp -- "$appdir/nestdeck.desktop" "$appdir/usr/share/applications/nestdeck.desktop"
install -m644 -- "$icon" "$appdir/nestdeck.png"
ln -s nestdeck.png "$appdir/.DirIcon"
install -m644 -- "$licenses" "$appdir/usr/share/doc/nestdeck/LICENSES.txt"
cat > "$appdir/AppRun" <<'APP_RUN'
#!/bin/sh
set -eu
app_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
export PATH="$app_dir/usr/bin:$PATH"
exec "$app_dir/usr/bin/nestdeck" "$@"
APP_RUN
chmod 755 "$appdir/AppRun"

download_verified() {
  local url=$1 target=$2 expected=$3
  if [[ ! -f $target ]]; then
    curl --fail --show-error --location --retry 3 --retry-all-errors --output "$target.partial" "$url"
    printf '%s  %s\n' "$expected" "$target.partial" | sha256sum --check
    mv -- "$target.partial" "$target"
  fi
  printf '%s  %s\n' "$expected" "$target" | sha256sum --check
  chmod 755 "$target"
}

tools="$repo_root/artifacts/tools"
mkdir -p "$tools"
appimagetool="$tools/appimagetool-1.9.1-$arch.AppImage"
runtime="$tools/appimage-runtime-fedfad51-$arch"
# Official AppImage release assets: appimagetool 1.9.1 and type2-runtime's 2026-10-19
# snapshot fedfad51acc2860b2916a1eef32ba4a500ff31ef.
# Pin hashes because the upstream continuous runtime URL can change in place.
download_verified "https://github.com/AppImage/appimagetool/releases/download/1.9.1/appimagetool-$arch.AppImage" "$appimagetool" "$tool_hash"
download_verified "https://github.com/AppImage/type2-runtime/releases/download/continuous/runtime-$arch" "$runtime" "$runtime_hash"
ARCH="$arch" APPIMAGE_EXTRACT_AND_RUN=1 "$appimagetool" --no-appstream --runtime-file "$runtime" "$appdir" "$appimage"
chmod 755 "$appimage"

verify_binary() {
  local packaged=$1
  if [[ ! -x $packaged ]] || ! cmp --silent -- "$binary" "$packaged"; then
    echo "The packaged AOT binary differs from its input: $packaged" >&2
    exit 1
  fi
}
smoke() {
  local packaged=$1 label=$2
  echo "Smoke testing the $label package entry"
  REMOTE_NATIVE_CACHE="$work/native-$label" timeout --kill-after=5s 60s "$packaged" --smoke-test
}

mkdir -p "$work/verify/deb" "$work/verify/rpm" "$work/verify/tar" "$work/verify/appimage"
dpkg-deb --extract "$deb" "$work/verify/deb"
verify_binary "$work/verify/deb/opt/nestdeck/$program"
smoke "$work/verify/deb/opt/nestdeck/$program" deb
# cpio 2.13 on Ubuntu 22.04 does not create parent directories for symlinks.
mkdir -p "$work/verify/rpm/usr/bin"
rpm2cpio "$rpm" | (cd "$work/verify/rpm" && cpio --extract --make-directories --quiet --no-absolute-filenames)
verify_binary "$work/verify/rpm/opt/nestdeck/$program"
smoke "$work/verify/rpm/opt/nestdeck/$program" rpm
tar -xzf "$archive" -C "$work/verify/tar"
verify_binary "$work/verify/tar/$portable_name/$program"
smoke "$work/verify/tar/$portable_name/nestdeck" tar
(cd "$work/verify/appimage" && env -u APPIMAGE_EXTRACT_AND_RUN "$appimage" --appimage-extract >/dev/null)
verify_binary "$work/verify/appimage/squashfs-root/usr/bin/$program"
echo 'Smoke testing the AppImage package entry'
APPIMAGE_EXTRACT_AND_RUN=1 REMOTE_NATIVE_CACHE="$work/native-appimage" timeout --kill-after=5s 60s "$appimage" --smoke-test

printf 'Verified packages\n%s\n%s\n%s\n%s\n' "$deb" "$rpm" "$archive" "$appimage"
