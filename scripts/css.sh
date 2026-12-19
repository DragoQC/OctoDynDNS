#!/usr/bin/env bash
set -euo pipefail
cd -P -- "$(dirname -- "$0")/.."
version=4.3.5
sha256=e47695cee3f0d90623a91f3939b08bdee610eb5ad99340adff9d4145b284d6cc
cli=".tools/tailwindcss-$version"
[[ $(uname -sm) == 'Linux x86_64' ]] || { echo "CSS rebuild requires Linux x64." >&2; exit 1; }
mkdir -p .tools
if [[ ! -f $cli ]]; then
    temp=$(mktemp .tools/tailwind.XXXXXX)
    trap 'rm -f -- "$temp"' EXIT
    curl --proto '=https' --proto-redir '=https' -fsSL --retry 2 \
        "https://github.com/tailwindlabs/tailwindcss/releases/download/v$version/tailwindcss-linux-x64" -o "$temp"
    printf '%s  %s\n' "$sha256" "$temp" | sha256sum --check
    chmod 755 "$temp"
    mv "$temp" "$cli"
fi
printf '%s  %s\n' "$sha256" "$cli" | sha256sum --check
"$cli" -i src/DynamicDns/Styles/site.css -o src/DynamicDns/wwwroot/app.css --minify
