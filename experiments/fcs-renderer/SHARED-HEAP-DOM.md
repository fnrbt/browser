# Shared Heap DOM Contract

Goal: compiled F# layout/rendering code and JavaScript DOM code operate on the same JS heap object graph. There is no DOM command ring, no host handle boundary for DOM data, no wrapper/membrane tree, and no fixed native DOM arena.

## Object Ownership

- A DOM node is one heap object and one pointer.
- JavaScript sees the normal DOM/Web API surface through prototypes, accessors, methods, and public properties.
- Compiled F# sees that exact same pointer as its `DomNode` value, or as a DU/record view when the compiler has proved that view.
- F#-only representation metadata lives as hidden fields on that same object. It is not a pointer to another F# object.

This keeps semantics separated without copying data. JS property lookup remains JS property lookup. F# DU/tag/field operations are representation operations against hidden slots on the same object.

The object must still talk the normal JS shape/map protocol. Hidden F# fields are entries owned by the object's representation/shape, not a parallel allocation.

## Records

F# records lower to objects with a compiler-known layout descriptor.

- Fields that are part of the public Web API may be represented as ordinary properties when that is the desired JS-visible behavior.
- Internal fields lower to hidden slots.
- Mutable F# fields compile to writes to those slots.
- Record copy/update compiles to either mutation or object allocation according to the source semantics.

For `MutableDom.DomNode`, likely hidden fields include `children`, `parent`, `dirty`, `subtreeDirty`, `interactiveState`, `shadowRoot`, and `shadowStyles`. Public DOM API properties can be accessors backed by the same fields where appropriate.

`kind` needs special care because it is a DU-valued F# record field. It should not force every JS DOM node to point at a separate `NodeKind` DU object. The preferred lowering is a view/projection on the node object itself: `node.kind <- ElementNode(...)` writes the node object's hidden DU tag and case fields; `match node.kind with ...` reads those same hidden fields. If a `NodeKind` value escapes as an independent immutable F# value, the compiler can materialize a standalone DU object at that escape point.

## Discriminated Unions

DUs need a stable representation that F# pattern matching and JS interop can both understand. A DU object should itself be a JS heap object that participates in the shape/map protocol, not a non-JS object behind a wrapper.

Recommended shape:

- DU value is one heap object unless the case is a singleton/nullary case that can be represented as an interned singleton.
- That same object has the JS object header/shape metadata.
- Hidden fields on that same object store the case tag and case fields.
- Optional debug/public metadata can be exposed through a common helper API, but normal JS property enumeration should not see compiler tags.

For example, `NodeKind` can use:

- hidden `fs.du.tag`: `TextNode`, `ElementNode`, or `CommentNode`
- hidden `fs.du.field0..n`: text/tag/attrs/styles/listeners

Pattern matching compiles to hidden tag reads plus slot reads. JS that needs native access can call a small shared helper or use DOM-facing accessors. It should not rely on accidental `$case` properties.

## Options, Lists, Arrays, Maps

The existing layout path uses F# options, lists, arrays, maps, dictionaries, and resize arrays. The compiler needs canonical shapes for these too:

- `option<'T>`: `None` as a singleton, `Some` as a tagged heap value when it must exist independently.
- `list<'T>`: persistent cons cells or a JS-array-backed representation where source semantics allow it. The layout engine currently depends on F# list operations, so the first implementation should preserve list semantics.
- Arrays and `ResizeArray`: use existing JS heap array support when mutation/indexing semantics match.
- `Map`: either compile the persistent F# map implementation or replace selected engine maps with a shared runtime map abstraction that preserves F# behavior.

## Compiler Requirements

The CPS-to-HighLang frontend needs to lower normal F#, not a special subset written for the experiment. Initial required surface:

- record declarations, construction, field get/set, copy/update
- DU declarations, construction, pattern matching
- options, lists, arrays, tuples
- local functions, recursion, lambdas, closures
- `for`/`while`, sequence expressions where used by the current engine
- calls into selected runtime helpers for maps, dictionaries, strings, and arrays

HighLang `JsPropGet`/`JsPropSet` may be used for public JS property semantics. Internal F# field/DU operations should use explicit representation operations or builtins so the compiler does not confuse JS dynamic property semantics with F# representation semantics.

## Current Smoke Result

`LayoutRunner --dual-rep` now exercises the representation contract on the real
JS heap:

- JS allocates one normal object and stores it in `globalThis.__dualNode`.
- Compiled HighLang reads that object, writes hidden slots `9001..9004` as the
  F#/DU representation view, and writes public `layoutWidth`/`layoutHeight`
  properties.
- A later JS invocation observes the original object identity alias, the original
  JS property, and the HighLang-written public properties.

Last verified command:

