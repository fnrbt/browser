# Removing the DOM ring path and ThinDomRuntime (DOM migration, step 3)

Step 3 of the plan in `docs/DOM-BINDINGS-DESIGN.md`: "Delete the ring path and
`ThinDomRuntime.fs` once the VM path covers what it covered; the gates move to
`--engine=vm`." This document lists what still depends on the two, what the VM path
lacks to replace them, and an ordered set of removals with the gates for each. Nothing
is removed yet. Inventory taken on `vm-pages` at 720eb871 (2026-12-06); line numbers are
from that commit.

Terms. The *ring path* is the default engine: the page's JavaScript runs in the VM, the
DOM lives in .NET (`MutableDom` in the app process), and JavaScript reaches it through
the DOM command ring (`DomRing`, `DomRingLayout`, `HostDom`, `app/src/DomCommandRing.fs`)
and the managed bridge (`app/src/BrowserDomBridge.fs`). The *VM path* is `--engine=vm`:
the rendering engine and the DOM run in the VM, with the bindings in `engine/dom/`.
`ThinDomRuntime.fs` is the QuoteLang DOM surface; one quotation (`domGlobalsQuotation`,
ThinDomRuntime.fs:73) serves both paths through a provider argument
(`thinDomGlobalsQuotation` :5397 passes `undefined`, `vmDomGlobalsQuotation` :5403 passes
the VM operations table) and branches on `vmMode` throughout.

The .NET build of `engine/` is not part of this: it stays as the development build and
correctness oracle (CLAUDE.md, "The VM boundary"). What goes is the .NET *DOM for pages*,
not the .NET layout engine.

## 1. What depends on them

### The command ring (ring path only)

| Piece | Lines | Users |
|---|---|---|
| `compiler/QuoteLang/DomRing.fs`, `DomRingLayout.fs` | 95, 85 | ThinDomRuntime (ring mode), `Compile.fs` marker lowering (3447-3998) |
| `compiler/QuoteLang/HostDom.fs` | 116 | ThinDomRuntime; `BrowserNetworkRuntime.fs` 10, 2942, 3021 (`nodeForHandleCallback` in `ringEventDispatchQuotation`); `js/Program.fs` `dom-script-did-load` thunk (60, 750, 1129-1146, 1259-1264). Some markers are also used by the VM path (below) |
| `compiler/QuoteLang/HostCanvas.fs` | 18 | Marker lowering only; no quotation calls it (canvas 2D is a stub on the ring, NotSupported on the VM) |
| `app/src/DomCommandRing.fs` | 725 | BrowserApp (`flushIfPending` 1893, `formValueReader/Writer` 4993-4997), DomFixtureTests, ChromeTests 2378 |
| JS engine: `dom_ring_*`, `dom_weak_*` builtins | | `js/Runtime/Builtins.fs` fixed regions 655-680 (`domRingMemoryOk`), weak-table constants in the collector 2817-2823, the weak-table cleaner in the nursery collection 3707-3746, builtins 8529-8694; `js/Compile/Compile.fs` 7497-7505; `compiler/IR/BuiltinMetadata.fs` 297-301, 332-333, 375-379, 410, 664 |
| `engine/host/InteractiveWindow.fs` 256 | | `getCanvasFramebuffers`, Windows target only |

### BrowserDomBridge.fs (6099 lines): split, not deleted

Ring only: `ModernDomContext` and the `modernDom*` DOM primitives (about 3602-4640),
canvas (4642-4850), `registerModernDomPrimitiveBuiltins` (4871-5005),
`registerThinDomPrimitiveBuiltins` (5006-5088), thin-DOM install (5089-5128),
`installModernDomCore` / `ForTest` (5233-5364), `applyInlineScripts` to the end
(5365-6099: click / key / focus / host event dispatch, `navigateFragmentInJs`), the
`*Callback` mutables (28-57), `installThinDomProbe` (1653-1660).

