"""Makes the audio files the format tests decode. Run once; the results are committed.

    python make-fixtures.py

Needs ffmpeg on PATH with libmp3lame, libvorbis and libopus, and mpcenc (musepack-tools) on PATH or in WSL. The signal is 3 s (a seek past the first second is a real one): on the left a sweep from 200 Hz to
4 kHz, so that every position sounds different and a seek that misses shows; on the right a 1 kHz tone, so that swapped
channels show. FormatTests.cs computes the same signal.
"""
import math
import os
import shutil
import struct
import subprocess
import tempfile
import wave

RATE = 44100
SECONDS = 3

FFMPEG_FILES = {
    "tone.aiff": ["-c:a", "pcm_s16be"],
    "tone.flac": ["-c:a", "flac"],
    "tone-alac.m4a": ["-c:a", "alac"],
    "tone.wv": ["-c:a", "wavpack"],
    "tone.tta": ["-c:a", "tta"],
    "tone.mp3": ["-c:a", "libmp3lame", "-b:a", "192k"],
    # Silent, then the tone, at a variable bit rate and with no header to say how long: guessing from the start goes wrong.
    "tone-vbr.mp3": ["-af", "volume=0:enable='lt(t,1.5)'", "-c:a", "libmp3lame", "-q:a", "2", "-write_xing", "0"],
    "tone.m4a": ["-c:a", "aac", "-b:a", "160k"],
    "tone.aac": ["-c:a", "aac", "-b:a", "160k", "-f", "adts"],
    "tone.ogg": ["-c:a", "libvorbis", "-q:a", "5"],
    "tone.opus": ["-c:a", "libopus", "-b:a", "160k"],
    "tone.wma": ["-c:a", "wmav2", "-b:a", "192k"],
}


def sample(frame, channel):
    t = frame / RATE
    if channel == 0:
        value = 0.5 * math.sin(2 * math.pi * (200 * t + 3800 / (2 * SECONDS) * t * t))
    else:
        value = 0.25 * math.sin(2 * math.pi * 1000 * t)
    return math.floor(value * 32767 + 0.5)


def main():
    folder = os.path.dirname(os.path.abspath(__file__))
    with tempfile.TemporaryDirectory() as work:
        source = os.path.join(work, "source.wav")
        with wave.open(source, "wb") as out:
            out.setnchannels(2)
            out.setsampwidth(2)
            out.setframerate(RATE)
            out.writeframes(b"".join(
                struct.pack("<hh", sample(i, 0), sample(i, 1)) for i in range(round(RATE * SECONDS))))

        for name, options in FFMPEG_FILES.items():
            subprocess.run(
                ["ffmpeg", "-v", "error", "-y", "-i", source, "-map_metadata", "-1", "-fflags", "+bitexact",
                 "-flags:a", "+bitexact", *options, os.path.join(folder, name)],
                check=True)
            print(name, os.path.getsize(os.path.join(folder, name)), "bytes")

        # Relative names in the working folder, which WSL sees as its own.
        mpcenc = ["mpcenc"] if shutil.which("mpcenc") else ["wsl", "mpcenc"]
        subprocess.run([*mpcenc, "--silent", "--overwrite", "source.wav", "tone.mpc"], cwd=work, check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        shutil.copyfile(os.path.join(work, "tone.mpc"), os.path.join(folder, "tone.mpc"))
        print("tone.mpc", os.path.getsize(os.path.join(folder, "tone.mpc")), "bytes")


if __name__ == "__main__":
    main()
