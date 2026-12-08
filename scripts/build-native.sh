#!/usr/bin/env bash
# Builds the native libraries with CMake, runs their tests and copies them to where the managed projects look:
# Hibiki.Audio.Native/Hibiki.Audio.{Miniaudio,Stretch}.Native/runtimes/<rid>/native (git-ignored). Linux and macOS;
# scripts/build-native.ps1 is the Windows counterpart.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
native="$root/Hibiki.Audio.Native"

case "$(uname -s)" in
    Linux) os=linux; extension=so ;;
    Darwin) os=osx; extension=dylib ;;
    *) echo "Unsupported system: $(uname -s)" >&2; exit 1 ;;
esac
case "$(uname -m)" in
    x86_64 | amd64) architecture=x64 ;;
    aarch64 | arm64) architecture=arm64 ;;
    *) echo "Unsupported architecture: $(uname -m)" >&2; exit 1 ;;
esac
rid="$os-$architecture"
build="$native/build/$rid"

cmake -S "$native" -B "$build" -DCMAKE_BUILD_TYPE=Release
cmake --build "$build"
ctest --test-dir "$build" --output-on-failure

for component in Miniaudio:libhibiki_miniaudio Stretch:libhibiki_stretch; do
    library="${component#*:}.$extension"
    target="$native/Hibiki.Audio.${component%:*}.Native/runtimes/$rid/native"
    mkdir -p "$target"
    cp "$build/out/$library" "$target/"
    echo "Copied $library to $target"
done
