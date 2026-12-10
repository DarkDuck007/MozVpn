#!/usr/bin/env bash
# Golden equivalence check for the Moz_Avalonia -> Moz.App.Core split.
#
# Builds tools/golden/Moz.Golden twice: against a source snapshot of the pre-split commit (old) and against the
# current Moz.App.Core (new). Runs both in a throwaway sandbox (HOME and XDG_DATA_HOME point into it, so the real
# ~/.local/share/MozVpn is never written) and diffs their outputs. Exit code 0 = identical.
#
# Environment:
#   GOLDEN_BASE       commit of the pre-split app (default 7d1c7ea)
#   GOLDEN_OLD_ROOT   where the old snapshot is extracted (default: $TMPDIR/moz-golden-old; reused if present)
#   GOLDEN_OUT        output directory (default: a new temporary directory)
#   GOLDEN_REAL_SETTINGS  settings file to round-trip read-only (default ~/.local/share/MozVpn/avalonia-settings.json;
#                         copied into the sandbox first, never written)
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
base="${GOLDEN_BASE:-7d1c7ea}"
tmp="${TMPDIR:-/tmp}"
old_root="${GOLDEN_OLD_ROOT:-$tmp/moz-golden-old}"
out="${GOLDEN_OUT:-$(mktemp -d "$tmp/moz-golden.XXXXXX")}"
real_settings="${GOLDEN_REAL_SETTINGS:-${XDG_DATA_HOME:-$HOME/.local/share}/MozVpn/avalonia-settings.json}"

# 1. Source snapshot of the pre-split commit, including the submodules MozUtil needs. git archive leaves no
#    worktree registration behind; the submodule commits are taken from the base commit's tree.
if [[ ! -f "$old_root/Moz_Avalonia/Moz_Avalonia.csproj" ]]; then
    echo "Extracting $base into $old_root"
    mkdir -p "$old_root"
    git -C "$repo" archive --format=tar "$base" | tar -x -C "$old_root"
    for sub in LiteNetLib STUN HttpToSocks5Proxy; do
        sha="$(git -C "$repo" rev-parse "$base:$sub")"
        if ! git -C "$repo/$sub" cat-file -e "$sha^{commit}" 2>/dev/null; then
            echo "Submodule $sub is missing commit $sha; run: git submodule update --init $sub" >&2
            exit 2
        fi
        mkdir -p "$old_root/$sub"
        git -C "$repo/$sub" archive --format=tar "$sha" | tar -x -C "$old_root/$sub"
    done
fi

mkdir -p "$out"
echo "Output: $out"

build() {
    local target="$1"
    dotnet build "$here/Moz.Golden.csproj" -c Release -nologo -v:q \
        -p:GoldenTarget="$target" -p:GoldenOldRoot="$old_root" -p:EnableAndroidTarget=false \
        --artifacts-path "$out/build-$target" >"$out/build-$target.log" 2>&1 \
        || { tail -40 "$out/build-$target.log" >&2; echo "Build ($target) failed" >&2; exit 2; }
}

run() {
    local target="$1"
    local sandbox
    sandbox="$(mktemp -d "$out/sandbox-$target.XXXXXX")"
    mkdir -p "$sandbox/home/.local/share" "$sandbox/home/.cache" "$sandbox/home/.config"
    local settings_copy=""
    if [[ -f "$real_settings" ]]; then
        settings_copy="$sandbox/settings-copy.json"
        cp "$real_settings" "$settings_copy"
        chmod 0400 "$settings_copy"
    fi
    local dll
    dll="$(find "$out/build-$target/bin" -name Moz.Golden.dll -print -quit)"
    HOME="$sandbox/home" XDG_DATA_HOME="$sandbox/home/.local/share" XDG_CACHE_HOME="$sandbox/home/.cache" \
        XDG_CONFIG_HOME="$sandbox/home/.config" GOLDEN_SANDBOX="$sandbox" GOLDEN_SETTINGS_COPY="$settings_copy" \
        DOTNET_CLI_HOME="$sandbox/home" \
        dotnet "$dll" "$out/$target" >"$out/run-$target.log" 2>&1 \
        || { tail -40 "$out/run-$target.log" >&2; echo "Run ($target) failed" >&2; exit 2; }
    rm -rf "$sandbox"
}

for target in old new; do
    echo "Building $target"
    build "$target"
done
for target in old new; do
    echo "Running $target"
    run "$target"
done

echo
for f in "$out"/old/*; do
    name="$(basename "$f")"
    printf '%-16s %6s lines  ' "$name" "$(wc -l <"$f")"
    if cmp -s "$f" "$out/new/$name"; then echo "identical"; else echo "DIFFERENT"; fi
done
if diff -ru "$out/old" "$out/new" >"$out/golden.diff"; then
    echo "Golden outputs identical."
    exit 0
fi
echo "Golden outputs differ: $out/golden.diff"
head -80 "$out/golden.diff"
exit 1