Shared with the VM path (must move to a module of their own): console and network log
(361-510), timers (611-1300), shared-buffer builtins (1361), the QuoteLang thunk table
and runtime snapshot (1500-1640, 5147-5164; `browserRuntimeThunkLabels` 1574 is used by
`Main.fs` 533 and `EngineVm.fs` 20), fetch / XHR / WebSocket / WebRTC install
(1610-1622, 2266-2406), the event loop (2285-2344), bridge state (1969-2145), the sweeps
of network / image / media / RTC completions into the event ring (2496-2981; this is the
SharedMemory *event* ring, not the DOM command ring), tick and work queries (2981-3163),
the ring-event builtins (3202-3260), window primitives (4852-4870, whose `modernDom*`
helpers 3811-3949 serve both paths through `vmWindowState`), VM window commands and
`installVmBrowserRuntime` (5166-5231). `prepareRuntimeSnapshot` sets a .NET DOM root
with `setModernDomContext` (5156). Users on the VM side: `EngineVm.fs` (20, 89, 96,
292-423, 476, 517, 535, 565-611, 670), `EngineVmHost.fs` 212, `EngineDocumentProtocol.fs`
54-105, `EngineDocumentSession.fs` 27-31, `EngineNativeClient.fs` 67-171,
`EngineDocumentWorker.fs` 131, 208, 219, `EngineVmTests.fs`. `EngineVm.fs`'s
`dotNetCheckpoint` / `ActivateDotNet` / `activateDotNetWorld` (291-292, 376-379, 409-423,
620) exist only so both paths can share a process.

### ThinDomRuntime.fs (5746 lines): still used by the VM path

`installVmBrowserRuntime` (BrowserDomBridge.fs 5200-5231, called from `EngineVm.fs` 476)
runs the thunks `quotelang-vm-dom-install` and `quotelang-element-interfaces-install`. What
the VM gets from them:

1. Callbacks on the VM operations table (ThinDomRuntime.fs 5109-5133): `initializeNode`
   and `record` (VmDom.fs 545-548 throws without them), `executeScript`,
   `executePageScript`, `executeModuleScript`, `takeResolvedModules`, `sampleIntersections`,
   `noteUncaught`, `applyMediaState`, `checkpoint`, `navigationPending`, `teardown` (called
   from VmEntry.fs 556, 561, 566, 768, 875, 890, 924, 1056).
2. The runtime context slot `domState` (set at 5110, and only there), which the network,
   turn and promise runtimes read to find the operations table
   (BrowserNetworkRuntime.fs 1343, 2169; BrowserVmTurnRuntime.fs 61, 66;
   BrowserPromiseRuntime.fs 194, 209), and `__vmTurn` on the timer state (5111).
3. Globals engine/dom does not create: `window`, `self`, `top`, `parent` (5012-5026);
   `document` setup (5041); `location` (5187), `history` (5208), `screen` (5220),
   `navigator` (5250); `localStorage` / `sessionStorage` (in memory, `createStorageObject`
   4378), `caches`; `alert`, `confirm`, `prompt`, `open`, `close`, `print`, `focus`, `blur`,
   `stop`, `atob`, `btoa`, `structuredClone` (identity), `crypto`, `trustedTypes`,
   `matchMedia`, `innerWidth` / `innerHeight`, `scrollTo` / `scroll` / `scrollBy`,
   `document.fonts`, `customElements`, `NodeFilter`, `getComputedStyle` (5255-5393).
4. Interface objects engine/dom extends but does not own (`Binding.defineInterface` reuses
   an existing global unless it is in Install.fs `owned`): `EventTarget`, `Node`,
   `Element`, `HTMLElement`, `HTMLUnknownElement`, about 30 `HTML*Element`, `Image`,
   `Audio`, `DocumentFragment`, `ShadowRoot`, `Document`, `DOMParser`, `ImageData`,
   `MediaSource`, `MediaError`, `SourceBuffer`, `IntersectionObserver(Entry)` (5308-5386),
   and `elementInterfacesQuotation` (5449-5744: the per-tag interfaces and
   `__browserElementPrototypes`). Install.fs `shadowedDocumentMembers` (38-42) deletes
   QuoteLang's own document properties so the F# prototype members show; Install.fs
   463-469 keeps the surface's `URL.createObjectURL` for MediaSource.
5. Node insertion and removal (custom element reactions included) are still QuoteLang
   node methods that F# members call (`Binding.callWith`, Binding.fs 338-343; Observers.fs
   4; Types.fs 149).
6. HostDom markers on the VM path: `urlParse` (1709), `navigate` / `history` (4742-4791,
   delivered as `VmWindowCommand`, BrowserDomBridge.fs 3909-3949), `scrollTo` / `scrollBy`
   (4815-4820), the `media*` markers (1943-2147), `takeResolvedModules` (5105); their
   builtins are registered for the VM in `registerWindowPrimitiveBuiltins` (4852-4870)
   and the MSE registrations (5212-5217).

### Tests and gates on the ring path

