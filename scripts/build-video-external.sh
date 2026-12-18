#!/usr/bin/env bash
# Builds hibiki_video's wrappers for an FFmpeg of the user's, one for each major version it accepts (6.1, 7, 8 and 9):
# shim/hibiki_video.c with HBK_VD_EXTERNAL, linked to the ordinary library names (libavcodec.so.60, avcodec-60.dll and
# so on), which the system, or a folder the application names, provides when it runs. For each version a small FFmpeg is
# built from source for its headers, its library names and the tests. **That FFmpeg has H.264 and HEVC decoders and is
# never packaged**: it stays in HIBIKI_FFMPEG_WORK and Hibiki.Audio.Native/build.
#
#   scripts/build-video-external.sh [linux-x64] [win-x64]      both when none is named
#
# On Linux, WSL included, it builds linux-x64 and, cross-compiling with mingw-w64, win-x64 (those tests run only under
# WSL). macOS has none yet. Needs what build-ffmpeg-video.sh needs, apart from meson and ninja.
set -euo pipefail

# Each line's newest patch release, and the archive's SHA-256, taken from downloads whose signatures by FFmpeg's release
# key (FCF9 86EA 15E6 E293 A564  4F10 B432 2F04 D676 58D8) were checked. A wrapper built against the first minor version
# of a line works with the later ones, which only add to the structures; 7 is built against 7.0 for that reason.
versions=(
    "6.1.7 60 bda602e66efa78163a8c6d3280b984f75e680d6fe4d521761fa8d72c816e2e08"
    "7.0.3 61 bbb18f3cc5c1c34b21cf176c0168c4d9aa97697542a97f60d491a58a814dea65"
    "8.0.4 62 4ac09a40b68b0d5328c195b264ed92021d821bfc26dfba80c3be25c47aec2e3a"
    "9.0.3 63 ca9648b3add91f598ae8fecdddc18d8e58adc210efff22fd14a3ed39664aa7da"
)

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="${HIBIKI_FFMPEG_WORK:-$HOME/.cache/hibiki-ffmpeg}"
native="$root/Hibiki.Audio.Native"
fixtures="$native/tests/fixtures/video"
flags=(-std=gnu11 -O2 -Wall -Wextra -Werror -I "$native/shim")

fail() {
    echo "build-video-external: $*" >&2
    exit 1
}

