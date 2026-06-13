# Document World Design

This is the target architecture for the shared JS/F# browser experiment.

## Process Boundary

The outer browser process remains .NET/F#.

The shell owns host resources:

- OS windows, timers, input devices, navigation policy, and process lifetime
- GPU/display integration through `../renderer`
- NIC/file/network fetch plumbing
- immutable host buffer chains for fetch/media data
- input and fetch completion rings
- machine-code loading and sharing
- base heap image hydration/cloning

The shell should not own DOM data. DOM data lives inside the document world's
shared JS/F# heap.

## Shared Code And Heap

Compiled browser-kernel code is loaded once where possible and shared across
documents. Per-document state lives in a copyable heap image.

Startup shape:

1. Load shared machine-code segments for JS builtins, DOM API methods, parser,
   style/layout, rendering/display-list emission, task scheduling, and helpers.
2. Hydrate or clone a base heap image.
3. The base heap already contains common JS builtins, DOM prototypes,
   constructors, interned names, empty queues, and compiled F# browser-kernel
   function objects/trampolines.
4. Per document, patch only world-specific roots: URL/origin, navigation id,
   input ring, fetch ring, display-list sink, and initial response stream.

The base heap should ideally include a prewired `Window`/`Document` template so
document setup is mostly root patching and not repeated installation work.

## Document World

A document world is one shared GC heap plus external handles. It contains:

- `Window`, `Document`, DOM nodes, CSSOM, style/layout state, and render state
- JS globals, prototypes, functions, closures, promises, task queues, and
  microtask queues
- F# records/DUs/options/lists used by the browser-kernel code
- DOM nodes that are both JS DOM objects and F# `DomNode` views
- handles/views to host buffer chains and OS/GPU resources

The key boundary is not DOM. DOM is the shared object graph. The boundary is:

```text
shared GC heap: JS + F# document/layout/render state
host resources: GPU, NIC buffers, OS handles, immutable byte chains, display-list sink
```

## DOM Object Identity

A DOM node is one heap object and one pointer.

The same object must satisfy both views:

- JS sees the normal DOM API through prototypes, accessors, methods, and
  ordinary object identity.
- F# sees the same pointer as `DomNode` and related records/DUs through
  compiler-known hidden slots and representation descriptors.

There is no wrapper tree, membrane, copied host DOM tree, native DOM arena, or
DOM command ring.

Hot DOM data access should be direct representation access on both sides:

- F# field reads/writes lower to hidden slots or projected DU slots.
- JS DOM accessors/methods should read/write those same hidden slots.
- Cross-language function calls are for behavior, not basic field access.

## Document Driver

The document main loop should be compiled F# browser-kernel code running inside
the shared heap, driven by the .NET shell.

Conceptually:

```text
documentTick(world):
  drain input ring -> create/dispatch DOM events
  drain fetch ring -> advance response/body streams and promises
  run parser until blocked
  execute due tasks
  drain microtasks
  run style/layout if dirty
  emit display list if visual state changed
```

JS runs when the document driver reaches parser script execution, event
dispatch, tasks, microtasks, custom-element callbacks, promise continuations, or
other JS-defined behavior.

F# calls JS through the JS call protocol. JS calls compiled F# through exported
JS function objects/trampolines. Data stays in the shared heap.

## Network And Media

Fetch and media byte data stay outside the GC heap except for handles/views.

Desired byte path:

- Host fetch writes into immutable host-owned buffer chains.
- JS receives stream chunks or `ArrayBuffer`/typed-array views backed by those
  chains, represented as JS heap objects with hidden slots for chain id, offset,
  and length.
- `subarray`, `slice`, and append preserve sharing through tree-shaped immutable
  buffer chains where possible.
- Video decoder can consume the same host chains/views without copying.

This preserves the NIC-to-GPU zero-copy goal. The shared heap contains object
metadata and handles, not copied media bytes.

## Input

Input enters through a host ring.

The document driver converts raw input records into heap DOM events and dispatches
them through the DOM event system. JS listeners run in the same document world
and mutate the same DOM objects that F# layout reads.

## Cross Calls

Cross calls should exist, but they are not the DOM data boundary.

- F# exports can be exposed as real JS `Function` objects backed by compiled F#
  entrypoints and hidden metadata.
- F# can call JS callbacks through the existing JS call protocol.
- Typed F# projections/checks should be inserted at call boundaries.
- Direct DOM field access should not become a cross-call hot path.

Use cross calls for behavior: script execution, event callbacks, custom elements,
mutation scheduling, parser hooks, layout entrypoints, and host-facing operations.
Use shared heap fields for data.

