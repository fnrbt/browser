# DOM Batched-Boundary Redesign

Status: design / not yet built. Single source of truth for replacing the QuoteLang DOM
surface with a batched managed boundary.

## 1. Why

`compiler/QuoteLang/BrowserDomRuntime.fs` (`domGlobalsQuotation`, 9,618 lines) is the entire
DOM API surface — 83 brands, every prototype, JS-heap wrappers, getters/setters, brand checks —
written in QuoteLang. It is installed as the `quotelang-dom-install` thunk and compiles to:

- **318 MB of native code / 611,542 functions** (99.7% of the 367 MB snapshot)
- **33 s to compile** (5.9 s QuoteLang→HL + 27.4 s IR→codegen) — the only thunk over ~1.5 s

And it still does **41 managed boundary crossings** to `HostDom` with **zero** direct JS-heap
DOM ops — i.e. it relocated the boundary into native code instead of eliminating it. It's the
worst of both: a giant native blob *and* one crossing per op, with no aggregation possible.

The real DOM (tree, layout, render) already lives in managed F# (`Browser.MutableDom`,
`Browser.QueryService`). `HostDom.fs` (81 primitives) is a **synchronous per-op handle API** —
`appendChild(parent, child)` crosses on the spot — so it is *also* the wrong substrate: you
cannot aggregate on top of a per-op boundary. Both the QuoteLang surface and the HostDom per-op
API get replaced.

## 2. Principles

1. **Managed owns the DOM.** The JS side holds only ids + a thin wrapper shell. Moving the DOM
   back to managed is what *unlocks* batching.
2. **Aggregate crossings.** Mutations never cross per-op; they queue and flush in bulk. N writes → 1 crossing.
3. **Single-threaded, JS-thread only.** No .NET finalizers, no managed threads for DOM work
   (see memory `no-managed-threads-for-js`). Reclaim runs on the JS/JIT thread at GC time.
4. **Names are opaque to the compiler** (CLAUDE.md). The DOM shell is runtime/prelude + builtins;
   the compiler emits generic IR.

## 3. Architecture — four crossing classes

| Class | Examples | Strategy |
|---|---|---|
| **Mutations** | createElement, appendChild, insertBefore, remove, setAttribute, setTextContent, setStyle, add/removeClass | **Enqueue into a shared command ring; never cross per-op.** Drain all at flush. |
| **Sync reads** | getElementById, querySelector(All), getAttribute, childNodes, getBoundingClientRect, offsetWidth, computedStyle, textContent | Delegate builtin — **flush-if-dirty first**, then one crossing. Maps onto existing HostDom read prims. |
| **Events** (managed→JS) | click, load, message | Existing ring buffer (`browser-ring-event` / `ringEventDispatchQuotation`). JS drains at turn boundary. |
| **Strings / data** | text, attr names/values | Existing immutable shared buffers (`HostBuffer.Chain` / `Browser.SharedMemory.immutableBufferChain*`). |

Flush triggers: **dirty AND** (sync read that depends on pending writes ∣ microtask/turn end ∣
pre-layout/paint ∣ ring full). Dirty-bit-gate the flush so a read only flushes when writes are pending
(avoids layout-thrash serialization).

## 4. Node identity & registry

- **One managed registry**, `id → DomNode` (plain dict). Flush *is* the batch-add: the applier
  walks the ring and every `CREATE_*` inserts `(id → newNode)` in one pass — no per-node crossing.
- **JS mints its own ids**, no round-trip: `createElement` mints an id, queues `CREATE_ELEMENT`,
  and keeps building — a whole subtree is built + attached in the ring and flushed once.
- **Collision-free via top-bit partition:** high bit set = JS-minted, clear = managed-minted
  (initial parsed tree, `innerHTML`/`document.write` subtrees, query results). Two independent
  counters, never collide, one registry.
- The id **subsumes the existing `HiddenSlot.hostHandle = 2L`** link; managed-origin nodes get a
  managed id handed to JS via queries / the initial snapshot.

## 5. Mutation command ring

Shared byte arena. Single-producer (JS), single-consumer (managed); they never run concurrently
(JS is blocked during flush), so cursors are plain shared words, no atomics. `read` cursor
(managed) chases `write` cursor (JS). Ring full → force flush.

Record = `[op:u8][payload]`. Node ids are full **u64** (incl. origin top-bit); string refs are
**u32** shared-buffer chain ids.

