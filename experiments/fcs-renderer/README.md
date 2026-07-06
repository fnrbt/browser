# CPS HighLang Renderer Experiment

This branch keeps CPS out of the browser/runtime path.

- `FSharpLayoutCompiler` is an offline compiler. It parses normal F# source, lowers the currently supported syntax into HighLang, runs HighLang optimization plus the existing CPS/LowIR/codegen pipeline, and writes a machine-code artifact.
- `LayoutRunner` is a runtime-side loader. It has no CPS package dependency. It maps the temporary display-list page, loads the artifact bytes into the existing JIT allocator, calls the compiled `render` entrypoint, writes an SVG from the display list, and also submits the display list through `../renderer`'s raster backend as a PPM framebuffer.

There is no DOM command ring and no fixed shared-DOM arena in this experiment. The intended path is a single JS heap object graph that compiled F# and JS both operate on directly. Public DOM/Web API behavior stays on normal JS properties/prototypes; F# representation details use hidden slots on the same objects.

See `SHARED-HEAP-DOM.md` for the shared object contract,
`DOCUMENT-WORLD-DESIGN.md` for the target browser/document architecture, and
`NEXT-PHASE.md` for the next experiment phase.

`LayoutRunner --dual-rep` is a runtime smoke test for that contract. It boots the
real JS heap/JIT, creates one ordinary JS object, then runs a compiled HighLang
fragment that treats the same pointer as the F# representation view:

- JS creates `globalThis.__dualNode` as a normal object and keeps an identity alias.
- HighLang reads that JS object with `obj_get_by_val`.
- HighLang writes F#-style representation metadata into hidden slots on that same object.
- HighLang writes normal JS-visible layout properties with `obj_set_by_val`.
- JS later reads identity and public properties from the same object.

This is not yet CPS-lowered real layout code, but it exercises the key no-wrapper
representation shape against the actual JS heap and builtin registry.

Current artifact/display ABI:

- Artifact magic: `CPSRND3\0`
- Header: `displayBase:int64`, `displayBytes:int64`, `codeLength:int64`
- Code payload: raw native bytes for the generated `render` program entry
- Display op size: 64 bytes
- Rect op slots: `kind, x, y, w, h, r, g, b`

`src/DemoLayout.fs` exercises F# parsing, HighLang/CPS/codegen, and display-list output. It intentionally does not model DOM data. The real work is compiling the existing engine files and lowering their F# records/DUs/options/lists onto the shared JS heap shape.

`src/SharedDomLowering.fs` is the first normal-F# shared-heap lowering smoke. It
uses a mutable `DomNode` record with a `NodeKind` DU field:

- record construction allocates one ordinary JS heap object with `obj_create_default`
- scalar F# fields store JS Smis in hidden slots and untag on field reads
- a DU-valued record field projects the DU tag/case fields onto that same object
- `node.width <- ...` lowers to hidden-slot mutation
- `match node.kind with ...` lowers to hidden tag reads and branch checks

This is still a narrow slice: record type selection is field-name based, DU field
projection handles direct case construction, and match lowering currently targets
union-valued record fields. It is enough to prove the compiler can own the
representation instead of hand-written HighLang doing it.

`src/SharedDomApiLayout.fs` is the next smoke for the intended browser shape:

- JS creates `globalThis.__domRoot` as the DOM/API object and keeps an identity alias.
- The compiler harness attaches the hidden `DomNode`/`NodeKind` representation
  view to that same object.
- Compiled F# runs `layout node` with that object pointer as the `DomNode`.
- F# reads `node.kind` and writes `node.width`/`node.height` as hidden-slot
  representation fields.
- JS verifies object identity and reads the layout result through methods on
  the same object. Those methods read the hidden representation slots directly;
  there is no public `layoutWidth`/`layoutHeight` mirror in this smoke.

`FSharpLayoutCompiler/DomSchema.fs` owns the experiment's shared slot/name
descriptor. JS-visible DOM methods are installed as function objects backed by
runtime/compiler-owned code; JS source does not receive hidden-slot ids or call
hidden-slot builtins directly.

`src/DocumentWorldLayout.fs` is the current end-to-end document-world prototype:

- JS installs minimal `Window`, `Document`, `Node`, `Element`, and `Text`
  prototypes with `document.body`, `document.createElement`, and
  `document.createTextNode`.
- The compiler harness attaches the F# `DomNode`/`NodeKind` view to the same
  JS heap objects with hidden representation slots.
- JS mutates the document through ordinary-looking DOM calls:
  `document.body.appendChild(el)`, `document.body.removeChild(el)`, and
  `el.textContent = "hello"`. The current smoke appends two elements plus a
  text node, removes/reappends one child, and reappends an existing child to
  test same-parent reparenting.
- DOM child, parent, sibling, text, and dirty state lives in hidden slots on the
  same objects. JS reads through prototype accessors/methods; JS source never
  reads hidden slots or slot ids.
- Compiled F# runs `documentTick document.body`, drains deterministic
  input/fetch counters from hidden slots, recursively walks the null-terminated
  sibling chain, writes layout fields on the same objects, emits four
  display-list rects, then returns zero on a clean second tick.
- The smoke also injects deterministic input/fetch hook objects. The fake fetch
  body is a host-chain view descriptor, not copied response bytes in the GC heap.
- The document-world smoke translates its display-list rects to `Renderer.Cmd`,
  renders them with `../renderer`'s raster backend, writes
  `out/document-world.renderer.ppm`, and asserts representative framebuffer
  pixels. This does not yet run inside the real browser app/window loop.
