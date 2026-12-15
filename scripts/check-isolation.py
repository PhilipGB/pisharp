#!/usr/bin/env python3
"""Live self-test proving deterministic tests run with filesystem/network isolation."""
from __future__ import annotations

import os
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ISOLATED = ROOT / "scripts" / "isolated-run.py"

INNER_TEST = r"""
import os, pathlib, socket, sys, time
root = pathlib.Path(sys.argv[1])
home = pathlib.Path(os.environ['HOME'])
tmp = pathlib.Path(os.environ['TMPDIR'])
assert os.environ.get('PI_SANDBOX') == '1'
# Synthetic HOME/TMPDIR are inside the isolated tmpfs and writable.
(home / 'check.txt').write_text('ok')
(tmp / 'check.txt').write_text('ok')
# Real home content is hidden behind the tmpfs, and repository is read-only.
real_home = pathlib.Path(sys.argv[2])
assert not (real_home / '.local').exists() and not (real_home / '.bash_history').exists(), 'real home content visible'
try:
    (root / 'isolation-write-probe.txt').write_text('should fail')
except OSError:
    pass
else:
    raise SystemExit('repository was writable inside sandbox')
assert not (root / 'isolation-write-probe.txt').exists()
# Loopback networking works (stub servers run in the same namespace).
srv = socket.socket()
srv.bind(('127.0.0.1', 0))
srv.listen(1)
port = srv.getsockname()[1]
cli = socket.create_connection(('127.0.0.1', port), timeout=2)
conn, _ = srv.accept()
cli.sendall(b'ping')
assert conn.recv(4) == b'ping'
for s in (cli, conn, srv):
    s.close()
# External network is denied by the isolated network namespace.
blocked = False
try:
    socket.create_connection(('1.1.1.1', 80), timeout=2)
except OSError:
    blocked = True
assert blocked, 'external network was reachable inside sandbox'
print('ISOLATION OK')
"""


def main() -> int:
    if len(sys.argv) > 1 and sys.argv[1] == "--inner":
        return 0
    proc = subprocess.run(
        [sys.executable, str(ISOLATED), "--", sys.executable, "-c", INNER_TEST, str(ROOT), str(Path.home())],
        capture_output=True,
        text=True,
    )
    if proc.returncode != 0 or "ISOLATION OK" not in proc.stdout:
        print("isolation self-test FAILED", file=sys.stderr)
        if proc.stdout:
            print(proc.stdout, file=sys.stderr)
        if proc.stderr:
            print(proc.stderr, file=sys.stderr)
        return 1
    print("isolation: filesystem and external-network isolation verified")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