```bash
dotnet run --project experiments/fcs-renderer/LayoutRunner/LayoutRunner.fsproj -- --dual-rep
```

Observed checks:

- `setupResult=0x9`, expected JS `1`
- `hlChecks=5`, expected hidden tag/localName/width/height plus public width check
- `jsIdentity=0x9`, expected JS `1`
- `jsPublicMark=0x59`, expected JS `11`
- `jsWidth=0x1401`, expected JS `640`
- `jsHeight=0xB41`, expected JS `360`

This proves the one-pointer/no-wrapper smoke shape works for ordinary object
identity, F# hidden metadata, and JS-visible mutations. It does not yet lower
real F# records/DUs from CPS or run real layout against the browser document.

## Current Compiler-Owned Lowering Smoke

`FSharpLayoutCompiler --run-shared-dom experiments/fcs-renderer/src/SharedDomLowering.fs`
now parses normal F# record/DU syntax through CPS and lowers it into the same
hidden-slot representation:

- `DomNode` record construction allocates one ordinary JS object with
  `obj_create_default`.
- `width`/`height` store JS Smis in hidden slots and untag back to raw integers
  for F# arithmetic/comparison.
- `kind = ElementNode "div"` does not allocate a separate wrapper for
  `NodeKind`; it writes the projected DU tag/case fields onto the `DomNode`
  object.
- `node.width <- node.width + 1L` compiles to hidden-slot load, raw integer
  arithmetic, and hidden-slot store.
- `match node.kind with ...` compiles to a hidden projected-DU tag read and
  case checks.

Observed result:

```text
shared-dom-lowering input=experiments/fcs-renderer/src/SharedDomLowering.fs result=1 0x1
```

This is still a first slice, not complete F# lowering: record type selection is
currently field-name based, direct DU case construction is supported for
projected record fields, and match lowering is only implemented for
union-valued record fields.

## Current JS-Created DOM Object Smoke

`FSharpLayoutCompiler --run-shared-dom-api experiments/fcs-renderer/src/SharedDomApiLayout.fs`
now runs the shape closest to the target browser boundary:

- JS creates `globalThis.__domRoot` as an ordinary DOM/API object and keeps
  `globalThis.__domSame` as an identity alias.
- The compiler harness installs the hidden `DomNode`/`NodeKind` representation
  view on that same object.
- Compiled F# runs `layout node` where `node` is the JS-created object pointer
  typed as `DomNode` by the compiler.
- F# matches `node.kind`, mutates `node.width` and `node.height`, and the JS
  object remains the only DOM node object involved.
- JS verifies the result through methods on that same object:
  `getLayoutWidth()` and `getLayoutHeight()`.
- Those JS-visible methods are real function objects installed on the DOM
  object. Their implementation is runtime/compiler-owned and reads the hidden
  `DomNode.width`/`DomNode.height` slots internally. JS source does not receive
  hidden-slot ids and does not call hidden-slot builtins.
- There is no public `layoutWidth`/`layoutHeight` mirror on this smoke path.

Observed result:

```text
shared-dom-api setup=0x9 expected=0x9
shared-dom-api layoutResult=1 expected=1
shared-dom-api jsVerify=0x9 expected=0x9
shared-dom-api=ok input=experiments/fcs-renderer/src/SharedDomApiLayout.fs object=globalThis.__domRoot
```

This is still only a narrow DOM API method smoke. The next step is installing
the methods/accessors on a minimal `Window`/`Document`/`Element` surface instead
of hand-building one object in the harness.

## Current Document-World Prototype Smoke

`FSharpLayoutCompiler --run-document-world experiments/fcs-renderer/src/DocumentWorldLayout.fs`
now runs a wider end-to-end prototype for the proposed browser boundary:

- The harness installs `Window`, `Document`, `Node`, `Element`, and `Text`
  prototype objects in the JS heap. DOM API methods/accessors live on those
  prototypes, not as per-object smoke methods.
- JS creates `window`, `document`, `document.body`, elements, and a text node
  through the prototype-backed surface.
- The compiler-owned `appendChild` implementation attaches the hidden F#
  `DomNode`/`NodeKind` view to the same child object, maintains parent,
  first-child, last-child, next-sibling, and dirty hidden fields, and returns
  the child. JS source sees no hidden-slot ids.
- JS appends two element children and one text node, writes `textContent`
  through a prototype accessor backed by the hidden text slot, removes/reappends
  one child, and reappends an existing child to test same-parent reparenting.
- Compiled F# runs `documentTick document.body`. The first tick recursively
  walks the null-terminated sibling chain, drains deterministic input/fetch
  counters from hidden slots, writes layout fields on the same objects, and
  emits four display-list rects. The second tick observes the clean dirty flag
  and returns zero.
- The emitted rect display list is translated to `Renderer.Cmd` values, rendered
  through `../renderer`'s `Raster` backend, written as a PPM framebuffer, and
  checked at representative pixels.
