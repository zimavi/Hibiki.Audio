#!/usr/bin/env bash
# Makes the clips tests/video_smoke.c reads. Needs an ffmpeg with libvpx, libaom, libtheora and an AAC encoder; the
# output is committed, so this only has to run to change the fixtures. Run it in this folder.
#
# Every clip is 96x64 at 10 pictures a second for one second: red for the first half, blue for the second. A single
# keyframe in the first picture, so that a seek has to decode on from it.
set -euo pipefail

# A white square runs along the top edge so that every picture differs from the one before: an encoder given identical
# pictures (Theora does) stores empty ones, which makes for a clip with fewer pictures than seconds.
source='color=c=red:s=96x64:r=10:d=0.5[a];color=c=blue:s=96x64:r=10:d=0.5[b];color=c=white:s=8x8:r=10:d=1[q];'
source+='[a][b]concat=n=2:v=1:a=0[bg];[bg][q]overlay=x=mod(n*8\,80):y=0'
# The colours are converted with BT.709 and tagged so.
tv='scale=out_color_matrix=bt709:out_range=tv,format=yuv420p'
tags=(-colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv)
tone=(-f lavfi -i 'sine=frequency=440:duration=1')

run() { ffmpeg -hide_banner -loglevel error -y "$@"; }

run -filter_complex "$source,$tv" "${tags[@]}" -c:v libvpx -b:v 300k -g 100 -an vp8.webm
run -filter_complex "$source,$tv" "${tags[@]}" -c:v libvpx-vp9 -b:v 300k -g 100 -an vp9.webm
run -filter_complex "$source,$tv" "${tags[@]}" -c:v libaom-av1 -cpu-used 8 -b:v 300k -g 100 -an av1.mkv
# Theora cannot say which matrix it uses; players take BT.601 for a picture this small, so it is made so.
run -filter_complex "$source,scale=out_color_matrix=bt601:out_range=tv,format=yuv420p" -c:v libtheora -q:v 8 -g 100 -an theora.ogv

# VP9 and AAC in an MP4, the index first, for the test that reads it as a one-way stream.
run "${tone[@]}" -filter_complex "$source,$tv[v]" -map '[v]' -map 0:a "${tags[@]}" -c:v libvpx-vp9 -b:v 300k -g 100 \
    -c:a aac -shortest -movflags +faststart vp9-audio.mp4

# H.264, which this build has no decoder for: what a music video from most places is.
run -filter_complex "$source,$tv" "${tags[@]}" -c:v libx264 -g 100 -an h264.mp4

# H.264 and HEVC with B-frames, for the system's decoders: 320x180, as they have a smallest size and 180 lines are not a
# whole number of their blocks, so the picture has to be cut out of a larger one.
system='color=c=red:s=320x180:r=10:d=0.5[a];color=c=blue:s=320x180:r=10:d=0.5[b];color=c=white:s=16x16:r=10:d=1[q];'
system+='[a][b]concat=n=2:v=1:a=0[bg];[bg][q]overlay=x=mod(n*16\,304):y=0'
run -filter_complex "$system,$tv" "${tags[@]}" -c:v libx264 -g 100 -bf 2 -x264-params b-adapt=0 -an h264-bframes.mp4
run -filter_complex "$system,$tv" "${tags[@]}" -c:v libx265 -x265-params keyint=100:bframes=2:b-adapt=0:log-level=error \
    -tag:v hvc1 -an hevc.mp4

# 10 bit H.264, which the system's decoder must never be given.
run -filter_complex "$system,format=yuv420p10le" -c:v libx264 -g 100 -an h264-10bit.mp4

# 720 lines, made in BT.709 but not tagged: that is what the decoder has to guess.
run -filter_complex "color=c=red:s=1280x720:r=5:d=0.4,$tv,setparams=colorspace=unknown:color_primaries=unknown:color_trc=unknown" \
    -c:v libvpx-vp9 -b:v 200k -g 100 -an vp9-hd.webm

# The same in H.264 and HEVC: for the hardware tests of a user's FFmpeg.
run -filter_complex "color=c=red:s=1280x720:r=5:d=0.4,$tv" "${tags[@]}" -c:v libx264 -g 100 -an h264-hd.mp4
run -filter_complex "color=c=red:s=1280x720:r=5:d=0.4,$tv" "${tags[@]}" -c:v libx265 -x265-params keyint=100:log-level=error \
    -tag:v hvc1 -an hevc-hd.mp4

# Sound and a cover picture, no video.
run -f lavfi -i 'color=c=red:s=96x64:d=0.1' -frames:v 1 -y cover.png
run "${tone[@]}" -i cover.png -map 0:a -map 1:v -c:a aac -c:v png -disposition:v attached_pic cover-art.m4a
rm -f cover.png

# Six seconds, red for three and blue for three, a keyframe every three seconds: for the managed tests that follow a clock
# through jumps.
long='color=c=red:s=96x64:r=10:d=3[a];color=c=blue:s=96x64:r=10:d=3[b];color=c=white:s=8x8:r=10:d=6[q];'
long+='[a][b]concat=n=2:v=1:a=0[bg];[bg][q]overlay=x=mod(n*8\,80):y=0'
run -filter_complex "$long,$tv" "${tags[@]}" -c:v libvpx-vp9 -b:v 300k -g 30 -an vp9-long.webm

# The same, in AV1: for the hardware tests, which the small clips may be too small for.
run -filter_complex "color=c=red:s=1280x720:r=5:d=0.4,$tv,setparams=colorspace=unknown:color_primaries=unknown:color_trc=unknown" \
    -c:v libaom-av1 -cpu-used 8 -b:v 200k -g 100 -an av1-hd.mkv
