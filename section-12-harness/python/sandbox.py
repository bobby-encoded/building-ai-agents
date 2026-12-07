from __future__ import annotations

import os
import subprocess
import sys
import tempfile

PYTHON = os.environ.get("SANDBOX_PYTHON") or sys.executable
TIME_LIMIT = 2
OUTPUT_LIMIT = 500


def run_bare(code: str) -> str:
    try:
        done = subprocess.run([PYTHON, "-c", code], capture_output=True, text=True)
    except FileNotFoundError:
        return "the sandbox isn't available here (no Python to run the code)"
    return (done.stdout + done.stderr).strip()[:OUTPUT_LIMIT]


def run_sandboxed(code: str) -> str:
    env = {"SYSTEMROOT": os.environ["SYSTEMROOT"]} if "SYSTEMROOT" in os.environ else {}
    with tempfile.TemporaryDirectory() as folder:
        try:
            done = subprocess.run([PYTHON, "-I", "-c", code], capture_output=True, text=True,
                                  env=env, cwd=folder, timeout=TIME_LIMIT)
        except subprocess.TimeoutExpired:
            return f"stopped: ran longer than {TIME_LIMIT} s"
        except FileNotFoundError:
            return "the sandbox isn't available here (no Python to run the code)"
    return (done.stdout + done.stderr).strip()[:OUTPUT_LIMIT]