- `--run-document-world-trace` adds a trace-backed main-resource vertical: the
  harness stores fixture HTML as immutable host byte segments, passes only a
  host-chain view descriptor through the fetch hook, parses text plus one script
  from that trace resource, executes the fetched script in the same JS heap, then
  runs compiled F# layout and renderer raster verification.
- `--run-document-world-css-trace` moves the toy HTML/CSS parsing into compiled
  document-world F#: the trace HTML source is installed on `document.body`, F#
  parses body text, one `<style>`, and one `<script>` node into the shared heap,
  returns a `NeedScript` pause, the harness executes the parsed script-node
  source in the same JS heap, and then F# cascade/layout resumes. JS mutates
  `classList` and same-object `style` public properties, and F# reads those
  properties from the shared object. Inline style overrides the parsed `.card`
  rule in the rendered card size/color. The body-level `pendingScript` slot is
  present but currently reads back `undefined`, so this smoke uses the parsed
  script node's `textContent` as the script queue source.

The compiler also has a scan mode that reports which CPS syntax cases the real engine uses:

```bash
dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --scan \
  engine/MutableDom.fs \
  engine/Style.fs \
  engine/CssParser.fs \
  engine/Cascade.fs \
  engine/IncrementalLayout.fs
```

Example:

```bash
dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  experiments/fcs-renderer/src/DemoLayout.fs \
  experiments/fcs-renderer/out/smoke-layout.mc

dotnet run --project experiments/fcs-renderer/LayoutRunner/LayoutRunner.fsproj -- \
  experiments/fcs-renderer/out/smoke-layout.mc \
  experiments/fcs-renderer/out/smoke-layout.svg

dotnet run --project experiments/fcs-renderer/LayoutRunner/LayoutRunner.fsproj -- \
  --dual-rep

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --run-shared-dom \
  experiments/fcs-renderer/src/SharedDomLowering.fs

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --run-shared-dom-api \
  experiments/fcs-renderer/src/SharedDomApiLayout.fs

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --run-document-world \
  experiments/fcs-renderer/src/DocumentWorldLayout.fs \
  experiments/fcs-renderer/out/document-world.svg

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --run-document-world-trace \
  experiments/fcs-renderer/src/DocumentWorldLayout.fs \
  experiments/fcs-renderer/out/document-world-trace.svg

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --run-document-world-css-trace \
  experiments/fcs-renderer/src/DocumentWorldLayout.fs \
  experiments/fcs-renderer/out/document-world-css-trace.svg

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --benchmark-render \
  experiments/fcs-renderer/src/CpsOptimizationBench.fs \
  3

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --benchmark-render \
  experiments/fcs-renderer/src/CpsOptimizationBigBench.fs \
  3

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --benchmark-render \
  experiments/fcs-renderer/src/FSharpHtmlParserBench.fs \
  3

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --benchmark-fsharp-runtime \
  experiments/fcs-renderer/src/FSharpHtmlParserRuntimeBench.fs \
  1000

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --benchmark-document-world \
  experiments/fcs-renderer/src/DocumentWorldLayout.fs \
  3

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --benchmark-dotnet-parsers \
  100

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --scan \
  engine/Dom.fs \
  engine/ParserCombinators.fs \
  engine/HtmlParser.fs \
  engine/CssParser.fs

dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --dump-hl \
  experiments/fcs-renderer/src/FSharpHtmlParserBench.fs
```

CPS optimization measurements and follow-up work are tracked in
`CPS-OPTIMIZATION-TRACKER.md`. Benchmark output includes `off`,
individual pass rows, `structural`, `cps-all`, `lowir-inline`,
`lowir-cleanup`, and `all` so pass interactions stay visible. `lowir-inline`
is an unsafe opt-in experiment; it is not part of `all`.

`src/FSharpHtmlParserBench.fs` remains a parser-shaped compile/size benchmark.
The real parser runtime yardsticks are now `src/FSharpHtmlRealParserBench.fs` and
`src/FSharpCssRealParserBench.fs`: they compile the managed parser sources through
CPS to CPS and compare token counts / recursive DOM-CSS shape checksums against
`--benchmark-dotnet-parsers`. HTML real-parser CPS entries should include
`engine/Dom.fs`, `engine/ParserCombinators.fs`, and then `engine/HtmlParser.fs`
so DOM union cases and parser state helpers are available. CSS real-parser CPS
entries should include `engine/ParserCombinators.fs` before
`engine/CssParser.fs` so parser state helpers are compiled instead of becoming
free variables.

`src/FSharpHtmlParserRuntimeBench.fs`, `src/FSharpCssParserRuntimeBench.fs`,
`src/FSharpHtmlParserFlatRuntimeBench.fs`, and
`src/FSharpCssParserFlatRuntimeBench.fs` are still useful scanner microbenchmarks.
The real parser rows are now the primary yardstick. CPS matches the managed
parser checksums on the full HTML/CSS fixtures. HTML real-parser CPS entries
must include `engine/Dom.fs`, `engine/ParserCombinators.fs`, and
`engine/HtmlParser.fs`; CSS entries must include `engine/ParserCombinators.fs`
before `engine/CssParser.fs`. Normal F# records now lower through F# aggregate
constructors, normal F# DUs/options lower through SMI-tagged F# aggregate
constructors, F# arrays lower through fixed-array constructors, and F# lists
lower as proper nil/cons cells. Shared document-world
`DomNode` objects still use the JS/F# hidden-slot heap ABI; remaining runtime
cost is dominated by collection conversion round trips and remaining parser hot
loops.
