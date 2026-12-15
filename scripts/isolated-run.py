#!/usr/bin/env python3
"""Run a command with deterministic filesystem and external-network isolation.

Uses bubblewrap (`bwrap`) to create a mount/network namespace where:
- the real home directory is replaced by a read-only view exposing only the pinned
  toolchains and the PiSharp repository (the repository is mounted read-only);
- `/tmp` is a fresh writable tmpfs (synthetic HOME/TMPDIR/DOTNET_CLI_HOME live there);
- external networking is impossible because the command runs in a new network
  namespace; loopback is brought up inside that namespace so localhost stub
  servers work (the server is started by the test process in the same namespace);
- all inherited real-user credential environment variables are dropped and only
  minimal synthetic environment values are passed to the child.

If bubblewrap or unprivileged user/network namespaces are unavailable the wrapper
fails loudly instead of silently falling back to temporary directories/PI_OFFLINE.
"""
from __future__ import annotations

import fcntl
import os
import shutil
import socket
import struct
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def bring_loopback_up() -> None:
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        request = struct.pack("16sH14s", b"lo", 0, b"\0" * 14)
        reply = fcntl.ioctl(sock.fileno(), 0x8913, request)  # SIOCGIFFLAGS
        flags = struct.unpack("16sH14s", reply)[1]
        if not flags & 1:
            fcntl.ioctl(
                sock.fileno(),
                0x8914,  # SIOCSIFFLAGS
                struct.pack("16sH14s", b"lo", flags | 1, b"\0" * 14),
            )
    finally:
        sock.close()


def inner_main(argv: list[str]) -> int:
    if not argv:
        print("isolated-run: missing command", file=sys.stderr)
        return 2
    bring_loopback_up()
    os.execvp(argv[0], argv)
    return 127  # pragma: no cover


def build_bwrap_command(command: list[str]) -> list[str]:
    if shutil.which("bwrap") is None:
        raise SystemExit("isolated-run FAILED: bubblewrap (bwrap) is required for deterministic isolation")
    home = Path.home()
    cmd = [
        "bwrap",
        "--die-with-parent",
        "--unshare-user", "--uid", "0", "--gid", "0",
        "--cap-add", "CAP_NET_ADMIN",
        "--unshare-net", "--unshare-pid", "--unshare-ipc", "--unshare-uts", "--unshare-cgroup",
        "--ro-bind", "/", "/",
        "--dev", "/dev",
        "--proc", "/proc",
        "--tmpfs", str(home),
    ]
    for rel in (".dotnet", ".nuget", ".config/nvm"):
        path = home / rel
        if path.exists():
            cmd += ["--ro-bind", str(path), str(path)]
    # Only the repository is exposed under its real path, read-only. The ignored
    # .verify package-cache directory is writable for harness setup.
    (ROOT / ".verify").mkdir(parents=True, exist_ok=True)
    cmd += ["--ro-bind", str(ROOT), str(ROOT), "--bind", str(ROOT / ".verify"), str(ROOT / ".verify")]
    cmd += [
        "--tmpfs", "/tmp",
        "--dir", "/tmp/home",
        "--dir", "/tmp/dotnet-home",
        "--dir", "/tmp/nuget",
        "--dir", "/tmp/tmp",
        "--dir", "/tmp/xdg-cache",
        "--dir", "/tmp/xdg-config",
        "--dir", "/tmp/xdg-data",
        "--chdir", os.getcwd(),
        sys.executable, str(Path(__file__).resolve()), "--inner", "--", *command,
    ]
    return cmd


def outer_main(argv: list[str]) -> int:
    if not argv:
        print("usage: scripts/isolated-run.py -- <command> [args...]", file=sys.stderr)
        return 2
    cmd = build_bwrap_command(argv)
    path_dirs = [str(ROOT / "tools" / "bin")]
    path_dirs.extend(os.environ.get("PATH", "/usr/local/bin:/usr/bin:/bin").split(os.pathsep))
    env = {
        "PATH": os.pathsep.join(dict.fromkeys(path_dirs)),
        "HOME": "/tmp/home",
        "TMPDIR": "/tmp/tmp",
        "TMP": "/tmp/tmp",
        "TEMP": "/tmp/tmp",
        "XDG_CACHE_HOME": "/tmp/xdg-cache",
        "XDG_CONFIG_HOME": "/tmp/xdg-config",
        "XDG_DATA_HOME": "/tmp/xdg-data",
        "DOTNET_CLI_HOME": "/tmp/dotnet-home",
        "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "NUGET_PACKAGES": "/tmp/nuget",
        "PYTHONDONTWRITEBYTECODE": "1",
        "PI_CONFORMANCE_TMP_ROOT": "/tmp",
        "PI_SANDBOX": "1",
        "LANG": "C.UTF-8",
        "LC_ALL": "C.UTF-8",
        "TZ": "UTC",
    }
    proc = subprocess.run(cmd, env=env)
    return proc.returncode


def main(argv: list[str]) -> int:
    if "--inner" in argv:
        idx = argv.index("--inner")
        inner_argv = argv[idx + 1:]
        if inner_argv[:1] == ["--"]:
            inner_argv = inner_argv[1:]
        return inner_main(inner_argv)
    cmd = argv
    if cmd[:1] == ["--"]:
        cmd = cmd[1:]
    return outer_main(cmd)


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
