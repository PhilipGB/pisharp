# Remote execution environments (`pi-env`)

Matrix: `ENV-001` (**Verified**; fixture `env_contracts`, test `conformance/tests/test_env.py`).

`pi-env` provides remote execution environments for Durable: agent tools run on another machine
(usually over SSH) while the Durable worker, storage and credentials stay local. It consists of
a small Rust daemon deployed to the remote machine and a `RemoteExecutionEnv` client that
matches local execution semantics.

## SSH connection and host keys

- `scanHostKey(target)` reads the remote host key over SSH and returns the known-host lines and
  SHA-256 fingerprints; `acceptHostKey(target, lines)` writes them to the application's
  known-hosts file under the target alias. Host keys are never auto-accepted.
- `sshConnection(target)` is lazy: detection, daemon deployment and connection start on first
  operation, failure becomes that operation's error, and later operations retry. `connectSsh`
  returns a ready `{connection}`. `Connection` accepts either a command (daemon spawned with
  `serve --token <hex>`) or a byte-stream transport factory `(token) => {write, close}` plus
  data/end events; framing, keepalive and lost-connection handling are shared.
- SSH runs with batch mode, strict host-key checking against the application's own known-hosts
  file, no forwarding of any kind, no shared connections (except a caller-supplied control path)
  and without forwarding local locale. On Windows detection/deployment use PowerShell and the
  daemon starts through the server's default shell (cmd.exe or PowerShell).

## Remote tools and daemon protocol

- The daemon binary is named by its SHA-256 and verified before every start; a daemon that is
  missing/older is deployed to the remote tools directory: macOS
  `~/Library/Application Support/Pi/Tools`, Linux/Android `~/.local/share/pi/tools` (ignoring
  `XDG_*`), Windows `%LOCALAPPDATA%\Pi\Tools`. `envPathsOn(platform, env, home)` and
  `pi-env paths` report data/state/tools paths.
- The daemon speaks framed stdin/stdout protocol: initial `hello` advertises features; requests
  cover filesystem operations, command execution, process groups, terminals/PTYs, directory
  listing and platform/arch info. Frames are length-prefixed with checksums; large payloads are
  chunked; keepalive and cancellation/resize messages follow the protocol contract. Closing stdin
  ends work except kept terminals.
- `RemoteExecutionEnv` (Durable `ExecutionEnv`) keeps an id/cwd, runs string commands through
  the remote shell and argv commands directly (Windows batch files through cmd.exe; Git Bash for
  string commands as local Node behavior), maps filesystem read/write/edit/list operations,
  cancellation and timeouts, and produces results matching local execution except error-message
  wording as specified. `listFiles` lists a tree like `fd --hidden --exclude .git` without
  following symlinks, respecting git ignores, bounded by `maxEntries`/`maxBytes`/`timeoutMs` with
  `truncated`, and supports cancellation; older daemons without `listFiles` report
  `not_supported` and fall back.
- `LocalExecutionEnv` uses a local daemon for `listFiles`; `openProcess` runs plain-pipe
  programs (`write`, `closeStdin`, stdout/stderr callbacks, process-group kill on close/exit,
  `exited` with code); `openTerminal` runs PTYs with raw I/O, resize and exit code. Terminals
  support `keep:{scope, tag?}`, `listTerminals`, `attachTerminal` with offset replay, detach and
  `closeTerminal`; unsupported older daemons/Windows report `not_supported`. `nodePlatform(info)`
  reports Node-style platform/arch.
- Supported systems: Linux, macOS, Android (Termux), Windows on x86-64 and arm64. Daemon build
  tests use a local pipe or `PI_ENV_DAEMON`; external SSH tests run only when
  `PI_ENV_SSH_HOST` is configured.

### Deterministic conformance coverage (`ENV-001`)

`conformance/fixtures/env_contracts` (`conformance/tests/test_env.py`) locks `piFoldersOn`/
`envPathsOn`/`remoteToolsDir` path layouts across Linux/macOS/Windows/Android, SSH argument
construction/validation, `nodePlatform` mapping, `RemoteError` serialization, known-host
accept/forget file mutations and the framed `Connection` handshake/progress/error/boot-banner flow
over a scripted byte-stream transport. Real SSH daemon deployment, `RemoteExecutionEnv` filesystem/
process/terminal orchestration, PTY attach/replay and daemon build/protocol operations are external
integration contracts requiring a configured remote host/daemon and are not claimed as oracle
fixture coverage.
