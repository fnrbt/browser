#!/usr/bin/env bash
# Write-barrier lint for hand-assembled code (CLAUDE.md, "Write barrier").
#
# The optimizing tier, runtime builtins and QuoteLang get the barrier by construction: the
# code generator emits it after every Store / HeapStore of 32 or 64 bits. The baseline tier
# (js/Compile/BaselineV4.fs) and the hand-assembled adapters (js/Compile/Compile.fs) write
# machine code directly, so every 32-bit store there whose base is not a frame, value-stack or
# context register (RBP, RSP, R13, R14) must either be followed by
# `LowCodeGen.storeBarrierBytes` (within five lines) or say on its line why it needs none:
#
#   // gc-store: fresh    the object was bump-allocated at R12 by this code, no safepoint since
#   // gc-store: native   the target is not the JS heap (value stack, tables, scratch memory)
#   // gc-store: smi      the value is a Smi or another immediate, never a reference
#
# Exit 0 when every such store is accounted for; otherwise the offending lines are listed.
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
status=0
for f in js/Compile/BaselineV4.fs js/Compile/Compile.fs; do
  out="$(awk -v F="$f" '
    { line[NR] = $0 }
    END {
      for (i = 1; i <= NR; i++) {
        l = line[i]
        if (l !~ /movMem[A-Za-z0-9_]*(Reg32|Imm32_32)[ (]+Reg\.[A-Z0-9]+/) continue
        if (l ~ /movMem[A-Za-z0-9_]*(Reg32|Imm32_32)[ (]+Reg\.(RBP|RSP|R13|R14)[ )]/) continue
        if (l ~ /\/\/ gc-store: (fresh|native|smi)/) continue
        ok = 0
        for (j = i + 1; j <= i + 5 && j <= NR; j++) if (line[j] ~ /storeBarrierBytes/) ok = 1
        if (!ok) printf "%s:%d: %s\n", F, i, l
      }
    }' "$ROOT/$f")"
  if [ -n "$out" ]; then echo "$out"; status=1; fi
done
[ $status -eq 0 ] && echo "gc-store-lint: every hand-assembled heap store has its barrier or a reason"
exit $status
