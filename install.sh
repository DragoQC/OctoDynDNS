#!/usr/bin/env bash
set -euo pipefail
digest=UNPACKAGED
name=octodyndns
root=/opt/$name
unit=/etc/systemd/system/$name.service
archive=$name-linux-x64.tar.gz

fail() { echo "OctoDynDNS: $*" >&2; exit 1; }
[[ $digest != UNPACKAGED ]] || fail "Run scripts/package.sh first, then use artifacts/install.sh."
[[ $EUID == 0 ]] || fail "Run as root inside the Debian LXC."
[[ -d /run/systemd/system && $(uname -m) == x86_64 ]] || fail "Requires systemd on Linux x64."
[[ $(systemd-detect-virt --container) == lxc ]] || fail "Run inside the LXC, never on the hypervisor."
# shellcheck source=/dev/null
source /etc/os-release
[[ $ID == debian && $VERSION_ID == 13 ]] || fail "Requires Debian 13."

umask 022
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
if [[ $# == 0 ]]; then
    cp -- "$(dirname -- "$0")/$archive" "$tmp/app.tar.gz"
else
    [[ $# == 1 && $1 == https://* ]] || fail "Expected a single HTTPS release directory."
    curl --proto '=https' --proto-redir '=https' -fsSL --retry 2 "${1%/}/$archive" -o "$tmp/app.tar.gz"
fi
printf '%s  %s\n' "$digest" "$tmp/app.tar.gz" | sha256sum --check || fail "Package verification failed."

missing=()
for package in ca-certificates curl libc6 libgcc-s1 libgssapi-krb5-2 libicu76 libssl3t64 libstdc++6 tzdata; do
    [[ $(dpkg-query -W -f='${db:Status-Status}' "$package" 2>/dev/null) == installed ]] || missing+=("$package")
done
if (( ${#missing[@]} )); then
    apt-get update
    DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends "${missing[@]}"
fi
if ! getent passwd "$name" >/dev/null; then
    useradd --system --user-group --home-dir "/var/lib/$name" --no-create-home --shell /usr/sbin/nologin "$name"
fi
[[ $(id -u "$name") != 0 ]] || fail "Refusing to run the service as root."
install -d -m 755 "$root"
release=$(mktemp -d "$root/release.XXXXXX")
tar --no-same-owner -xzf "$tmp/app.tar.gz" -C "$release"
chmod 755 "$release"
[[ -x $release/OctoDynDNS && -f $release/$name.service ]] || fail "Incomplete release."
previous=$(readlink "$root/current" || true)

activate() {
    install -m 644 "$1/$name.service" "$unit" || return 1
    ln -sfn "$1" "$root/next" || return 1
    mv -Tf "$root/next" "$root/current" || return 1
    systemctl daemon-reload || return 1
    systemctl restart "$name" || return 1
    curl -fsS --retry 8 --retry-delay 1 --retry-connrefused --max-time 3 \
        http://127.0.0.1:5080/status -o /dev/null || return 1
    systemctl is-active --quiet "$name"
}
if ! activate "$release"; then
    if [[ $previous == "$root"/release.* ]]; then
        activate "$previous" || fail "Rollback failed. Check journalctl -u $name."
    fi
    fail "Startup failed. Check journalctl -u $name."
fi
systemctl enable "$name"
if [[ $previous =~ ^/opt/octodyndns/release\.[[:alnum:]]{6}$ ]]; then
    rm -rf -- "$previous"
fi
echo "OctoDynDNS is running on http://127.0.0.1:5080 inside the LXC."
echo "Forward that port with SSH to configure DNS. Existing settings are preserved."
