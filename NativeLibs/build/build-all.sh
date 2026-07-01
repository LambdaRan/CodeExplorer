#!/usr/bin/env bash
set -euo pipefail

# build-all.sh - Compile tree-sitter core + grammars for Linux/macOS
# Run from build/ directory. Output goes to ../out/<rid>/

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
SUB_DIR="$SCRIPT_DIR/../submodule"

# --- Detect platform ---
OS="$(uname -s)"
ARCH="$(uname -m)"

case "$OS" in
    Linux)
        case "$ARCH" in
            x86_64)  RID="linux-x64" ;;
            *)       echo "ERROR: Unsupported Linux arch: $ARCH (only x86_64 supported)"; exit 1 ;;
        esac
        SHARED_FLAG="-shared"
        EXT="so"
        ;;
    Darwin)
        case "$ARCH" in
            x86_64) RID="osx-x64" ;;
            arm64)  RID="osx-arm64" ;;
            *)      echo "ERROR: Unsupported macOS arch: $ARCH"; exit 1 ;;
        esac
        SHARED_FLAG="-dynamiclib"
        EXT="dylib"
        ;;
    *)
        echo "ERROR: Unsupported OS: $OS"
        exit 1
        ;;
esac

OUT_DIR="$SCRIPT_DIR/../out/$RID"
mkdir -p "$OUT_DIR"

echo "[build-all.sh] Platform: $OS $ARCH -> $RID"
echo "[build-all.sh] Output:   $OUT_DIR"
echo ""

# --- Include paths ---
# tree-sitter public headers (tree_sitter/api.h) and internal headers (tree_sitter/parser.h)
TS_INCLUDE="$SUB_DIR/tree-sitter/lib/include"
TS_SRC_INCLUDE="$SUB_DIR/tree-sitter/lib/src"

# --- Build core tree-sitter ---
echo "[1] Building tree-sitter core..."
CORE_SRC="$SUB_DIR/tree-sitter/lib/src/lib.c"
cc -O2 -fPIC -std=c11 $SHARED_FLAG -I"$TS_INCLUDE" -I"$TS_SRC_INCLUDE" -o "$OUT_DIR/libtree-sitter.$EXT" "$CORE_SRC"

# --- Build grammars ---
COUNT=1
for GRAMMAR_DIR in "$SUB_DIR"/tree-sitter-*/; do
    COUNT=$((COUNT + 1))
    NAME="$(basename "$GRAMMAR_DIR")"

    # --- Special case: tree-sitter-typescript ---
    # Its repo has typescript/src/ and tsx/src/ subdirectories,
    # each with parser.c + scanner.c. Both must be compiled into
    # a single tree-sitter-typescript shared lib that exports both
    # tree_sitter_typescript and tree_sitter_tsx.
    if [ "$NAME" = "tree-sitter-typescript" ]; then
        echo "[$COUNT] Building tree-sitter-typescript (typescript + tsx)..."
        TS_SRC="$GRAMMAR_DIR/typescript/src/parser.c $GRAMMAR_DIR/typescript/src/scanner.c $GRAMMAR_DIR/tsx/src/parser.c $GRAMMAR_DIR/tsx/src/scanner.c"
        cc -O2 -fPIC -std=c11 $SHARED_FLAG \
            -I"$TS_SRC_INCLUDE" -I"$GRAMMAR_DIR/typescript/src" -I"$GRAMMAR_DIR/tsx/src" \
            -o "$OUT_DIR/$NAME.$EXT" $TS_SRC
    else
        PARSER="$GRAMMAR_DIR/src/parser.c"
        SCANNER="$GRAMMAR_DIR/src/scanner.c"

        SRC_FILES="$PARSER"
        if [ -f "$SCANNER" ]; then
            SRC_FILES="$SRC_FILES $SCANNER"
        fi

        echo "[$COUNT] Building $NAME..."
        cc -O2 -fPIC -std=c11 $SHARED_FLAG -I"$TS_SRC_INCLUDE" -o "$OUT_DIR/$NAME.$EXT" $SRC_FILES
    fi
done

echo ""
echo "[build-all.sh] Done. Libraries in $OUT_DIR"
