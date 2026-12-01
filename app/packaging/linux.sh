#!/bin/sh
# Remote Manager 2.0 for Linux with the 1.x file names and package name, so installed 1.x copies update to it:
#   SSH-Manager-Linux.deb     ssh-manager-desktop, files in /usr/lib/ssh-manager (as the 1.x DEB)
#   SSH-Manager-Linux.rpm     ssh-manager-desktop, noarch as 1.x (the 1.x updater checks it), files in /usr/share/ssh-manager
#   SSH-Manager-Linux.tar.gz  ssh-manager-<version>/ with the program, run ./ssh-manager
# The program is a self-contained x86_64 build; the command stays `ssh-manager`, the menu entry and icon keep their names.
#   sh app/packaging/linux.sh 2.0.0 build/app-release
set -eu
version=$1
# Packages write a beta as 2.0.0~beta.3: the tilde sorts it before 2.0.0 in dpkg and rpm (a hyphen is not allowed in rpm).
package_version=$(printf '%s' "$version" | tr '-' '~')
output=${2:-build/app-release}
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
mkdir -p "$output"
output=$(CDPATH= cd -- "$output" && pwd)
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT HUP INT TERM

dotnet publish "$root/app/RemoteManager.App" -c Release -r linux-x64 --self-contained \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
    -p:PublishTrimmed=true -p:TrimMode=partial -p:Version="$version" -o "$stage/publish" -nologo
"$stage/publish/RemoteManager" --pty-selftest

# Folder: ssh-manager-<version>/ssh-manager plus the pty helper (it must sit next to the program).
app="$stage/ssh-manager-$version"
install -d "$app"
install -m 0755 "$stage/publish/RemoteManager" "$app/ssh-manager"
install -m 0755 "$stage/publish/rm-pty-helper" "$app/rm-pty-helper"
install -m 0644 "$root/assets/AppMark.png" "$app/icon.png"
install -m 0644 "$root/LICENSE" "$app/LICENSE"
install -m 0644 "$root/linux/ssh-manager.desktop" "$app/ssh-manager.desktop"
tar -C "$stage" -czf "$output/SSH-Manager-Linux.tar.gz" "ssh-manager-$version"

files() { # $1 = package root, $2 = program folder inside it (/usr/lib/ssh-manager or /usr/share/ssh-manager)
    install -d "$1$2" "$1/usr/bin" "$1/usr/share/applications" "$1/usr/share/icons/hicolor/256x256/apps" "$1/usr/share/doc/ssh-manager-desktop"
    install -m 0755 "$app/ssh-manager" "$1$2/ssh-manager"
    install -m 0755 "$app/rm-pty-helper" "$1$2/rm-pty-helper"
    install -m 0644 "$app/icon.png" "$1$2/icon.png"
    install -m 0644 "$app/icon.png" "$1/usr/share/icons/hicolor/256x256/apps/ssh-manager.png"
    install -m 0644 "$root/linux/ssh-manager.desktop" "$1/usr/share/applications/ssh-manager.desktop"
    install -m 0644 "$root/LICENSE" "$1/usr/share/doc/ssh-manager-desktop/copyright"
    ln -s "..${2#/usr}/ssh-manager" "$1/usr/bin/ssh-manager"
}

pkg="$stage/deb"
files "$pkg" /usr/lib/ssh-manager
install -d "$pkg/DEBIAN"
cat > "$pkg/DEBIAN/control" <<EOF
Package: ssh-manager-desktop
Version: $package_version
Section: net
Priority: optional
Architecture: amd64
Maintainer: Remote Manager contributors <3994042+Clarkufa@users.noreply.github.com>
Depends: openssh-client, libsecret-tools, libx11-6, libice6, libsm6, libfontconfig1, libicu76 | libicu74 | libicu72 | libicu70 | libicu67
Recommends: pkexec, freerdp3-x11 | freerdp3-wayland | freerdp2-x11
Homepage: https://github.com/Clarkufa/sshmanager
Description: Remote Manager: SSH, SFTP, RDP and VNC connections
 One window for SSH terminals, SFTP files and VNC/RDP desktops, with OpenSSH
 profiles, saved passwords through Secret Service and a command palette.
EOF
dpkg-deb --root-owner-group --build "$pkg" "$output/SSH-Manager-Linux.deb"

# RPM: noarch like 1.x, because the 1.x updater only accepts that; the program inside is x86_64.
rpm="$stage/rpm"
install -d "$rpm/SOURCES" "$rpm/SPECS" "$rpm/root"
files "$rpm/root" /usr/share/ssh-manager
cat > "$rpm/SPECS/ssh-manager.spec" <<EOF
%define _binaries_in_noarch_packages_terminate_build 0
%define _build_id_links none
%define __strip /bin/true
%define debug_package %{nil}
Name:           ssh-manager-desktop
Version:        $package_version
Release:        1
Summary:        Remote Manager: SSH, SFTP, RDP and VNC connections
License:        MIT
URL:            https://github.com/Clarkufa/sshmanager
BuildArch:      noarch
AutoReqProv:    no
Requires:       /usr/bin/ssh
Requires:       /usr/bin/secret-tool
Requires:       libX11 libICE libSM fontconfig libicu
Recommends:     /usr/bin/pkexec
Recommends:     freerdp

%description
One window for SSH terminals, SFTP files and VNC/RDP desktops, with OpenSSH
profiles, saved passwords through Secret Service and a command palette
(x86_64 build).

%install
cp -a $rpm/root/. %{buildroot}/

%files
%license /usr/share/doc/ssh-manager-desktop/copyright
/usr/bin/ssh-manager
/usr/share/ssh-manager/
/usr/share/applications/ssh-manager.desktop
/usr/share/icons/hicolor/256x256/apps/ssh-manager.png
EOF
rpmbuild -bb --define "_topdir $rpm" "$rpm/SPECS/ssh-manager.spec"
install -m 0644 "$rpm/RPMS/noarch/ssh-manager-desktop-$package_version-1.noarch.rpm" "$output/SSH-Manager-Linux.rpm"
ls -la "$output"
