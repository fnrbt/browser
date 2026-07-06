# Next Phase: Document World Prototype

Goal: move from isolated shared-object smokes to a minimal document world where
the F# browser kernel owns the document driver, JS scripts run in that world,
both languages mutate the same DOM objects, and layout emits a display list.

Status: the expanded prototype command exists and passes:

```bash
dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --run-document-world \
  experiments/fcs-renderer/src/DocumentWorldLayout.fs \
  experiments/fcs-renderer/out/document-world.svg
```

It proves one JS-created window/document/body/element/text-node graph,
prototype-installed compiler-owned DOM methods/accessors, F# hidden
representation fields on the same objects, JS mutation before layout,
null-terminated recursive sibling traversal, remove/reappend ordering, F#
layout mutation, dirty clean-tick behavior, display-list output, and
deterministic input/fetch hook counters drained by the compiled F# tick. The
remaining phase work is moving the prototype surface into a base heap image,
moving script/microtask draining into the compiled F# document tick, replacing
fake hook counters with real scheduler rings, and expanding F# lowering enough
for the real engine files.

## Phase Outcome

The next phase should end with one command that:

1. Hydrates the real JS heap/JIT runtime.
2. Installs a minimal `Window`/`Document`/`Element`/`Text` API surface.
3. Creates one document world root in the shared heap.
4. Runs a JS script in that world, for example:

   ```js
   document.body.appendChild(document.createElement("div"));
   document.body.firstChild.textContent = "hello";
   ```

5. Runs compiled F# layout over the same DOM objects.
6. Emits a small display list.
7. Verifies from JS that DOM identity is unchanged and DOM API methods read the
   same representation that F# layout used.

This should prove the real boundary: JS and F# share document state; .NET only
provides host resources and scheduling.

## Work Items

1. Move DOM schema out of ad hoc smoke code. Initial slice done.

   Create a small shared descriptor for `DomNode`, `NodeKind`, children,
   parent, text, layout box fields, dirty flags, and public DOM API names.
   The CPS lowerer and DOM API installation code must use the same descriptor.
   The current descriptor covers the smoke's child/parent/text/dirty/layout
   slots, public DOM names, prototype globals, and deterministic hook globals.
   It still needs the real document-world schema and a stable versioned
   descriptor for heap-image baking.

2. Replace public-property mirroring with DOM API accessors/methods. Initial
   slice done.

   The previous smoke mirrored `width`/`height` hidden slots into
   `layoutWidth`/`layoutHeight` properties. Replace this with JS-visible
   methods/accessors whose implementation reads hidden slots internally on the
   same object.
   The current smoke now installs JS-visible function objects and accessors on
   the shared prototypes. Their runtime/compiler-owned bodies read hidden slots
   internally; JS source does not receive hidden-slot ids.

3. Add a minimal DOM factory/API surface. Prototype smoke done.

   Implement enough of:

   - `document`
   - `document.body`
   - `document.createElement`
   - `appendChild`
   - `firstChild`
   - `textContent`
   - simple layout box accessors for verification

   These methods should allocate or mutate the shared heap DOM objects, not a
   host-side tree.

   Current support covers `window`, `document`, `document.body`,
   `document.createElement`, `document.createTextNode`, `appendChild`,
   `removeChild`, `firstChild`, `lastChild`, `nextSibling`, `parentNode`,
   `textContent`, `classList.add`/`contains`/`remove`/`toggle`, a same-object
   `style` view for public inline style properties, and layout/hook verification
   methods. It is installed by the smoke harness as prototype state, not yet by
   real constructors or a base heap image.

4. Compile a natural F# layout function over that object graph. Initial
   recursive sibling traversal done.

   Use normal F# style:

   ```fsharp
   let rec layout node =
       match node.kind with
       | ElementNode tag ->
           ...
       | TextNode text ->
           ...
   ```

   The current source uses normal `let rec`, direct recursive calls, child
   traversal through `nextSibling`, a real `node = null` end check, direct field
   get/set, and pattern matching for both element and text node cases.

5. Emit a display list from F# layout. Expanded smoke done.

   The current smoke writes to the existing fixed display-list ABI, translates
   that output to `Renderer.Cmd`, and verifies a `../renderer` raster
   framebuffer. The next version should replace the temporary ABI with the real
   document world's display-list sink and wire that sink into the browser
   app/window render loop.

6. Add JS/F# callable exports only where behavior requires them.

   JS should be able to call exported compiled F# functions through real JS
   function objects. F# should be able to call JS callbacks through the JS call
   protocol. Do not use cross calls for hot DOM field access.

7. Add fake host hooks after the document skeleton works. Prototype skeleton done.

   The current smoke uses deterministic in-process hook objects/counters for:

   - input event injection
   - fetch completion injection
   - immutable host buffer-chain handles
   - trace-backed main-resource HTML delivery
   - document-world toy HTML/CSS parsing for one trace fixture

   The fake fetch body is a JS-visible view object containing only host-chain
   metadata. It intentionally does not copy bytes into the shared GC heap. The
   trace smoke decodes fixture HTML from immutable host segments, executes the
   fetched script, then runs compiled F# layout over the mutated shared DOM. The
   CSS trace now also has compiled F# parse a tiny text/style/script grammar,
   return a one-script `NeedScript` pause, resume after the harness executes
   the parsed script-node source, apply one CSS rule shape in document-world,
   and consume JS `classList` plus inline `style` mutations from the same heap
   objects. Real scheduler rings, streaming fetch/body integration, a working
   body-level pending-script queue, full parser-blocking scheduling, full CSSOM
   objects, and full HTML/CSS grammar coverage remain future work.

## Success Criteria

- One JS-created DOM object graph is the only DOM graph.
- F# layout sees the same objects as records/DUs.
- JS DOM API methods/accessors read fields written by F# without mirror
  properties or wrapper objects.
- JS mutating DOM before layout changes what F# layout reads.
- F# layout dirtying layout state changes what JS API methods read afterward.
- The command emits a visible display-list/SVG smoke output.
- CPS is used only by the offline compiler path. The runtime path loads heap
  images and machine code.

## Non-Goals For This Phase

- Full HTML parsing.
- Full CSS cascade/layout.
- Real network scheduling.
- Media decode.
- Complete F# language lowering.
- Production snapshot format changes.

Those come after the document-world prototype proves that the boundary is correct.
