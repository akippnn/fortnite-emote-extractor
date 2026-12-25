#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BIN="$ROOT_DIR/src/EmoteExtractor/bin/Release/net10.0/EmoteExtractor"

MODE="all"
OUT_DIR="$ROOT_DIR/out"
CACHE_DIR="$ROOT_DIR/.cache"
BATCH_SIZE=600
TOTAL_EST=2400
CONCURRENCY=8
FLUSH_MB=60
SSH_TARGET=""
SSH_DEST=""
WINE_BIN=""
WINE_BOTTLE=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --mode) MODE="$2"; shift 2 ;;
    --out) OUT_DIR="$2"; shift 2 ;;
    --cache) CACHE_DIR="$2"; shift 2 ;;
    --batch-size) BATCH_SIZE="$2"; shift 2 ;;
    --total) TOTAL_EST="$2"; shift 2 ;;
    --concurrency) CONCURRENCY="$2"; shift 2 ;;
    --flush-mb) FLUSH_MB="$2"; shift 2 ;;
    --ssh-target) SSH_TARGET="$2"; shift 2 ;;
    --ssh-dest) SSH_DEST="$2"; shift 2 ;;
    --wine-bin) WINE_BIN="$2"; shift 2 ;;
    --wine-bottle) WINE_BOTTLE="$2"; shift 2 ;;
    -h|--help)
      cat <<EOF
Usage: ./scripts/extract-all.sh [options]

Options:
  --mode <all|animations|sounds|props>   What to extract (default: all)
  --out <dir>                      Local output/staging directory (default: ./out)
  --cache <dir>                    Chunk/manifest cache directory (default: ./.cache)
  --batch-size <N>                 Emotes per batch before pruning ephemeral chunks (default: 600)
  --total <N>                      Upper bound on emote count for batching (default: 2400)
  --concurrency <N>                Parallel workers (default: 8)
  --flush-mb <MB>                  Flush batch size when streaming via SSH (default: 60)
  --ssh-target <spec>              Optional SSH destination (e.g. "user@nas" or "-i ~/.ssh/key user@nas")
  --ssh-dest <dir>                 Remote output directory on SSH host
  --wine-bin <path>                Override Wine / CrossOver binary path
  --wine-bottle <name>             Override CrossOver bottle name
EOF
      exit 0
      ;;
    *) echo "Unknown argument: $1" >&2; exit 1 ;;
  esac
done

if [[ ! -x "$BIN" ]]; then
  echo "EmoteExtractor binary not found at $BIN. Run ./scripts/setup.sh first." >&2
  exit 1
fi

mkdir -p "$OUT_DIR" "$CACHE_DIR"
INIT_LIST="$CACHE_DIR/.init-files.txt"

snapshot_init_cache() {
  if [[ ! -s "$INIT_LIST" ]]; then
    find "$CACHE_DIR" -type f | sort > "$INIT_LIST"
  fi
}

prune_ephemeral_chunks() {
  if [[ -s "$INIT_LIST" ]]; then
    find "$CACHE_DIR" -type f \( -name "*.chunk" -o -name "*.iopart" \) | sort > "$CACHE_DIR/.now-files.txt"
    comm -23 "$CACHE_DIR/.now-files.txt" "$INIT_LIST" | while IFS= read -r f; do
      rm -f "$f"
    done
    rm -f "$CACHE_DIR/.now-files.txt"
  fi
}

COMMON_ARGS=(--out "$OUT_DIR" --cache "$CACHE_DIR" --concurrency "$CONCURRENCY" --flush-mb "$FLUSH_MB")
[[ -n "$SSH_TARGET" ]] && COMMON_ARGS+=(--ssh-target "$SSH_TARGET")
[[ -n "$SSH_DEST" ]] && COMMON_ARGS+=(--ssh-dest "$SSH_DEST")
[[ -n "$WINE_BIN" ]] && COMMON_ARGS+=(--wine-bin "$WINE_BIN")
[[ -n "$WINE_BOTTLE" ]] && COMMON_ARGS+=(--wine-bottle "$WINE_BOTTLE")

if [[ "$MODE" == "all" || "$MODE" == "animations" ]]; then
  idx=0
  for ((offset = 0; offset < TOTAL_EST; offset += BATCH_SIZE)); do
    tag="b${idx}"
    echo "=== Animations batch $tag (offset=$offset limit=$BATCH_SIZE) ==="
    if [[ -n "$SSH_TARGET" ]]; then
      rm -rf "$OUT_DIR/animations" "$OUT_DIR/skeletons"
    fi
    "$BIN" "${COMMON_ARGS[@]}" --offset "$offset" --limit "$BATCH_SIZE" --batch-tag "$tag"
    snapshot_init_cache
    prune_ephemeral_chunks
    idx=$((idx + 1))
  done
fi

if [[ "$MODE" == "all" || "$MODE" == "sounds" ]]; then
  idx=0
  for ((offset = 0; offset < TOTAL_EST; offset += BATCH_SIZE)); do
    tag="s${idx}"
    echo "=== Sounds batch $tag (offset=$offset limit=$BATCH_SIZE) ==="
    if [[ -n "$SSH_TARGET" ]]; then
      rm -rf "$OUT_DIR/sounds" "$OUT_DIR/_tmp_audio"
    fi
    "$BIN" "${COMMON_ARGS[@]}" --sounds-only --offset "$offset" --limit "$BATCH_SIZE" --batch-tag "$tag"
    snapshot_init_cache
    prune_ephemeral_chunks
    idx=$((idx + 1))
  done
fi

if [[ "$MODE" == "all" || "$MODE" == "props" ]]; then
  idx=0
  for ((offset = 0; offset < TOTAL_EST; offset += BATCH_SIZE)); do
    tag="p${idx}"
    echo "=== Props & Loop Metadata batch $tag (offset=$offset limit=$BATCH_SIZE) ==="
    if [[ -n "$SSH_TARGET" ]]; then
      rm -rf "$OUT_DIR/props"
    fi
    "$BIN" "${COMMON_ARGS[@]}" --props-and-meta --offset "$offset" --limit "$BATCH_SIZE" --batch-tag "$tag"
    snapshot_init_cache
    prune_ephemeral_chunks
    idx=$((idx + 1))
  done
fi

echo "=== Merging unified index.json ==="
if command -v uv >/dev/null 2>&1; then
  uv run python "$ROOT_DIR/scripts/merge-index.py" --dir "$OUT_DIR"
else
  python3 "$ROOT_DIR/scripts/merge-index.py" --dir "$OUT_DIR"
fi

if [[ -n "$SSH_TARGET" && -n "$SSH_DEST" ]]; then
  echo "=== Uploading merged index files to $SSH_TARGET:$SSH_DEST ==="
  FILES_TO_UPLOAD=(index.json)
  [[ -f "$OUT_DIR/group_emotes.json" ]] && FILES_TO_UPLOAD+=(group_emotes.json)
  [[ -f "$OUT_DIR/errors.json" ]] && FILES_TO_UPLOAD+=(errors.json)
  [[ -f "$OUT_DIR/sound_errors.json" ]] && FILES_TO_UPLOAD+=(sound_errors.json)
  [[ -f "$OUT_DIR/props_errors.json" ]] && FILES_TO_UPLOAD+=(props_errors.json)
  # shellcheck disable=SC2086
  COPYFILE_DISABLE=1 tar -cf - -C "$OUT_DIR" "${FILES_TO_UPLOAD[@]}" | gzip -1 | ssh -o BatchMode=yes $SSH_TARGET "tar -xzf - -C '$SSH_DEST'"
fi

echo "Done! Output index: $OUT_DIR/index.json"