| Suite | Path |
|---|---|
| `--test`: sim, storage, jsruntime | neither (layout or JS runtime only) |
| `--test`: chrome (default), dom-fixture | ring |
| `--dom-fixture-test`, `--thin-dom-diag` | ring (`installThinDomSurface`, `installThinDomProbe`, DomCommandRing) |
| `--chrome-jsruntime-test`, `--chrome-render-jsruntime-test`, `--chrome-shell-test`, `--webfont-async-test` | chrome part on the ring by default |
| every `--dombridge-*` (Main.fs 613-692) | ring (`installModernDomCoreForTest`, `pumpBridgeAsync`, the `__browserTestReport` runtime) |
| `tools/gc-stress-dom-gate.sh` | its four default suites are all ring suites |
| `--browse <url>` without `--engine=vm`, the headed browser by default | ring |
| `--engine-vm-*`, `--engine-native-services-test`, `--engine-document-worker-test`, `--engine-wasm-budget-test` | VM |
| `--build-runtime-snapshot` | both (compiles every thunk, `thin-dom-install` included) |
| `--engine-interactive-measure`, `--engine-interactive-worker dotnet` | measures the .NET engine |

## 2. What the VM path is missing

To replace the ring path (so it can be the only path):

- **The test runtime.** `__browserTestReport` is registered only by
  `registerBrowserPrimitiveBuiltins` (BrowserDomBridge.fs 5138, 5495); the VM never
  installs it, and most `--dombridge-*` tests report through it. The dombridge, chrome
  and dom-fixture suites need VM versions (or VM drivers), as `--engine-vm-dom-test`
  already is for the pages it covers.
- **Default engine.** `BrowserApp.fs` takes the ring path when `App.EngineVm.isRequested`
  is false (1365 `loadContent`, 2620-2630 navigation) and keeps a second implementation
  of every interaction for it (input dispatch 2207-2230 and 2357, fragment navigation
  2735-2741, managed DevTools 2690-2693, tab save / restore 3025-3080, pump and frame
  loops 4051-4062, 4549-4684, 5221-5256, layout / style contexts 1907-1908, form values
  4993-4997). The VM path has its own for each; the gap is only that it is not the
  default.
- **Engine image in every build.** `--engine=vm` falls back to .NET without the engine
  image (`-p:EngineSnapshot=true`). As the only path, the image must be built by the
  default build, or the fallback must go and its absence be an error.

To replace ThinDomRuntime on the VM path (everything in section 1, "ThinDomRuntime"):

- The operations-table callbacks and the `domState` slot, in F# (VmEntry / engine/dom).
- Window and its members, Location, History, Navigator, Screen, Storage (persistent
  storage is a separate gap: today both paths keep it in memory), `matchMedia`,
  `getComputedStyle`, `structuredClone` (a real one), `crypto`, `atob` / `btoa`, from the
  IDL through bindgen.
- `Node`, `Element`, `HTMLElement`, `Document`, `DocumentFragment`, `ShadowRoot`,
  `EventTarget` owned by F#, with insertion and removal (and custom element reactions)
  in F#; the per-tag HTML element interfaces generated (`div` → `HTMLDivElement` and so
  on, as the design specifies).
- Media and MSE, `DOMParser`, `ImageData`, `Image` / `Audio`, `IntersectionObserver`.
- The HostDom markers the VM still uses (urlParse, navigate / history, scroll, media,
  module resolution) as host calls of engine/dom.
- TextEncoder in F#: `app/src/TextCoding.js` still provides it on the VM (engine/dom
  has TextDecoder only). `IntersectionObserver.js` already does nothing on the VM.

Not gaps (same on both paths today): fetch / XHR / WebSocket / WebRTC, wasm, images,
storage (in memory on both), canvas 2D (a stub on the ring, NotSupported on the VM).

The IDL audit (`~/Dev/browser-rec/idl`: gen.js, filter.js) measures the F# surface; run
it at each step of phase C below.

## 3. Ordered removals

Each step is one or more commits on a branch, gated before it merges. "Full gates" is
the set every change runs: build (with the engine image), `--test`, suspension
conformance on both tiers, `--engine-vm-dom-test` plain and with
`JS_GC_STRESS=4096 JS_GC_POISON=1`, the VM lifecycle / replay / sibling / wire suites,
the DOM stress gate, `--browse` lobste.rs and react.dev, the lang-name gate. Baselines
change only where a step says so, and the step records the new numbers in CLAUDE.md.

### Phase A: the gates and the default move to the VM (nothing deleted)

A1. **Test runtime on the VM.** Install the `__browserTestReport` runtime in
`installVmBrowserRuntime` behind the same switch; give `--dombridge-*`,
`--chrome-jsruntime-test`, `--dom-fixture-test` an `--engine=vm` mode (a VM document
per test, as EngineVmTests does). Record which tests fail on the VM: that list is the
work of phase C as far as tests see it.
Gates: full gates; every converted suite run on both paths, the VM numbers recorded.