| Op | Name | Payload |
|----|------|---------|
| 0x01 | CREATE_ELEMENT | jsId:u64, tagChain:u32 |
| 0x02 | CREATE_TEXT | jsId:u64, textChain:u32 |
| 0x03 | CREATE_COMMENT | jsId:u64, textChain:u32 |
| 0x04 | CREATE_FRAGMENT | jsId:u64 |
| 0x10 | APPEND_CHILD | parent:u64, child:u64 |
| 0x11 | INSERT_BEFORE | parent:u64, newChild:u64, refChild:u64 |
| 0x12 | REMOVE | node:u64 |
| 0x13 | REPLACE_CHILD | parent:u64, newChild:u64, oldChild:u64 |
| 0x20 | SET_ATTR | node:u64, nameChain:u32, valChain:u32 |
| 0x21 | REMOVE_ATTR | node:u64, nameChain:u32 |
| 0x22 | SET_TEXT | node:u64, textChain:u32 |
| 0x23 | SET_STYLE | node:u64, nameChain:u32, valChain:u32 |
| 0x24 | ADD_CLASS | node:u64, classChain:u32 |
| 0x25 | REMOVE_CLASS | node:u64, classChain:u32 |
| 0x30 | SET_PROP | node:u64, nameChain:u32, valChain:u32 |

**Applier** (managed, `__dom_flush`): drain `[read, write)`, dispatch on op straight into
`Browser.MutableDom`, register `CREATE_*` ids, advance `read`. One crossing per flush.

## 6. Lifecycle & reclaim (GC cleaner, no finalizer)

Mirror the **host-chain cleaner** (`HiddenSlot.arrayBufferHostChain = 116L`): the chain id lives
in a hidden slot, and when the BaselineV4 collector reclaims the object it reads the slot and
calls `browser_buffer_release` — no finalizer, no JS callback, no revive; release is part of the
sweep, on the JS thread, after liveness is decided.

For DOM:
- **`HiddenSlot.domNodeId = 133L`** (free) on the wrapper holds the node id.
- On reclaiming a wrapper, the collector **emits a batched DROP** of that id into a **drop ring**
  (separate from the mutation ring; the GC runs at arbitrary points). Drained at the next flush.
  A GC freeing 5k wrappers → one batched drop list, not 5k crossings.
- **The cleaner drops a *claim*, not the node.** A chain is a refcounted leaf (collect → release).
  A DOM node is not: the wrapper dying doesn't kill the node — it may still be attached and
  re-queryable. So managed frees `id → node` **iff `detached-from-tree` AND `JS-dropped`** (both).
  Maintain a `JS-dropped` set fed by the drop ring; free on whichever of detach/drop completes the pair.
  - detached + JS-held → keep (JS may re-attach)
  - attached + wrapper-died → keep (re-query must return the same node)
- **Identity:** weak **`id → wrapper`** cache in the JS heap so `el === el` across queries while a
  wrapper is alive (JIT-side equivalent of the weak-wrapper map). Self-pruned by the same cleaner.

## 7. JS DOM shell

Compact prelude (a few hundred lines, replacing 9,618) building `document`, `window`, and the
`Node`/`Element`/`HTMLElement`/… prototypes whose methods **enqueue or delegate**:

```
Element.prototype.appendChild = function (child) { __dom_appendChild(this.__id, child.__id); return child }
document.createElement = function (tag) { var id = __dom_mintId(); __dom_createElement(id, __intern(tag)); return __wrap(id, ElementProto) }
document.getElementById = function (s) { var id = __dom_getElementById(__intern(s)); return id ? __wrap(id, ...) : null }   // __dom_getElementById flushes-if-dirty
```

`__wrap(id, proto)` consults the weak id→wrapper cache (identity), else mints a wrapper with
`HiddenSlot.domNodeId = id`.

## 8. Reuse / replace inventory

- **Reuse:** event ring (`browser-ring-event`), shared buffers (`immutableBufferChain*`),
  host-chain cleaner pattern, the existing managed read ops behind `HostDom` (wrap as delegates).
- **Replace:** `BrowserDomRuntime.domGlobalsQuotation` (delete), the `quotelang-dom-install` thunk
  (`BrowserDomBridge.fs:1686/1693/1759`), HostDom's per-op *mutation* markers (→ ring + applier).

## 9. Build phases (bootable + measurable each step)

- **P1 — ring + applier MVP:** command ring, opcodes, JS enqueue builtins, managed applier,
  id registry, JS-minted ids, `__dom_flush`. Bring up createElement/appendChild/setAttribute/
  setText + getElementById/querySelector. Behind a flag (new thin DOM); old QuoteLang DOM still
  default. Get a simple page building.
- **P2 — lifecycle:** `domNodeId` slot, GC cleaner → drop ring, reclaim rule, weak wrapper cache + identity.
- **P3 — parity surface:** events (existing ring), full read delegates, style/class/shadow/
  template/etc. to YT parity.
- **P4 — cut over + delete:** flip default to thin DOM, delete `domGlobalsQuotation` (9,618 lines)
  + the thunk. **Snapshot drops ~318 MB.** Verify YT video plays.
- **P5 — cleanup:** remove now-dead HostDom per-op markers + the flag.

## 10. Open decisions

- Exact flush-trigger integration points (where are the microtask-drain / pre-layout hooks today?).
- Drop ring vs. interleaving DROP into the mutation ring (lean: separate drop ring).
- Read batching where the API allows (querySelectorAll already returns count + a shared id buffer).
- Event payload → node resolution (managed delivers id; JS resolves via the wrapper cache).
