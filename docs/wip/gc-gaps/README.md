# Draft patches for GC gaps 3 and 4 (not applied, not built)

Written on 2026-10-21 by the agent that fixed gaps 1 and 2 on branch `gc-gaps`; stopped at the user's wind-down request before applying them.
See the "GC gaps status" note in CLAUDE.md's GC section for the findings behind each.

- `gap3.py`: checked QuoteLang `allocBytes` primitive; array default stringification computes its length first;
  the real unbounded site is `objSetNamedObjectPropEnsureCapacity` (Builtins.fs, global object property array).
- `array-stringified-larger-than-the-nursery.*`: small-heap test for gap 3 (`JS_HEAP_SIZE_MB=4`).
- `gap4.py`: removes the dyn-prop side table: RegExp expandos move to a plain object in a slot after the bytecode;
  Map/Set index tables (8+ keys) and internal properties move to the object's own dyn map; the three global-object
  fallback reads (which never find anything) are deleted.

These are scripts that edit sources; read them before running, and expect them not to apply cleanly once the files move on.