- JS verifies object identity, sibling/parent links, prototype identity,
  textContent accessors, remove/reappend ordering, hook counters, and layout
  reads through JS-visible methods on the same heap objects.
- The smoke injects deterministic input and fetch completion hooks. The input
  event points at the same `document.body` object. The fake fetch response body
  is a host buffer-chain view descriptor (`chainId`, `offset`, `byteLength`);
  no response bytes are copied into the GC heap.

Observed result:

```text
document-world setup=0x9 expected=0x9
document-world bodyInit=0x137B0 object=globalThis.__domRoot
document-world mutate=0x9 expected=0x9
document-world layoutResult=4 expected=4 rects=4
document-world cleanTickResult=0 expected=0
document-world jsVerify=0x9 expected=0x9
document-world prototypes window=0x12D28 document=0x12C08 node=0x12BA8 element=0x12C68 text=0x12CC8
document-world displayBase=0x560000000000 displayBytes=65536 svg=experiments/fcs-renderer/out/document-world.svg
document-world rendererVerify=true rendererPpm=experiments/fcs-renderer/out/document-world.renderer.ppm size=320x204
document-world=ok input=experiments/fcs-renderer/src/DocumentWorldLayout.fs
```

The emitted SVG and renderer-backed PPM currently contain a 320x204 root rect
plus three child rects. This is still a prototype, not real layout: the DOM
prototypes are installed by the smoke harness rather than baked into a base heap
image, scripts and microtasks are still driven by the harness before layout, the
deterministic input/fetch hooks are counters rather than real scheduler rings,
the renderer leg is not yet wired into the real browser app/window loop, and the
real engine files still require much broader F# lowering.

## Trace-Backed Document Vertical

`FSharpLayoutCompiler --run-document-world-trace experiments/fcs-renderer/src/DocumentWorldLayout.fs`
extends the same prototype with a deterministic main-resource fetch trace:

- The harness stores fixture HTML in two immutable host byte segments and gives
  document-world only a JS-visible `{ kind, chainId, offset, byteLength,
  immutable }` body descriptor. The bytes are not copied into the JS/F# GC heap.
- A tiny trace parser in the harness decodes that host chain, extracts body text
  and one `<script>`, appends the text and parsed script node through the DOM
  API, then executes the fetched script with the existing JS compiler/runtime.
- The fetched script creates more DOM nodes through `document.createElement`,
  `document.createTextNode`, and `document.body.appendChild`. Those nodes are
  the same dual-representation heap objects read by compiled F# layout.
- The compiled F# `documentTick` drains the deterministic hook counters, walks
  the resulting four-child DOM tree, emits five display-list rects, and the
  harness renders that display list through `../renderer` to a PPM framebuffer.

This is deliberately still trace/harness driven. It proves the vertical shape
from fetched bytes to JS mutation to F# layout to renderer output, but not a real
HTML parser, scheduler ring, streaming fetch body, or browser window render loop.

## Document-World HTML/CSS Parser Prototype

`FSharpLayoutCompiler --run-document-world-css-trace experiments/fcs-renderer/src/DocumentWorldLayout.fs`
keeps JS compilation managed but moves the toy HTML/CSS parsing step into
compiled document-world F#:

- The trace fixture contains body text, one `<style>` block, and one `<script>`.
  The harness still supplies the source string from the immutable host chain,
  but compiled F# does the toy parsing with document-world string intrinsics.
- The F# parser allocates the parsed text/style/script nodes directly as shared
  JS/F# heap objects with the normal `Element`/`Text` prototypes and hidden
  `DomNode` slots.
- After parsing, compiled F# returns `NeedScript` (`7001`). The harness reads
  the parsed script node's hidden `text` slot, executes that source in the same
  JS heap, clears/resumes, then calls F# layout. The intended body-level
  `pendingScript` queue slot is present but currently reads back `undefined`,
  so it is tracked as a follow-up bug.
- The F# CSS parser recognizes one `.card` rule shape and stores computed rule
  values in shared hidden slots. After managed JS compilation/execution, the
  script-created `article` is matched through `classList.add("card")`.
- `style` is currently a same-object view: `scriptBox.style === scriptBox`, and
  `style.width`/`style.height`/`style.backgroundColor` are ordinary public
  properties on that heap object. Compiled F# reads those public properties
  during cascade/layout and applies them as inline style over the parsed class
  rule.
- The renderer output verifies that the script-created card receives the inline
  CSS width/height/background color.

This is intentionally not full grammar coverage. It now exercises a single
parser-blocking pause/resume, but still uses the harness for JS execution and
does not drain microtasks from compiled F#; full parser scheduling, CSSOM
objects, `insertRule`, and incremental invalidation remain future work.
