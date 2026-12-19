#!/usr/bin/env bash
set -euo pipefail
cd -P -- "$(dirname -- "$0")/.."
mkdir -p artifacts
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT

# Include the .NET runtime. The guest needs neither the SDK nor CSS build tools.
dotnet publish src/DynamicDns -c Release -r linux-x64 --self-contained true \
    -p:RuntimeFrameworkVersion=10.0.16 -p:DebugType=None -o "$stage/app"
install -m 644 scripts/octodyndns.service "$stage/app/"
archive=artifacts/octodyndns-linux-x64.tar.gz
tar -C "$stage/app" -czf "$archive" .
digest=$(sha256sum "$archive")
sed "s/^digest=UNPACKAGED$/digest=${digest%% *}/" install.sh > artifacts/install.sh
chmod 755 artifacts/install.sh
echo "Copy artifacts/install.sh and $archive together to the guest or an HTTPS release directory."
