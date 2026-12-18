"""Check the native NuGet archives produced by the release pack job."""
import hashlib
import sys
from pathlib import Path
from xml.etree import ElementTree
from zipfile import ZipFile

root = Path(__file__).resolve().parent.parent
packages = Path(sys.argv[1])
for component in ("FFmpeg", "Miniaudio", "Stretch", "Video"):
    name = f"Hibiki.Audio.{component}.Native"
    project = root / "Hibiki.Audio.Native" / name
    version = (project / "version.txt").read_text().strip()
    assets = ElementTree.parse(project / f"{name}.csproj").find(".//NativeAsset")
    expected = {asset.strip() for asset in assets.attrib["Include"].split(";")}
    with ZipFile(packages / f"{name}.{version}.nupkg") as package:
        files = set(package.namelist())
        if {file for file in files if file.startswith("runtimes/")} != expected:
            raise SystemExit(f"{name}: native asset paths do not match the project")
        required = {"LICENSE.txt", "NOTICE", "README.md", "LICENSING.md",
                    "THIRD-PARTY-NOTICES.md", "lib/net10.0/_._"}
        if component in ("FFmpeg", "Video"):
            records = [f"source/configure-{rid}.txt"
                       for rid in ("win-x64", "linux-x64", "osx-arm64")]
            required.update(records)
        if component == "FFmpeg":
            required |= {"licenses/FFmpeg/COPYING.LGPLv2.1", "source/ffmpeg-9.0.3.tar.xz",
                         "source/scripts/build-ffmpeg.sh",
                         "source/Hibiki.Audio.Native/shim/hibiki_ffmpeg.c",
                         "source/Hibiki.Audio.Native/shim/hibiki_ffmpeg.h",
                         "source/Hibiki.Audio.Native/tests/ffmpeg_smoke.c"}
        elif component == "Video":
            required |= {"licenses/FFmpeg/COPYING.LGPLv2.1", "licenses/dav1d/COPYING.dav1d",
                         "source/ffmpeg-9.0.3.tar.xz", "source/dav1d-1.5.5.tar.xz",
                         "source/scripts/build-ffmpeg-video.sh",
                         "source/scripts/build-video-external.sh",
                         "source/Hibiki.Audio.Native/shim/hibiki_video.c",
                         "source/Hibiki.Audio.Native/shim/hibiki_video.h",
                         "source/Hibiki.Audio.Native/shim/hbk_system.h",
                         "source/Hibiki.Audio.Native/shim/hbk_system_mf.c",
                         "source/Hibiki.Audio.Native/shim/hbk_system_vt.c",
                         "source/Hibiki.Audio.Native/tests/video_smoke.c",
                         "source/Hibiki.Audio.Native/tests/coexist_smoke.c",
                         "source/Hibiki.Audio.Native/tests/fixtures/video/make-fixtures.sh"}
        elif component == "Miniaudio":
            required.add("licenses/miniaudio/LICENSE.txt")
        else:
            required |= {"licenses/signalsmith-stretch/LICENSE.txt",
                         "licenses/signalsmith-linear/LICENSE.txt"}
        if missing := required - files:
            raise SystemExit(f"{name}: missing {sorted(missing)}")
        if any(file.startswith("lib/") and file.endswith(".dll") for file in files):
            raise SystemExit(f"{name}: unexpected managed assembly")
        if component in ("FFmpeg", "Video"):
            archives = [("Source SHA-256", "source/ffmpeg-9.0.3.tar.xz")]
            if component == "Video":
                archives.append(("dav1d source SHA-256", "source/dav1d-1.5.5.tar.xz"))
            for label, archive in archives:
                digest = hashlib.sha256(package.read(archive)).hexdigest()
                for record in records:
                    if f"{label}: {digest}" not in package.read(record).decode():
                        raise SystemExit(f"{name}: archive does not match {record}")
        print(f"Verified {name}: {len(expected)} native assets and corresponding notices/source")
