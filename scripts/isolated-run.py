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


def _host_submounts_under(prefix: str) -> list[str]:
    result = []
    try:
        lines = Path("/proc/self/mountinfo").read_text(encoding="utf-8").splitlines()
    except OSError:
        return result
    prefix_slash = prefix.rstrip("/") + "/"
    for line in lines:
        parts = line.split()
        if len(parts) < 5:
            continue
        mp = parts[4].replace("\\040", " ")
        if mp.startswith(prefix_slash):
            result.append(mp)
    return sorted(result)


# Explicit mount allowlist.  Nothing is mounted from the host root tree
# unless it appears here; in particular /run, /var/run, /root, /home (other
# than the pinned toolchain subpaths and the repository) and host service
# sockets are never exposed inside the sandbox.
SYSTEM_RO_DIRS = ("/usr",)
SYSTEM_RO_ETC = (
    "alternatives", "ssl", "ca-certificates", "ld.so.cache", "ld.so.conf",
    "ld.so.conf.d", "passwd", "group", "nsswitch.conf", "hosts", "hostname",
    "resolv.conf", "localtime", "timezone", "protocols", "services",
    "mime.types", "dotnet", "gitconfig",
)
ROOT_SYMLINKS = (
    ("/bin", "usr/bin"),
    ("/sbin", "usr/sbin"),
    ("/lib", "usr/lib"),
    ("/lib64", "usr/lib64"),
)
HOME_TOOLCHAINS = (".dotnet", ".nuget", ".config/nvm")


def build_bwrap_command(command: list[str]) -> list[str]:
    if shutil.which("bwrap") is None:
        raise SystemExit("isolated-run FAILED: bubblewrap (bwrap) is required for deterministic isolation")
    home = Path.home()
    root = ROOT
    cmd = [
        "bwrap",
        "--die-with-parent",
        "--unshare-user", "--uid", "0", "--gid", "0",
        "--cap-add", "CAP_NET_ADMIN",
        "--unshare-net", "--unshare-pid", "--unshare-ipc", "--unshare-uts", "--unshare-cgroup",
        # Empty tmpfs root: only the explicit allowlist below is mounted.
        "--tmpfs", "/",
    ]
    # Standard root symlinks into /usr (recreated in the isolated root).
    for link, target in ROOT_SYMLINKS:
        cmd += ["--symlink", target, link]
    for path_str in SYSTEM_RO_DIRS:
        path = Path(path_str)
        if path.exists():
            cmd += ["--ro-bind", str(path), str(path)]
            # A recursive bind inherits any host submounts under the source
            # (e.g. container-injected helper binaries).  Mask those
            # submounts so only the allowlisted directory tree is visible.
            for mp in _host_submounts_under(path_str):
                target = Path(mp)
                if target.is_dir():
                    cmd += ["--tmpfs", mp]
                else:
                    cmd += ["--ro-bind", "/dev/null", mp]
    etc_present = [(Path("/etc") / name) for name in SYSTEM_RO_ETC if (Path("/etc") / name).exists()]
    if etc_present:
        cmd += ["--dir", "/etc"]
        for path in etc_present:
            cmd += ["--ro-bind", str(path), str(path)]
    cmd += ["--dev", "/dev", "--proc", "/proc"]

    # Home directory: expose only pinned toolchain paths read-only.  All other
    # real home content (dotfiles, credentials, sockets) stays hidden.
    cmd += ["--dir", "/home", "--dir", str(home)]
    for rel in (".dotnet", ".nuget", ".config/nvm"):
        path = home / rel
        if path.exists():
            parent = Path(str(path)).parent
            if parent != home:
                cmd += ["--dir", str(parent)]
            cmd += ["--ro-bind", str(path), str(path)]

    # Repository at its real path, read-only; only .verify is writable for
    # harness package setup and evidence output.
    if not str(root).startswith(str(home) + "/"):
        parent = root.parent
        # Ensure parent directories exist inside the tmpfs root.
        chain = []
        cur = parent
        while cur not in (Path("/"), home, Path("/home")):
            chain.append(cur)
            if cur.parent == cur:
                break
            cur = cur.parent
        for directory in reversed(chain):
            if not (home / directory.relative_to(home)).exists() if directory.is_relative_to(home) else False:
                pass
            cmd += ["--dir", str(directory)]
    elif root.parent != home:
        cmd += ["--dir", str(root.parent)]
    (root / ".verify").mkdir(parents=True, exist_ok=True)
    cmd += ["--ro-bind", str(root), str(root), "--bind", str(root / ".verify"), str(root / ".verify")]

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
