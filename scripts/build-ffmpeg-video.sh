#!/usr/bin/env bash
# Builds Hibiki's second FFmpeg, the one for video (avutil, avcodec, avformat, swscale), whose libraries are named
# -hbkv so that they can sit beside the audio ones (-hibiki, scripts/build-ffmpeg.sh) in one process: demuxers for
# WebM/Matroska, MP4 and Ogg, decoders for VP8, VP9, Theora and AV1 (the last through dav1d, built here and linked in
# statically), LGPL 2.1 or later, no network, no H.264 or HEVC decoder (the wrapper hands those to the system's own on
# win-x64, shim/hbk_system_mf.c, and osx-arm64, shim/hbk_system_vt.c). Then the hibiki_video wrapper over it, and runs the wrapper's tests (and
# a test that loads it together with the audio wrapper, if the audio libraries have been built too). On Linux, WSL
# included, it builds for linux-x64 and, cross-compiling with mingw-w64, win-x64 (those tests run only under WSL). On an
# Apple Silicon Mac it builds osx-arm64, for macOS 15 and later.
#
#   scripts/build-ffmpeg-video.sh [linux-x64] [win-x64] [osx-arm64]      all that this machine builds when none is named
#
# Needs what build-ffmpeg.sh needs, and meson and ninja for dav1d. The libraries are copied to
# Hibiki.Audio.Native/Hibiki.Audio.Video.Native/runtimes/<rid>/native (git-ignored). Source, objects and the installed
# headers stay under HIBIKI_FFMPEG_WORK (default ~/.cache/hibiki-ffmpeg, in folders of their own: the audio build is left
# alone). A linux-x64 library needs the glibc of the machine that built it, or a newer one.
set -euo pipefail

ffmpeg_version=9.0.3
# Taken from a download whose signature by FFmpeg's release key (FCF9 86EA 15E6 E293 A564  4F10 B432 2F04 D676 58D8)
# was checked.
ffmpeg_sha256=ca9648b3add91f598ae8fecdddc18d8e58adc210efff22fd14a3ed39664aa7da
dav1d_version=1.5.5
# Taken from a download from downloads.videolan.org whose signature was checked: good, by "VideoLAN Release Signing Key
# (2018)", fingerprint 65F7 C6B4 206B D057 A7EB  7378 7180 713B E58D 1ADC, a key fetched from download.videolan.org (it
# is not certified by anyone I could check against).
dav1d_sha256=ca96b1d0ba3f01f55de7231d775892b64994ba061aaeeaaa4f662a390b3abf9e
# The linker and strip stamp DLLs with this instead of the time of day, so that the same source and compiler give the
# same bytes. It is when the FFmpeg release was signed.
export SOURCE_DATE_EPOCH=1795843130

demuxers=(matroska mov ogg)
decoders=(vp8 vp9 theora libdav1d)
parsers=(vp8 vp9 av1)
# Hardware decoding is the system's own, Direct3D 11 on Windows and VideoToolbox on macOS; Linux has none. FFmpeg's AV1
# decoder is one only the hardware can run, so it is built next to dav1d, which stays the processor's.
hwaccels=()
# H.264 and HEVC are decoded by the system (Windows and macOS). Windows's decoders want them with start codes, which
# these filters put in; they only rewrite the framing.
bsfs=()
system_sources=()
system_libraries=()

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="${HIBIKI_FFMPEG_WORK:-$HOME/.cache/hibiki-ffmpeg}"
ffmpeg_archive="$work/download/ffmpeg-$ffmpeg_version.tar.xz"
dav1d_archive="$work/download/dav1d-$dav1d_version.tar.xz"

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
    echo "build-ffmpeg-video: $*" >&2
    exit 1
}

join() {
    local IFS=,
    echo "$*"
}

upper() {
    echo "$1" | tr '[:lower:]' '[:upper:]'
}

command -v meson >/dev/null || fail "meson is needed to build dav1d (apt install meson ninja-build, or brew install meson ninja)"
command -v ninja >/dev/null || fail "ninja is needed to build dav1d"

