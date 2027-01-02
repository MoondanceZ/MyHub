"""Run upstream's unmodified host suite on Windows, using Git Bash and MSVC."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

if __name__ == "__main__" and sys.argv[1:2] == ["--compile"]:
    # The Ogg regression test uses CXX with Unix compiler flags.
    args = sys.argv[2:]
    pos = args.index("-o")
    cmd = [str(Path(__file__).with_suffix(".cmd")), "/nologo", "/EHsc", "/std:c++20", "/utf-8",
           "/Fe:" + args[pos + 1] + ".exe"]
    cmd.extend(x for x in args[:pos] if not x.startswith("-std="))
    raise SystemExit(subprocess.call(cmd))

if __name__ == "__main__":
    root = Path(__file__).resolve().parents[1] / "xiaozhi"
    os.chdir(root)
    # Restoring a patched os.environ via _wputenv drops empty values on Windows.
    # Explicitly pass the complete environment block to Git's test subprocesses.
    original_popen = subprocess.Popen
    class WindowsPopen(original_popen):
        def __init__(self, args, *rest, **kw):
            if isinstance(args, list) and args[0] in ("git", "bash"):
                env = dict(kw.get("env") or os.environ)
                for i in range(int(env.get("GIT_CONFIG_COUNT", 0))):
                    env.setdefault(f"GIT_CONFIG_VALUE_{i}", "")
                kw["env"] = env
            super().__init__(args, *rest, **kw)
    subprocess.Popen = WindowsPopen
    os.environ["CXX"] = f'"{Path(sys.executable).as_posix()}" "{Path(__file__).resolve().as_posix()}" --compile'
    old_cleanup = tempfile.TemporaryDirectory.cleanup
    def cleanup(directory):
        # On Windows a process cannot delete its current working directory.
        if Path.cwd().is_relative_to(Path(directory.name)):
            os.chdir(root)
        old_cleanup(directory)
    tempfile.TemporaryDirectory.cleanup = cleanup
    suite = unittest.defaultTestLoader.discover("scripts/tests")
    raise SystemExit(not unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful())
