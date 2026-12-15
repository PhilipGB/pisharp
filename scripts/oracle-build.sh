#!/usr/bin/env bash
# Build the pinned oracle from a clean copy of reference/pi. Never modifies reference/pi.
#
# Usage:
#   scripts/oracle-build.sh                     ensure the oracle exists and matches the pinned SHA
#   scripts/oracle-build.sh --check             same verification without building
#   scripts/oracle-build.sh --verify-reproducible
#                                               ensure the oracle, then perform a second clean build
#                                               in a temporary directory and compare every dist file
#
# Reproducibility guarantees:
#   - reference/pi HEAD must equal the pinned commit and the worktree must be clean;
#   - the oracle is recreated from `git archive` when its source marker or tracked source
#     hashes drift from reference/pi;
#   - a source manifest and built-artifact manifest are recorded in .oracle/pi and checked
#     on later runs; --verify-reproducible builds from scratch in a second directory and
#     requires byte-identical dist trees.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
REF="$ROOT/reference/pi"
ORACLE="$ROOT/.oracle/pi"
MODEL_DATA="$ROOT/tools/oracle-model-data"
PINNED_SHA="c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e"
PINNED_VERSION="1.10.0"
MODE="ensure"
for arg in "$@"; do
  case "$arg" in
    --check|--ensure) MODE="check" ;;
    --verify-reproducible) MODE="reproducible" ;;
    -h|--help)
      sed -n '2,18p' "$0" | sed 's/^# \{0,1\}//'
      exit 0
      ;;
    *) echo "unknown argument: $arg" >&2; exit 2 ;;
  esac
done

fail() { echo "oracle-build FAILED: $*" >&2; exit 1; }

[ -f "$REF/package.json" ] || fail "reference/pi missing"
git -C "$REF" rev-parse --is-inside-work-tree >/dev/null 2>&1 || fail "reference/pi is not a git checkout"
ACTUAL_SHA="$(git -C "$REF" rev-parse HEAD)"
[ "$ACTUAL_SHA" = "$PINNED_SHA" ] || fail "reference/pi HEAD is $ACTUAL_SHA, expected pinned $PINNED_SHA"
if [ -n "$(git -C "$REF" status --porcelain=v1 --untracked-files=all)" ]; then
  git -C "$REF" status --short >&2
  fail "reference/pi worktree is not clean (pinned reference is read-only)"
fi
REF_TREE="$(git -C "$REF" rev-parse 'HEAD^{tree}')"
REF_VERSION="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$REF/packages/coding-agent/package.json")"
[ "$REF_VERSION" = "$PINNED_VERSION" ] || fail "reference/pi coding-agent version is $REF_VERSION, expected $PINNED_VERSION"

source_manifest() {
  python3 - "$REF" "$1" <<'PY'
import hashlib, os, subprocess, sys
ref, target = sys.argv[1], sys.argv[2]
files = subprocess.check_output(["git", "-C", ref, "ls-files", "-z"]).split(b"\0")
h = hashlib.sha256()
for rel_b in sorted(f for f in files if f):
    rel = rel_b.decode("utf-8")
    path = os.path.join(target, rel)
    if not os.path.isfile(path):
        raise SystemExit(f"missing tracked file in oracle source: {rel}")
    h.update(rel_b + b"\0")
    with open(path, "rb") as fh:
        while True:
            chunk = fh.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    h.update(b"\0")
print(h.hexdigest())
PY
}

artifact_manifest() {
  python3 - "$1" <<'PY'
import hashlib, json, os, sys
root = sys.argv[1]
paths = []
for pkg in sorted(os.listdir(os.path.join(root, "packages"))):
    dist = os.path.join(root, "packages", pkg, "dist")
    if not os.path.isdir(dist):
        continue
    for dirpath, dirnames, filenames in os.walk(dist):
        dirnames.sort()
        for name in sorted(filenames):
            full = os.path.join(dirpath, name)
            rel = os.path.relpath(full, root).replace(os.sep, "/")
            paths.append((rel, full))
h = hashlib.sha256()
entries = []
for rel, full in sorted(paths):
    with open(full, "rb") as fh:
        digest = hashlib.sha256(fh.read()).hexdigest()
    entries.append([rel, digest])
    h.update(rel.encode() + b"\0" + digest.encode() + b"\n")
print(json.dumps({"sha256": h.hexdigest(), "files": entries}, indent=2, sort_keys=True))
PY
}

install_and_build() {
  local dir="$1"
  (
    cd "$dir"
    if [ ! -d node_modules ]; then
      npm ci --ignore-scripts --offline --no-audit --no-fund
    fi
    if [ ! -f "$MODEL_DATA/.manifest.json" ]; then
      echo "missing pinned oracle model data in $MODEL_DATA" >&2
      exit 1
    fi
    mkdir -p packages/ai/src/providers/data
    cp -a "$MODEL_DATA"/. packages/ai/src/providers/data/
    npm run build:offline
  )
}