# Downloads an archive if it is not there, and checks it either way.
fetch() { # url archive sha256
    if [ ! -f "$2" ]; then
        mkdir -p "$work/download"
        curl -fsSL --proto '=https' -o "$2.part" "$1"
        mv "$2.part" "$2"
    fi
    # macOS has shasum where Linux has sha256sum.
    local actual
    actual="$( (command -v sha256sum >/dev/null && sha256sum "$2" || shasum -a 256 "$2") | cut -d' ' -f1)"
    [ "$actual" = "$3" ] || fail "checksum mismatch, delete $2 and look into why"
}

fetch "https://ffmpeg.org/releases/ffmpeg-$ffmpeg_version.tar.xz" "$ffmpeg_archive" "$ffmpeg_sha256"
fetch "https://downloads.videolan.org/pub/videolan/dav1d/$dav1d_version/dav1d-$dav1d_version.tar.xz" "$dav1d_archive" \
    "$dav1d_sha256"

rm -rf "$work/video-src"
mkdir -p "$work/video-src"
tar -xf "$ffmpeg_archive" -C "$work/video-src"
tar -xf "$dav1d_archive" -C "$work/video-src"

# Release inputs: the exact verified upstream archives, their licence texts, and one build record per RID.
source="$root/Hibiki.Audio.Native/Hibiki.Audio.Video.Native/source"
mkdir -p "$source"
cp "$ffmpeg_archive" "$dav1d_archive" "$source/"
cp "$work/video-src/ffmpeg-$ffmpeg_version/COPYING.LGPLv2.1" "$source/"
cp "$work/video-src/dav1d-$dav1d_version/COPYING" "$source/COPYING.dav1d"

for rid in "${targets[@]}"; do
    dav1d_build="$work/video-build/$rid/dav1d"
    dav1d_install="$work/video-install/$rid/dav1d"
    build="$work/video-build/$rid/ffmpeg"
    install="$work/video-install/$rid/ffmpeg"
    rm -rf "$dav1d_build" "$dav1d_install" "$build" "$install"
    mkdir -p "$build"

    hwaccels=()
    bsfs=()
    system_sources=()
    system_libraries=()
    case $rid in
        osx-arm64) export MACOSX_DEPLOYMENT_TARGET=15.0 ;; # read by the compiler and the linker, here and for dav1d and the wrapper below
    esac

    # dav1d, as a static library of its own, so that it ends up inside libavcodec and needs nothing of the user's.
    meson_options=(
        --prefix="$dav1d_install" --libdir=lib --buildtype=release --default-library=static
        -Denable_tools=false -Denable_tests=false -Denable_examples=false -Denable_docs=false
    )
    if [ "$rid" = win-x64 ]; then
        cross="$work/video-build/$rid/meson-cross.ini"
        cat > "$cross" <<EOF
[binaries]
c = 'x86_64-w64-mingw32-gcc'
ar = 'x86_64-w64-mingw32-ar'
strip = 'x86_64-w64-mingw32-strip'
windres = 'x86_64-w64-mingw32-windres'