[ "$(uname -s)-$(uname -m)" = Linux-x86_64 ] || fail "these are built on x86-64 Linux"
targets=("$@")
[ ${#targets[@]} -gt 0 ] || targets=(linux-x64 win-x64)
mkdir -p "$work/download"

for rid in "${targets[@]}"; do
    case $rid in linux-x64 | win-x64) ;; *) fail "unknown target $rid (linux-x64 or win-x64)" ;; esac
    target="$native/Hibiki.Audio.Video.Native/runtimes/$rid/native"
    mkdir -p "$target"

    for line in "${versions[@]}"; do
        read -r version major sha256 <<<"$line"
        archive="$work/download/ffmpeg-$version.tar.xz"
        if [ ! -f "$archive" ]; then
            curl -fsSL --proto '=https' -o "$archive.part" "https://ffmpeg.org/releases/ffmpeg-$version.tar.xz"
            mv "$archive.part" "$archive"
        fi
        [ "$(sha256sum "$archive" | cut -d' ' -f1)" = "$sha256" ] || fail "checksum mismatch, delete $archive and look into why"

        # The stand-in FFmpeg, kept between runs: it changes only with its version.
        install="$work/video-external/$rid/$version"
        if [ ! -f "$install/done" ]; then
            rm -rf "$install" "$work/video-external/src/$rid-$version"
            mkdir -p "$work/video-external/src/$rid-$version"
            tar -xf "$archive" -C "$work/video-external/src/$rid-$version"
            options=(
                --prefix=/hbkx --enable-shared --disable-static --disable-programs --disable-doc
                --disable-debug --disable-autodetect --disable-everything --disable-network --disable-avdevice
                --disable-avfilter --disable-swresample --enable-swscale --enable-protocol=file
                --enable-demuxer=matroska,mov,ogg,concat --enable-decoder=h264,hevc,vp9 --enable-parser=h264,hevc,vp9
            )
            case $rid in
                linux-x64) options+=(--enable-pthreads) ;;
                win-x64) options+=(--arch=x86_64 --target-os=mingw32 --cross-prefix=x86_64-w64-mingw32- --enable-w32threads --extra-ldflags=-static-libgcc) ;;
            esac
            (
                cd "$work/video-external/src/$rid-$version/ffmpeg-$version"
                ./configure "${options[@]}"
                make -j"$(getconf _NPROCESSORS_ONLN)"
                make install DESTDIR="$install"
            )
            touch "$install/done"
        fi

        # The stand-in under the names asked for, as a folder of a user's would have it; and the tests with it.
        test="$native/build/video-external-$rid/$major"
        rm -rf "$test"
        mkdir -p "$test"

        case $rid in
            linux-x64)
                wrapper="$target/libhibiki_video_av$major.so"
                gcc "${flags[@]}" -DHBK_VD_EXTERNAL -fPIC -shared -s -fvisibility=hidden "$native/shim/hibiki_video.c" \
                    -o "$wrapper" -isystem "$install/hbkx/include" -L"$install/hbkx/lib" \
                    -lavformat -lavcodec -lswscale -lavutil
                readelf -d "$wrapper" | grep -q "NEEDED.*\[libavcodec\.so\.$major\]" || fail "$wrapper does not ask for FFmpeg $major"
                readelf -d "$wrapper" | grep -qE 'R(UN)?PATH' && fail "$wrapper has a search path of its own"
                for library in "$install"/hbkx/lib/lib*.so; do
                    soname="$(readelf -d "$library" | sed -n 's/.*(SONAME).*\[\(.*\)\]/\1/p')"
                    cp -L "$library" "$test/$soname"
                done
                gcc "${flags[@]}" "$native/tests/video_smoke.c" -o "$test/video_smoke" "$wrapper" -lm \
                    "-Wl,-rpath,$target" "-Wl,-rpath-link,$test"
                (cd "$test" && LD_LIBRARY_PATH="$test" ./video_smoke "$fixtures" external) ||
                    fail "the test with FFmpeg $version failed"
                audio="$native/Hibiki.Audio.FFmpeg.Native/runtimes/$rid/native/libhibiki_ffmpeg.so"
                bundled="$target/libhibiki_video.so"
                if [ -f "$audio" ] && [ -f "$bundled" ]; then
                    gcc "${flags[@]}" "$native/tests/coexist_smoke.c" -o "$test/coexist_smoke" -ldl
                    (cd "$test" && LD_LIBRARY_PATH="$test" ./coexist_smoke "$audio" "$bundled" "$fixtures/vp9.webm" \
                        "$wrapper" "$fixtures/h264-bframes.mp4") || fail "the builds together failed with FFmpeg $version"
                else
                    echo "No bundled libraries for $rid: the test of all builds together is skipped."
                fi
                ;;
            win-x64)
                wrapper="$target/hibiki_video_av$major.dll"
                x86_64-w64-mingw32-gcc "${flags[@]}" -DHBK_VD_EXTERNAL -shared -s -static-libgcc \
                    "$native/shim/hibiki_video.c" -o "$wrapper" -isystem "$install/hbkx/include" -L"$install/hbkx/lib" \
                    -lavformat -lavcodec -lswscale -lavutil
                x86_64-w64-mingw32-objdump -p "$wrapper" | grep "DLL Name: avcodec-$major.dll" >/dev/null ||
                    fail "$wrapper does not ask for FFmpeg $major"
                x86_64-w64-mingw32-objdump -p "$wrapper" | grep -E 'DLL Name: (lib(gcc|winpthread|stdc)|mf)' &&
                    fail "$wrapper needs the above"
                cp "$install"/hbkx/bin/*.dll "$wrapper" "$test/"
                x86_64-w64-mingw32-gcc "${flags[@]}" -static-libgcc "$native/tests/video_smoke.c" \
                    -o "$test/video_smoke.exe" "$wrapper"
                x86_64-w64-mingw32-gcc "${flags[@]}" -static-libgcc "$native/tests/coexist_smoke.c" \
                    -o "$test/coexist_smoke.exe"
                if [ -n "${WSL_DISTRO_NAME:-}" ]; then
                    (cd "$test" && ./video_smoke.exe "$(wslpath -w "$fixtures")" external) ||
                        fail "the test with FFmpeg $version failed"
                    audio="$native/Hibiki.Audio.FFmpeg.Native/runtimes/$rid/native"
                    bundled="$target/hibiki_video.dll"
                    if [ -f "$audio/hibiki_ffmpeg.dll" ] && [ -f "$bundled" ]; then
                        cp "$audio"/*.dll "$target"/*-hbkv-*.dll "$bundled" "$test/"
                        (cd "$test" && ./coexist_smoke.exe "$(wslpath -w "$test/hibiki_ffmpeg.dll")" \
                            "$(wslpath -w "$test/hibiki_video.dll")" "$(wslpath -w "$fixtures/vp9.webm")" \
                            "$(wslpath -w "$test/hibiki_video_av$major.dll")" "$(wslpath -w "$fixtures/h264-bframes.mp4")") ||
                            fail "the builds together failed with FFmpeg $version"
                    fi
                else
                    echo "Not under WSL: the Windows tests are built in $test but not run."
                fi
                ;;
        esac
        grep -Fq -- "$HOME" "$wrapper" && fail "$wrapper contains $HOME"
        echo "build-video-external: FFmpeg $version -> $wrapper"
    done
done
