#!/usr/bin/env bash
# Build the pinned oracle from a copy of reference/pi. Never modifies reference/pi.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
REF="$ROOT/reference/pi"
ORACLE="$ROOT/.oracle/pi"
if [ ! -d "$ORACLE/package.json" ]; then
  mkdir -p "$ROOT/.oracle"
  cp -a "$REF" "$ORACLE"
  rm -rf "$ORACLE/.git"
fi
cd "$ORACLE"
if [ ! -d node_modules ]; then
  npm ci --ignore-scripts
fi
if [ ! -f packages/ai/src/providers/data/amazon-bedrock.json ]; then
  npm run hydrate:model-data
fi
npm run build:offline
echo "oracle built at $ORACLE"
