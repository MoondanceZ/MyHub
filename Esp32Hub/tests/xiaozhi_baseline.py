"""Check edited translation units against the same S3 SDK without the PC feature."""
from pathlib import Path
import json
import subprocess
import tempfile

build = Path(__file__).resolve().parents[1] / "xiaozhi" / "build"
wanted = {"application.cc", "audio_service.cc", "device_state_machine.cc",
          "esp32-s3-touch-amoled-2.16.cc", "pc_input.cc"}
with tempfile.TemporaryDirectory() as scratch:
    preamble = Path(scratch) / "standalone.h"
    preamble.write_text('#include "sdkconfig.h"\n#undef CONFIG_LOCAL_PCM_CAPTURE\n', encoding="ascii")
    for row in json.loads((build/"compile_commands.json").read_text(encoding="utf-8")):
        name = Path(row["file"]).name
        if name not in wanted or "\\main\\" not in str(Path(row["file"])):
            continue
        args = row["command"].rsplit(" -o ", 1)[0].replace("2.16-s3voice", "2.16")
        args += f' -include "{preamble}" -fsyntax-only "{row["file"]}"'
        subprocess.run(args, cwd=row["directory"], check=True)
        wanted.remove(name)
        print("PASS PC mode disabled", name, flush=True)
if wanted:
    raise RuntimeError(wanted)