A2. **DOM stress gate on the VM.** `tools/gc-stress-dom-gate.sh` runs the VM versions of
its suites (keep the ring suites in it until B1). Gates: the stress gate at 65536 and
4096 against the unstressed VM runs.

A3. **VM by default.** The engine image is built by the default build;
`--engine=vm` becomes the default and `--engine=dotnet` selects the ring until B1.
`--browse` and the headed browser default to the VM. Gates: full gates with the VM as
default; `--browse` lobste.rs, react.dev and the sites in `docs/STATUS.md`; headed
screenshots of lobste.rs and one form page.

**Status (2026-12-06): A1 and A2 done; A3 waits for the decision on the default engine.**
- The test runtime: `BrowserDomBridge.vmTestReportRuntime` installs `__browserTestReport` in a
  VM document's world. `--engine=vm` before a suite runs it on the VM:
  - `ChromeTests` routes `TestHelpers.createTestBrowser(WithUrl)`, the pumps,
    `waitForTestReport`, `globalString` and `renderContentToFb` to an in-process VM document
    (`EngineVm.Document.InWorld` reads its globals);
  - `DomFixtureTests` runs each fixture's script as the page's last parser script and its
    queries as a probe script in the page's world.
  - A fixture with a host action (ring tree / handle table) runs without it and says so; the
    command-ring applier test is not run on the VM.
- VM numbers (`--engine=vm`; ring numbers in CLAUDE.md):
  - `--dom-fixture-test` 9/13. Failing: modern quotelang dom handle mutation (custom element
    upgrade), generic css declaration, canvas through the primitive host boundary (these
    three fail on the ring too), thin dom ImageData RGBA8. The ring's failing "thin dom P1
    document API" passes on the VM.
  - `--dombridge-network-test` 17/19. Failing: fetch with immutable-buffer request bodies
    (header-less bytes), TextDecoder over UTF-8 byte views and streaming errors
    (RangeError: Invalid array length).
  - `--dombridge-surface-test` 37/50. Failing:
    - the parser external script loader callback (readyState `complete`, not set);
    - dynamic scripts (currentScript `null`);
    - created elements (custom element upgrade);
    - timer and Promise callbacks appending DOM (the tests look the node up in the ring's
      tree);
    - Range / Selection;
    - the media element bootstrap and autoplay contract (presentation modes), the MediaSource
      capability matrix and blob attach (`onsourceopen` handler);
    - Web Animations;
    - fetch request bodies (as above).
  - `--chrome-jsruntime-test`: chrome 51/61, jsruntime 473/473. Failing:
    - five render or input tests that read the browser's own content area, which on the VM
      is a blank ring page: chrome above content, viewport-height root, later style blocks,
      content click, embedded PDF;
    - web fonts async;
    - document.querySelector (a ring lookup);
    - the parser loader callback and timer DOM (as above);
    - img error on HTTP 404 (times out).
- `tools/gc-stress-dom-gate.sh` runs every suite on both engines (`GC_STRESS_DOM_ENGINES`,
  default `ring vm`) and compares each engine's stressed run with its own unstressed run.

### Phase B: delete the DOM command ring

