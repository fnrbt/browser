#!/usr/bin/env bash
# From the repo root, with FSharpLayoutCompiler built:
# tools/heavy.sh -t 60 -m 3 bash tests/repro/fcs-matrix-alias.sh matrixAlias &
set -eu -o pipefail
ulimit -c 0
entry=${1:?choose detAlias, detDirect, detStaged, matrixAlias, matrixMulAlias, matrixComposeAlias or matrixDirect}
case $entry in
  detAlias|detDirect) sources=(tests/repro/MatrixAliasDeterminant.fs); expected=-2 ;;
  detStaged) sources=(tests/repro/MatrixAliasDeterminant.fs); expected=1083 ;;
  matrixAlias|matrixDirect|matrixMulAlias|matrixComposeAlias)
    sources=(engine/DrawOp.fs engine/SvgPath.fs engine/Svg.fs tests/repro/MatrixAliasProbe.fs); expected=41 ;;
  *) echo "unknown entry: $entry" >&2; exit 2 ;;
esac
dotnet "${FCS_COMPILER:-experiments/fcs-renderer/FSharpLayoutCompiler/bin/Debug/net10.0/FSharpLayoutCompiler.dll}" \
  --benchmark-fsharp-layout-entry-many "$entry" 1 "${sources[@]}" |
  awk -v want="checksum=$expected" '{ print; if ($NF == want) matched = 1 } END { if (!matched) { print "expected " want > "/dev/stderr"; exit 1 } }'
