"""Verify the custom image before copying it to the user's firmware directory."""
from hashlib import sha256
import json
from pathlib import Path
import shutil
import sys
from zipfile import ZipFile

root = Path(__file__).resolve().parents[1]
src = root / "xiaozhi"
build = src / "build"
out = Path(sys.argv[1])
desc = json.loads((build / "project_description.json").read_text(encoding="utf-8"))
flash = json.loads((build / "flasher_args.json").read_text(encoding="utf-8"))
cfg = (build / "config" / "sdkconfig.h").read_text(encoding="utf-8")
merged = (build / "merged-binary.bin").read_bytes()
app = (build / "xiaozhi.bin").read_bytes()

def check(ok, reason):
    if not ok:
        raise SystemExit(reason)

check(desc["target"] == "esp32s3", "Unexpected SoC")
for key in ("BOARD_TYPE_WAVESHARE_ESP32_S3_TOUCH_AMOLED_2_16", "LOCAL_PCM_CAPTURE",
            "ESPTOOLPY_FLASHSIZE_16MB", "USE_AFE_WAKE_WORD", "LV_USE_CANVAS"):
    check(f"#define CONFIG_{key} 1" in cfg, f"Missing firmware flag {key}")

for marker in (b"esp32-s3-touch-amoled-2.16-s3voice", b"pc_voice", b"session-accepted",
               b"deskhub-ai-v1", b"deskhub-ai-v2", b"asr-start", b"asr-stop", b"local_input"):
    check(marker in app, f"Missing {marker!r} from application")
check(len(app) <= 0x3f0000 and len(merged) <= 0x1000000, "Partition overflow")
check(flash["app"]["offset"] == "0x20000" and flash["assets"]["offset"] == "0x800000",
      "Unexpected partition layout")
for offset, part in flash["flash_files"].items():
    start = int(offset, 16)
    data = (build / part).read_bytes()
    check(merged[start:start+len(data)] == data, f"Wrong or stale {part}")
    print(f"OK {offset} {part} ({len(data):,} bytes)")

print(f"App partition remaining: {0x3f0000-len(app):,} bytes")
version = desc["project_version"]
archive = src / "releases" / f"v{version}_waveshare-esp32-s3-touch-amoled-2.16-s3voice.zip"
with ZipFile(archive) as z:
    check(z.read("merged-binary.bin") == merged, "Release ZIP mismatch")

out.mkdir(parents=True, exist_ok=True)
for path in (build / "merged-binary.bin", archive, root / "XiaoZhi-S3Voice.md",
             root / "tools" / "OFL-NotoSansSC.txt", src / "LICENSE"):
    shutil.copyfile(path, out / path.name)
# The overlay includes the shared headers outside the XiaoZhi Git checkout.
sources = out / f"source-changes-v{version}.zip"
board = src / "main/boards/waveshare/esp32-s3-touch-amoled-2.16"
with ZipFile(sources, "w", compression=8) as z:
    for file in ["XiaoZhi-S3Voice.md", "build-xiaozhi.ps1", "tools/export-xiaozhi.py",
                 "tools/OFL-NotoSansSC.txt", "S3Voice/VoiceProtocol.h", "S3Voice/WaveFont.h",
                 "S3Voice/AiSync.h", "S3Voice/AiPanel.h", "S3Voice/AiFont.h", "tools/make-ai-font.cjs",
                 "S3Voice/PanelRim.h", "S3Voice/AiIcons.h", "tools/make-ai-icons.cjs",
                 "S3Voice/WavePanel.h", "xiaozhi/LICENSE", "xiaozhi/main/application.cc",
                 "xiaozhi/main/CMakeLists.txt", "xiaozhi/main/Kconfig.projbuild",
                 "xiaozhi/main/device_state.h", "xiaozhi/main/device_state_machine.cc",
                 "xiaozhi/main/audio/audio_service.h", "xiaozhi/main/audio/audio_service.cc"]:
        z.write(root / file, file)
    for folder in (board, root / "tests", root / "tests/host"):
        for path in folder.iterdir():
            if path.is_file() and path.suffix in (".cc", ".h", ".json", ".md", ".cs", ".csproj",
                                                  ".cmd", ".py", ".cpp"):
                z.write(path, path.relative_to(root))
    z.writestr("SOURCE.txt", f"Overlay for https://github.com/78/xiaozhi-esp32 tag v{version}. "
               "Extract beside the xiaozhi checkout, preserving the S3Voice sibling folder. "
               "See XiaoZhi-S3Voice.md. This archive contains source changes only.")
lines = [sha256((out / filename).read_bytes()).hexdigest() + "  " + filename
         for filename in ("merged-binary.bin", archive.name, sources.name)]
(out / "SHA256SUMS.txt").write_text("\n".join(lines) + "\n", encoding="ascii")
print(*lines, sep="\n")
