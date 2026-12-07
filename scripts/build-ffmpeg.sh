#!/usr/bin/env bash
# Builds Hibiki's FFmpeg (avutil, swresample, avcodec, avformat): audio demuxers and decoders only, LGPL 2.1 or later,
# no network; then the hibiki_ffmpeg wrapper over it, and runs the wrapper's test. On Linux, WSL included, it builds
# for linux-x64 and, cross-compiling with mingw-w64, win-x64 (that test runs only under WSL). On an Apple Silicon Mac
# it builds for osx-arm64, for macOS 15 and later.
#
#   scripts/build-ffmpeg.sh [linux-x64] [win-x64] [osx-arm64]      all that this machine builds when none is named
#
# Needs make, curl and xz; on Linux also gcc, nasm and pkg-config, and mingw-w64 for win-x64; on macOS the Xcode command
# line tools. The libraries are copied to
# Hibiki.Audio.Native/Hibiki.Audio.FFmpeg.Native/runtimes/<rid>/native (git-ignored). Source, objects and the installed
# headers stay under HIBIKI_FFMPEG_WORK (default ~/.cache/hibiki-ffmpeg), which in WSL is much faster than /mnt.
# A linux-x64 library needs the glibc of the machine that built it, or a newer one.
set -euo pipefail

version=9.0.3
# Taken from a download whose signature by FFmpeg's release key (FCF9 86EA 15E6 E293 A564  4F10 B432 2F04 D676 58D8)
# was checked.
sha256=ca9648b3add91f598ae8fecdddc18d8e58adc210efff22fd14a3ed39664aa7da
# The linker and strip stamp DLLs with this instead of the time of day, so that the same source and compiler give the
# same bytes. It is when the release was signed.
export SOURCE_DATE_EPOCH=1795843130

demuxers=(aac aiff ape asf dsf flac iff mov mp3 mpc mpc8 ogg tta wav wv)
decoders=(
    aac alac ape flac mp3float mpc7 mpc8 opus tta vorbis wavpack
    wmalossless wmapro wmav1 wmav2 wmavoice
    dsd_lsbf dsd_lsbf_planar dsd_msbf dsd_msbf_planar dst
    adpcm_ima_wav adpcm_ms pcm_alaw pcm_f32be pcm_f32le pcm_f64be pcm_f64le pcm_mulaw
    pcm_s16be pcm_s16le pcm_s24be pcm_s24le pcm_s32be pcm_s32le pcm_s8 pcm_u8
)
parsers=(aac flac mpegaudio opus vorbis)

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="${HIBIKI_FFMPEG_WORK:-$HOME/.cache/hibiki-ffmpeg}"
archive="$work/download/ffmpeg-$version.tar.xz"

case "$(uname -s)-$(uname -m)" in
    Darwin-arm64) buildable=(osx-arm64) ;;
    Linux-*) buildable=(linux-x64 win-x64) ;;
    *) echo "FFmpeg is built on Linux or an Apple Silicon Mac, not $(uname -s) $(uname -m)" >&2; exit 1 ;;
esac
targets=("${buildable[@]}")
[ $# -eq 0 ] || targets=("$@")
for rid in "${targets[@]}"; do
    case " ${buildable[*]} " in
        *" $rid "*) ;;
        *) echo "Unknown target: $rid (this machine builds ${buildable[*]})" >&2; exit 1 ;;
    esac
done

fail() {
    echo "build-ffmpeg: $*" >&2
    exit 1
}

join() {
    local IFS=,
    echo "$*"
}

upper() {
    echo "$1" | tr '[:lower:]' '[:upper:]'
}

if [ ! -f "$archive" ]; then
    mkdir -p "$work/download"
    curl -fsSL --proto '=https' -o "$archive.part" "https://ffmpeg.org/releases/ffmpeg-$version.tar.xz"
    mv "$archive.part" "$archive"
fi
# macOS has shasum where Linux has sha256sum.
actual="$( (command -v sha256sum >/dev/null && sha256sum "$archive" || shasum -a 256 "$archive") | cut -d' ' -f1)"
[ "$actual" = "$sha256" ] || fail "checksum mismatch, delete $archive and look into why"

rm -rf "$work/src"
mkdir -p "$work/src"
tar -xf "$archive" -C "$work/src"

# Release inputs: the exact verified upstream archive, its LGPL text, and one build record per RID.
source="$root/Hibiki.Audio.Native/Hibiki.Audio.FFmpeg.Native/source"
mkdir -p "$source"
cp "$archive" "$source/"
cp "$work/src/ffmpeg-$version/COPYING.LGPLv2.1" "$source/"