B1. **App side.** Remove the non-VM branches of `BrowserApp.fs` (section 2, "Default
engine"), `app/src/DomCommandRing.fs`, the ring-only parts of `BrowserDomBridge.fs`
(section 1), `installThinDomSurface*` / `installThinDomProbe` and their tests, the ring
versions of the converted suites, `--engine=dotnet`, the `dotNetCheckpoint` /
`ActivateDotNet` coexistence in `EngineVm.fs`, and `--engine-interactive-worker dotnet`
(keep `--engine-interactive-measure` if it measures layout only). The `thin-dom-install`
thunk leaves the snapshot list. Gates: full gates on the VM; `--test` baselines restated
for the suites that are now VM suites; `--browse` and headed checks as in A3.

B2. **ThinDomRuntime's ring mode.** With no ring provider, `vmMode` is always true:
remove the ring branches of `ThinDomRuntime.fs` and `HostDom.nodeForHandleCallback` /
`hostHandleOfCallback` from `ringEventDispatchQuotation` (BrowserNetworkRuntime.fs 2942,
3021; check first which of its event types reach the VM). Delete `DomRing.fs`,
`DomRingLayout.fs`, `HostCanvas.fs` and their marker lowering in `Compile.fs`, and the
HostDom markers no VM code uses. Gates: full gates; the snapshot compiles every
remaining thunk; `tools/heavy.sh tools/output-hash.sh` for the HL tier and FCS rows
(unchanged; the runtime hash changes with the removed thunk).

B3. **JS engine.** Remove the `dom_ring_*` / `dom_weak_*` builtins and their metadata,
the fixed regions (`domRingMemoryOk`), the weak-table constants and the weak-table
cleaner in the nursery collection, and the `dom-script-did-load` thunk in `js/Program.fs`.
This touches the collector. Gates: full gates; `tools/gc-stress-gate.sh` at 4096, 16384
and 65536, with `GC_STRESS_VERIFY=0` at 4096 and 16384, and `GC_STRESS_FULL=4`;
`tools/gc-small-heap-gate.sh`; `tools/gc-store-lint.sh`; FCS sweep 0 WRONG; the
lang-name gate (its count must not rise).

B4. **Split BrowserDomBridge.** Move what remains (section 1, "Shared with the VM
path") to a module named for what it is (the browser's runtime host: timers, network,
console, event ring, snapshot thunks, window commands) and delete the file name.
Mechanical: `tools/output-hash.sh --compare` identical. Gates: full gates.

### Phase C: replace ThinDomRuntime on the VM path

Each step moves one area to engine/dom (bindgen + implementation modules), adds the
interfaces it now creates to `owned`, and deletes the QuoteLang code it replaces. Each
step: full gates, the IDL audit numbers in the commit message, the conformance and VM
DOM suites unchanged or better, and a `--browse` of lobste.rs and react.dev with no new
script errors.

C1. **Operations and `domState`.** The operations-table callbacks (section 1, item 1)
in F#; VmEntry sets the `domState` slot and `__vmTurn`. Then nothing on the VM calls
ThinDomRuntime per node or per turn.

C2. **Node, Element, Document, EventTarget, DocumentFragment, ShadowRoot owned by F#,**
including insertion and removal with custom element reactions (so `Binding.callWith`
into QuoteLang node methods goes), then the generated per-tag HTML element interfaces
replacing `elementInterfacesQuotation` and `__browserElementPrototypes`. Remove
`shadowedDocumentMembers` and the reuse branch of `Binding.defineInterface` once no
QuoteLang interface object remains. Extra gate: the custom elements and mutation
observer cases of the VM DOM suite, and the dom-fixture suite on the VM.

C3. **Window members.** Location, History (the navigate / history markers become host
calls of engine/dom), Navigator, Screen, Storage, `matchMedia`, `getComputedStyle`,
scrolling, `atob` / `btoa`, `structuredClone`, `crypto`, the dialogs and `open` /
`close` / `print` / `focus` / `blur` / `stop`, `document.fonts`, `NodeFilter`. Extra gate:
the navigation and history cases of `--engine-vm-lifecycle-test` and
`--engine-vm-replay-test`.

C4. **Media and the rest.** MediaSource / SourceBuffer / MediaError and the `media*`
markers, `Image` / `Audio`, `DOMParser`, `ImageData`, `IntersectionObserver(Entry)`
(`sampleIntersections` moves with it), `urlParse`, module resolution
(`takeResolvedModules`). TextEncoder in F#; delete `app/src/TextCoding.js` and
`app/src/IntersectionObserver.js` and the surface script list.

C5. **Delete.** `ThinDomRuntime.fs`, `HostDom.fs`, the thunks `quotelang-vm-dom-install`
and `quotelang-element-interfaces-install`, `registerWindowPrimitiveBuiltins` and the
MSE registrations that only served the markers, the `HiddenSlot` ids only
ThinDomRuntime used (check each), and the `owned` list. CLAUDE.md's "14 QuoteLang
installers" changes to the new count. Gates: full gates; the runtime snapshot size and
its build time recorded; the GC stress gate at 4096 (fewer installers change the image
layout).

## 4. Open questions

- Which event types of `ringEventDispatchQuotation` reach the VM (B2 depends on it).
- Whether anything calls the `browser_canvas_*` builtins (BrowserDomBridge.fs
  4840-4850); none was found. Canvas 2D is a separate feature either way.
- Which of the roughly 50 `HiddenSlot` ids ThinDomRuntime uses are used nowhere else.
- Whether the VM worker needs any `dom_thin_*` / `browser_dom_*` builtin registered
  today: the snapshot's `vm-dom-install` code contains ring branches that the VM never
  takes, but the builtins they name must still resolve when the thunk is compiled.
- Phase B can run before phase C: after B the VM still uses ThinDomRuntime, but only
  its VM mode. Phase C steps are independent of each other except that C5 comes last
  and C2 should precede C3 (Window members touch Document).