oracle_valid() {
  [ -f "$ORACLE/package.json" ] || return 1
  [ -f "$ORACLE/.oracle-source.json" ] || return 1
  [ -f "$ORACLE/.oracle-artifacts.json" ] || return 1
  python3 - "$ORACLE/.oracle-source.json" "$PINNED_SHA" "$REF_TREE" <<'PY' || return 1
import json, sys
meta = json.load(open(sys.argv[1]))
if meta.get("referenceCommit") != sys.argv[2] or meta.get("referenceTree") != sys.argv[3]:
    raise SystemExit(1)
PY
  local expected actual
  expected="$(python3 - "$REF" "$ORACLE" <<'PY'
import hashlib, os, subprocess, sys
ref, target = sys.argv[1], sys.argv[2]
files = subprocess.check_output(["git", "-C", ref, "ls-files", "-z"]).split(b"\0")
h = hashlib.sha256()
for rel_b in sorted(f for f in files if f):
    rel = rel_b.decode("utf-8")
    path = os.path.join(target, rel)
    if not os.path.isfile(path):
        raise SystemExit(1)
    h.update(rel_b + b"\0")
    with open(path, "rb") as fh:
        h.update(fh.read())
    h.update(b"\0")
print(h.hexdigest())
PY
)" || return 1
  actual="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1])).get("sourceSha256",""))' "$ORACLE/.oracle-source.json")"
  [ "$expected" = "$actual" ] || return 1
  # Verify the recorded artifact manifest still matches the built dist tree.
  python3 - "$ORACLE/.oracle-artifacts.json" "$ORACLE" <<'PY' || return 1
import hashlib, json, os, sys
recorded = json.load(open(sys.argv[1]))
root = sys.argv[2]
files = recorded.get("files", [])
if not files:
    raise SystemExit(1)
h = hashlib.sha256()
seen = set()
for rel, digest in files:
    full = os.path.join(root, rel)
    if not os.path.isfile(full):
        raise SystemExit(1)
    actual = hashlib.sha256(open(full, "rb").read()).hexdigest()
    if actual != digest:
        raise SystemExit(1)
    seen.add(rel)
    h.update(rel.encode() + b"\0" + digest.encode() + b"\n")
for pkg in sorted(os.listdir(os.path.join(root, "packages"))):
    dist = os.path.join(root, "packages", pkg, "dist")
    if not os.path.isdir(dist):
        continue
    for dirpath, _, filenames in os.walk(dist):
        for name in filenames:
            rel = os.path.relpath(os.path.join(dirpath, name), root).replace(os.sep, "/")
            if rel not in seen:
                raise SystemExit(1)
if h.hexdigest() != recorded.get("sha256"):
    raise SystemExit(1)
PY
}

build_oracle() {
  rm -rf "$ORACLE"
  mkdir -p "$ROOT/.oracle"
  mkdir -p "$ORACLE"
  git -C "$REF" archive HEAD | tar -x -C "$ORACLE"
  local src_sha
  src_sha="$(source_manifest "$ORACLE")"
  install_and_build "$ORACLE"
  artifact_manifest "$ORACLE" > "$ORACLE/.oracle-artifacts.json"
  python3 - "$ORACLE/.oracle-source.json" "$PINNED_SHA" "$REF_TREE" "$src_sha" "$PINNED_VERSION" <<'PY'
import json, sys
json.dump({
    "referenceCommit": sys.argv[2],
    "referenceTree": sys.argv[3],
    "sourceSha256": sys.argv[4],
    "version": sys.argv[5],
}, open(sys.argv[1], "w"), indent=2, sort_keys=True)
PY
}

if oracle_valid; then
  :
else
  [ "$MODE" = "check" ] && fail "oracle is missing, stale or modified; run scripts/oracle-build.sh"
  build_oracle
fi

if [ "$MODE" = "reproducible" ]; then
  TMP="$(mktemp -d "$ROOT/.oracle/reproducible-XXXXXX")"
  trap 'rm -rf "$TMP"' EXIT
  mkdir -p "$TMP/pi"
  git -C "$REF" archive HEAD | tar -x -C "$TMP/pi"
  install_and_build "$TMP/pi"
  artifact_manifest "$TMP/pi" > "$TMP/artifacts.json"
  python3 - "$ORACLE/.oracle-artifacts.json" "$TMP/artifacts.json" <<'PY'
import json, sys
a = json.load(open(sys.argv[1]))
b = json.load(open(sys.argv[2]))
if a != b:
    fa = dict(a.get("files", []))
    fb = dict(b.get("files", []))
    diffs = sorted(set(fa) ^ set(fb) | {k for k in set(fa) & set(fb) if fa[k] != fb[k]})
    print("reproducibility mismatch: " + ", ".join(diffs[:20]), file=sys.stderr)
    raise SystemExit(1)
PY
  echo "oracle build reproducible: $(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["sha256"])' "$ORACLE/.oracle-artifacts.json")"
fi
echo "oracle built at $ORACLE ($PINNED_SHA)"
