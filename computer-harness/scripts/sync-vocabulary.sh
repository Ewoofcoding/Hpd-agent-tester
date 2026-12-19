#!/usr/bin/env bash
# Copy the accessibility vocabulary from its source of truth into this repo.
# The spec is authored in HPD-AI/HPD-Agent-InternalDocs under
# "HPD-AI-Framework/Computer Harness/vocabulary"; CI here tests the copy.
#   scripts/sync-vocabulary.sh <path to that vocabulary folder>
set -euo pipefail
SRC="${1:?path to HPD-Agent-InternalDocs/HPD-AI-Framework/Computer Harness/vocabulary}"
DEST="$(cd "$(dirname "$0")/.." && pwd)/vocabulary"
[ -f "$SRC/accessibility-vocabulary.yaml" ] || { echo "no accessibility-vocabulary.yaml in $SRC" >&2; exit 1; }
rm -rf "$DEST"
mkdir -p "$DEST"
cp -R "$SRC/." "$DEST/"
find "$DEST" -name __pycache__ -prune -exec rm -rf {} +
(cd "$SRC" && git rev-parse --short HEAD 2>/dev/null) > "$DEST/SOURCE_COMMIT" || echo unknown > "$DEST/SOURCE_COMMIT"
echo "synced vocabulary from $SRC ($(cat "$DEST/SOURCE_COMMIT"))"