for rid in "${targets[@]}"; do
    build="$work/build/$rid"
    install="$work/install/$rid"
    rm -rf "$build" "$install"
    mkdir -p "$build"

    # The options are recorded inside the libraries, so no path of this machine may be among them.
    options=(
        --prefix=/hibiki --build-suffix=-hibiki
        --enable-shared --disable-static --disable-programs --disable-doc --disable-debug
        --disable-network --disable-autodetect --disable-everything
        --disable-avdevice --disable-avfilter --disable-swscale
        --enable-protocol=file
        "--enable-demuxer=$(join "${demuxers[@]}")"
        "--enable-decoder=$(join "${decoders[@]}")"
        "--enable-parser=$(join "${parsers[@]}")"
    )
    # --disable-autodetect also turns threads off, and without them FFmpeg's one-time initialisation is not safe.
    case $rid in
        linux-x64)
            # So that the libraries find each other in the folder they are in. configure evals the flag and make then
            # expands it twice, hence four escaped dollars: the linker must get $ORIGIN itself.
            options+=(--enable-pthreads "--extra-ldsoflags=-Wl,-rpath,'\\\$\\\$\\\$\\\$ORIGIN'")
            ;;
        win-x64)
            options+=(
                --arch=x86_64 --target-os=mingw32 --cross-prefix=x86_64-w64-mingw32-
                --enable-w32threads --extra-ldflags=-static-libgcc
            )
            ;;
        osx-arm64)
            export MACOSX_DEPLOYMENT_TARGET=15.0 # read by the compiler and the linker, here and for the wrapper below
            # So that the libraries find each other in the folder they are in.
            options+=(--enable-pthreads --install-name-dir=@loader_path)
            ;;
    esac

    cd "$build"
    "../../src/ffmpeg-$version/configure" "${options[@]}"

    # configure only warns about a component it does not know, so check what it settled on.
    grep -q '#define FFMPEG_LICENSE "LGPL version 2.1 or later"' config.h || fail "not an LGPL 2.1 build"
    grep -q '#define HAVE_THREADS 1' config.h || fail "built without threads"
    grep -q '#define CONFIG_NETWORK 0' config.h || fail "built with network support"
    for name in "${demuxers[@]}"; do
        grep -q "#define CONFIG_$(upper "$name")_DEMUXER 1" config_components.h || fail "demuxer $name is missing"
    done
    for name in "${decoders[@]}"; do
        grep -q "#define CONFIG_$(upper "$name")_DECODER 1" config_components.h || fail "decoder $name is missing"
    done
    for name in "${parsers[@]}"; do
        grep -q "#define CONFIG_$(upper "$name")_PARSER 1" config_components.h || fail "parser $name is missing"
    done

    make -j"$(getconf _NPROCESSORS_ONLN)"
    make install DESTDIR="$install"
    cd "$root"

    target="$root/Hibiki.Audio.Native/Hibiki.Audio.FFmpeg.Native/runtimes/$rid/native"
    mkdir -p "$target"
    rm -f "$target"/*-hibiki*
    case $rid in
        linux-x64)
            # One real file per library, under the name the others ask for: packages do not keep symbolic links.
            for library in "$install"/hibiki/lib/lib*-hibiki.so; do
                soname="$(readelf -d "$library" | sed -n 's/.*(SONAME).*\[\(.*\)\]/\1/p')"
                [ -n "$soname" ] || fail "$library has no soname"
                cp -L "$library" "$target/$soname"
            done
            for library in "$target"/*-hibiki*; do
                readelf -d "$library" | grep -q 'RUNPATH.*\[\$ORIGIN\]' || fail "$library does not search its own folder"
                readelf -d "$library" | sed -n 's/.*(NEEDED).*\[\(.*\)\]/\1/p' |
                    grep -Ev -- '-hibiki\.so\.|^lib(c|m)\.so\.|^libpthread\.so\.|^ld-linux' &&
                    fail "$library needs the above, which a user may not have"
            done
            ;;
        win-x64)
            cp "$install"/hibiki/bin/*-hibiki-*.dll "$target/"
            for library in "$target"/*.dll; do
                x86_64-w64-mingw32-objdump -p "$library" | sed -n 's/.*DLL Name: //p' |
                    grep -E '^lib(gcc|winpthread|stdc)' &&
                    fail "$library needs the above mingw runtime DLL"
            done
            ;;
        osx-arm64)
            # One real file per library, under the name the others ask for: packages do not keep symbolic links.
            for library in "$install"/hibiki/lib/lib*-hibiki.dylib; do
                name="$(otool -D "$library" | tail -n 1)"
                case $name in
                    @loader_path/*) cp -L "$library" "$target/${name#@loader_path/}" ;;
                    *) fail "$library is named $name" ;;
                esac
            done
            ;;
    esac
    # The wrapper and its test, with the same compiler.
    native="$root/Hibiki.Audio.Native"
    flags=(-std=gnu11 -O2 -Wall -Wextra -Werror -I "$native/shim")
    ffmpeg=(
        -isystem "$install/hibiki/include" -L"$install/hibiki/lib"
        -lavformat-hibiki -lavcodec-hibiki -lswresample-hibiki -lavutil-hibiki
    )
    test="$native/build/ffmpeg-$rid"
    rm -rf "$test"
    mkdir -p "$test"
    case $rid in
        linux-x64)
            gcc "${flags[@]}" -fPIC -shared -s -fvisibility=hidden "$native/shim/hibiki_ffmpeg.c" \
                -o "$target/libhibiki_ffmpeg.so" "${ffmpeg[@]}" '-Wl,-rpath,$ORIGIN'
            gcc "${flags[@]}" "$native/tests/ffmpeg_smoke.c" -o "$test/ffmpeg_smoke" \
                -L"$target" -lhibiki_ffmpeg -lm "-Wl,-rpath,$target" "-Wl,-rpath-link,$target"
            (cd "$test" && ./ffmpeg_smoke) || fail "the wrapper's test failed"
            ;;
        osx-arm64)
            clang "${flags[@]}" -dynamiclib -fvisibility=hidden -Wl,-x -install_name @rpath/libhibiki_ffmpeg.dylib \
                "$native/shim/hibiki_ffmpeg.c" -o "$target/libhibiki_ffmpeg.dylib" "${ffmpeg[@]}"
            for library in "$target"/*.dylib; do
                # The first line is the file, the second the library's own name; the rest is what it needs.
                otool -L "$library" | tail -n +3 | awk '{print $1}' |
                    grep -Ev '^(@loader_path/|/usr/lib/|/System/Library/)' &&
                    fail "$library needs the above, which a user may not have"
                # Not grep -q: it stops reading at the match, which pipefail would take for a failure.
                otool -l "$library" | grep 'minos 15\.0' >/dev/null || fail "$library is not built for macOS 15"
            done
            clang "${flags[@]}" "$native/tests/ffmpeg_smoke.c" -o "$test/ffmpeg_smoke" \
                -L"$target" -lhibiki_ffmpeg -lm "-Wl,-rpath,$target"
            (cd "$test" && ./ffmpeg_smoke) || fail "the wrapper's test failed"
            ;;
        win-x64)
            x86_64-w64-mingw32-gcc "${flags[@]}" -shared -s -static-libgcc "$native/shim/hibiki_ffmpeg.c" \
                -o "$target/hibiki_ffmpeg.dll" "${ffmpeg[@]}"
            x86_64-w64-mingw32-gcc "${flags[@]}" -static-libgcc "$native/tests/ffmpeg_smoke.c" \
                -o "$test/ffmpeg_smoke.exe" "$target/hibiki_ffmpeg.dll"
            cp "$target"/*.dll "$test/"
            if [ -n "${WSL_DISTRO_NAME:-}" ]; then
                (cd "$test" && ./ffmpeg_smoke.exe) || fail "the wrapper's test failed"
            else
                echo "Not under WSL: the Windows test is built in $test but not run."
            fi
            ;;
    esac
    grep -Fq -- "$HOME" "$target"/* && fail "a library in $target contains $HOME"

    # Record the configuration only after the native build and its available checks succeed.
    {
        printf 'FFmpeg version: %s\nSource SHA-256: %s\nRID: %s\nSOURCE_DATE_EPOCH: %s\n' "$version" "$sha256" "$rid" "$SOURCE_DATE_EPOCH"
        printf 'Configure: ./configure'
        printf ' %q' "${options[@]}"
        printf '\n'
        case $rid in
            linux-x64) gcc --version ;;
            win-x64) x86_64-w64-mingw32-gcc --version ;;
            osx-arm64) printf 'MACOSX_DEPLOYMENT_TARGET=%s\n' "$MACOSX_DEPLOYMENT_TARGET"; clang --version ;;
        esac
    } > "$source/configure-$rid.txt"

    echo "Copied FFmpeg and the wrapper to $target"
done