[host_machine]
system = 'windows'
cpu_family = 'x86_64'
cpu = 'x86_64'
endian = 'little'
EOF
        meson_options+=(--cross-file "$cross")
    fi
    meson setup "$dav1d_build" "$work/video-src/dav1d-$dav1d_version" "${meson_options[@]}"
    ninja -C "$dav1d_build" install

    # The options are recorded inside the libraries, so no path of this machine may be among them.
    options=(
        --prefix=/hbkv --build-suffix=-hbkv
        --enable-shared --disable-static --disable-programs --disable-doc --disable-debug
        --disable-network --disable-autodetect --disable-everything
        --disable-avdevice --disable-avfilter --disable-swresample
        --enable-swscale --enable-libdav1d --pkg-config=pkg-config --pkg-config-flags=--static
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
                --enable-d3d11va --enable-decoder=av1
            )
            hwaccels=(vp9_d3d11va vp9_d3d11va2 av1_d3d11va av1_d3d11va2)
            bsfs=(h264_mp4toannexb hevc_mp4toannexb)
            options+=("--enable-bsf=$(join "${bsfs[@]}")")
            system_sources=("$root/Hibiki.Audio.Native/shim/hbk_system_mf.c")
            system_libraries=(-lmfuuid -ldxguid -lole32)
            ;;
        osx-arm64)
            # So that the libraries find each other in the folder they are in.
            options+=(--enable-pthreads --install-name-dir=@loader_path --enable-videotoolbox --enable-decoder=av1)
            hwaccels=(vp9_videotoolbox av1_videotoolbox)
            system_sources=("$root/Hibiki.Audio.Native/shim/hbk_system_vt.c")
            system_libraries=(-framework VideoToolbox -framework CoreMedia -framework CoreVideo -framework CoreFoundation)
            ;;
    esac
    if [ ${#hwaccels[@]} -gt 0 ]; then
        options+=("--enable-hwaccel=$(join "${hwaccels[@]}")")
    fi

    cd "$build"
    # Only dav1d is to be found, and nothing of the system's.
    PKG_CONFIG_LIBDIR="$dav1d_install/lib/pkgconfig" PKG_CONFIG_PATH= \
        "../../../video-src/ffmpeg-$ffmpeg_version/configure" "${options[@]}"

    # configure only warns about a component it does not know, so check what it settled on.
    grep -q '#define FFMPEG_LICENSE "LGPL version 2.1 or later"' config.h || fail "not an LGPL 2.1 build"
    grep -q '#define HAVE_THREADS 1' config.h || fail "built without threads"
    grep -q '#define CONFIG_NETWORK 0' config.h || fail "built with network support"
    grep -q '#define CONFIG_LIBDAV1D 1' config.h || fail "built without dav1d"
    grep -q '#define CONFIG_SWSCALE 1' config.h || fail "built without swscale"
    for name in "${demuxers[@]}"; do
        grep -q "#define CONFIG_$(upper "$name")_DEMUXER 1" config_components.h || fail "demuxer $name is missing"
    done
    for name in "${decoders[@]}"; do
        grep -q "#define CONFIG_$(upper "$name")_DECODER 1" config_components.h || fail "decoder $name is missing"
    done
    for name in "${parsers[@]}"; do
        grep -q "#define CONFIG_$(upper "$name")_PARSER 1" config_components.h || fail "parser $name is missing"
    done
    for name in "${hwaccels[@]}"; do
        grep -q "#define CONFIG_$(upper "$name")_HWACCEL 1" config_components.h || fail "hardware decoder $name is missing"
    done
    # macOS has bash 3.2, where an empty array is unbound under set -u.
    for name in ${bsfs[@]+"${bsfs[@]}"}; do
        grep -q "#define CONFIG_$(upper "$name")_BSF 1" config_components.h || fail "bitstream filter $name is missing"
    done

    make -j"$(getconf _NPROCESSORS_ONLN)"
    make install DESTDIR="$install"
    cd "$root"

    target="$root/Hibiki.Audio.Native/Hibiki.Audio.Video.Native/runtimes/$rid/native"
    mkdir -p "$target"
    rm -f "$target"/*-hbkv* "$target"/*hibiki_video*
    case $rid in
        linux-x64)
            # One real file per library, under the name the others ask for: packages do not keep symbolic links.
            for library in "$install"/hbkv/lib/lib*-hbkv.so; do
                soname="$(readelf -d "$library" | sed -n 's/.*(SONAME).*\[\(.*\)\]/\1/p')"
                [ -n "$soname" ] || fail "$library has no soname"
                cp -L "$library" "$target/$soname"
            done
            for library in "$target"/*-hbkv*; do
                readelf -d "$library" | grep -q 'RUNPATH.*\[\$ORIGIN\]' || fail "$library does not search its own folder"
                readelf -d "$library" | sed -n 's/.*(NEEDED).*\[\(.*\)\]/\1/p' |
                    grep -Ev -- '-hbkv\.so\.|^lib(c|m)\.so\.|^libpthread\.so\.|^ld-linux' &&
                    fail "$library needs the above, which a user may not have"
            done
            ;;
        win-x64)
            cp "$install"/hbkv/bin/*-hbkv-*.dll "$target/"
            for library in "$target"/*.dll; do
                x86_64-w64-mingw32-objdump -p "$library" | sed -n 's/.*DLL Name: //p' |
                    grep -E '^lib(gcc|winpthread|stdc)' &&
                    fail "$library needs the above mingw runtime DLL"
            done
            ;;
        osx-arm64)
            # One real file per library, under the name the others ask for: packages do not keep symbolic links.
            for library in "$install"/hbkv/lib/lib*-hbkv.dylib; do
                name="$(otool -D "$library" | tail -n 1)"
                case $name in
                    @loader_path/*) cp -L "$library" "$target/${name#@loader_path/}" ;;
                    *) fail "$library is named $name" ;;
                esac
            done
            ;;
    esac

    # The wrapper and its tests, with the same compiler.
    native="$root/Hibiki.Audio.Native"
    flags=(-std=gnu11 -O2 -Wall -Wextra -Werror -I "$native/shim")
    ffmpeg=(
        -isystem "$install/hbkv/include" -L"$install/hbkv/lib"
        -lavformat-hbkv -lavcodec-hbkv -lswscale-hbkv -lavutil-hbkv
    )
    fixtures="$native/tests/fixtures/video"
    audio="$native/Hibiki.Audio.FFmpeg.Native/runtimes/$rid/native"
    test="$native/build/video-$rid"
    rm -rf "$test"
    mkdir -p "$test"
    case $rid in
        linux-x64)
            gcc "${flags[@]}" -fPIC -shared -s -fvisibility=hidden "$native/shim/hibiki_video.c" \
                -o "$target/libhibiki_video.so" "${ffmpeg[@]}" '-Wl,-rpath,$ORIGIN'
            gcc "${flags[@]}" "$native/tests/video_smoke.c" -o "$test/video_smoke" \
                -L"$target" -lhibiki_video -lm "-Wl,-rpath,$target" "-Wl,-rpath-link,$target"
            (cd "$test" && ./video_smoke "$fixtures") || fail "the wrapper's test failed"
            if [ -f "$audio/libhibiki_ffmpeg.so" ]; then
                gcc "${flags[@]}" "$native/tests/coexist_smoke.c" -o "$test/coexist_smoke" -ldl
                (cd "$test" && ./coexist_smoke "$audio/libhibiki_ffmpeg.so" "$target/libhibiki_video.so" \
                    "$fixtures/vp9.webm") || fail "the test of both builds in one process failed"
            else
                echo "No audio libraries for $rid (scripts/build-ffmpeg.sh): the test of both builds together is skipped."
            fi
            ;;
        osx-arm64)
            clang "${flags[@]}" -dynamiclib -fvisibility=hidden -Wl,-x -install_name @rpath/libhibiki_video.dylib \
                "$native/shim/hibiki_video.c" "${system_sources[@]}" -o "$target/libhibiki_video.dylib" "${ffmpeg[@]}" \
                "${system_libraries[@]}"
            for library in "$target"/*.dylib; do
                # The first line is the file, the second the library's own name; the rest is what it needs.
                otool -L "$library" | tail -n +3 | awk '{print $1}' |
                    grep -Ev '^(@loader_path/|/usr/lib/|/System/Library/)' &&
                    fail "$library needs the above, which a user may not have"
                # Not grep -q: it stops reading at the match, which pipefail would take for a failure.
                otool -l "$library" | grep 'minos 15\.0' >/dev/null || fail "$library is not built for macOS 15"
            done
            clang "${flags[@]}" "$native/tests/video_smoke.c" -o "$test/video_smoke" \
                -L"$target" -lhibiki_video -lm "-Wl,-rpath,$target"
            (cd "$test" && ./video_smoke "$fixtures") || fail "the wrapper's test failed"
            if [ -f "$audio/libhibiki_ffmpeg.dylib" ]; then
                clang "${flags[@]}" "$native/tests/coexist_smoke.c" -o "$test/coexist_smoke"
                (cd "$test" && ./coexist_smoke "$audio/libhibiki_ffmpeg.dylib" "$target/libhibiki_video.dylib" \
                    "$fixtures/vp9.webm") || fail "the test of both builds in one process failed"
            else
                echo "No audio libraries for $rid (scripts/build-ffmpeg.sh): the test of both builds together is skipped."
            fi
            ;;
        win-x64)
            x86_64-w64-mingw32-gcc "${flags[@]}" -shared -s -static-libgcc "$native/shim/hibiki_video.c" \
                "${system_sources[@]}" -o "$target/hibiki_video.dll" "${ffmpeg[@]}" "${system_libraries[@]}"
            # A Windows without Media Foundation (the N editions) must still load it.
            x86_64-w64-mingw32-objdump -p "$target/hibiki_video.dll" | grep -i 'DLL Name: mf' &&
                fail "hibiki_video.dll needs Media Foundation to load"
            x86_64-w64-mingw32-gcc "${flags[@]}" -static-libgcc "$native/tests/video_smoke.c" \
                -o "$test/video_smoke.exe" "$target/hibiki_video.dll"
            x86_64-w64-mingw32-gcc "${flags[@]}" -static-libgcc "$native/tests/coexist_smoke.c" \
                -o "$test/coexist_smoke.exe"
            cp "$target"/*.dll "$test/"
            if [ -f "$audio/hibiki_ffmpeg.dll" ]; then
                cp "$audio"/*.dll "$test/"
            fi
            if [ -n "${WSL_DISTRO_NAME:-}" ]; then
                (cd "$test" && ./video_smoke.exe "$(wslpath -w "$fixtures")") || fail "the wrapper's test failed"
                if [ -f "$audio/hibiki_ffmpeg.dll" ]; then
                    (cd "$test" && ./coexist_smoke.exe "$(wslpath -w "$test/hibiki_ffmpeg.dll")" \
                        "$(wslpath -w "$test/hibiki_video.dll")" "$(wslpath -w "$fixtures/vp9.webm")") ||
                        fail "the test of both builds in one process failed"
                fi
            else
                echo "Not under WSL: the Windows tests are built in $test but not run."
            fi
            ;;
    esac
    grep -Fq -- "$HOME" "$target"/* && fail "a library in $target contains $HOME"

    # Record the configuration only after the native build and its available checks succeed.
    {
        printf 'FFmpeg version: %s\nSource SHA-256: %s\ndav1d version: %s\ndav1d source SHA-256: %s\n' \
            "$ffmpeg_version" "$ffmpeg_sha256" "$dav1d_version" "$dav1d_sha256"
        printf 'RID: %s\nSOURCE_DATE_EPOCH: %s\n' "$rid" "$SOURCE_DATE_EPOCH"
        printf 'dav1d: meson setup'
        printf ' %q' "${meson_options[@]//$dav1d_install/DAV1D_PREFIX}"
        printf '\n'
        printf 'Configure: ./configure'
        printf ' %q' "${options[@]}"
        printf '\n'
        case $rid in
            linux-x64) gcc --version ;;
            win-x64) x86_64-w64-mingw32-gcc --version ;;
            osx-arm64) printf 'MACOSX_DEPLOYMENT_TARGET=%s\n' "$MACOSX_DEPLOYMENT_TARGET"; clang --version ;;
        esac
        meson --version
    } > "$source/configure-$rid.txt"

    echo "Copied FFmpeg, dav1d and the wrapper to $target"
done

# The wrappers for an FFmpeg of the user's (not for macOS yet).
external=()
for rid in "${targets[@]}"; do
    case $rid in linux-x64 | win-x64) external+=("$rid") ;; esac
done
[ ${#external[@]} -eq 0 ] || "$root/scripts/build-video-external.sh" "${external[@]}"
