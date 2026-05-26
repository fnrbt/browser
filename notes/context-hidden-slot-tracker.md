# Runtime Context And Hidden Slot Tracker

Status: 2026-05-26

## Boundary Rule

`RuntimeContext` slots are for VM-wide state, native tables, native callback roots, and transient call protocols that generated code must address by fixed offset. Per-object state belongs in hidden slots (or a host registry keyed by a primitive handle), not in JS-visible underscore properties and not in context fields.

Hidden slots on `globalThis` are not equivalent to `RuntimeContext` slots. They are acceptable only for per-world JS heap roots that should clone/snapshot with the heap image, such as runtime-owned queue objects. Constructor-owned data belongs on the constructor object, not on `globalThis`; function and constructor hidden slots resolve through the function companion object.

Current implementation status:

- Added native numeric hidden-slot builtins: `hidden_slot_get(obj, slotId)` and `hidden_slot_set(obj, slotId, value)`.
- Added `JsHeap.hiddenGet` / `JsHeap.hiddenSet` with `JsHeap.HiddenSlot.*` ids.
- Migrated QuoteLang collection backing storage, array iterators, DOM wrapper host handles, DOM/network/media backing state, timers, promises, message queues, Date, Performance, and Web Animations timing/timeline shim storage to numeric hidden slots.
- QuoteLang hidden slots are now object-attached: ordinary objects reserve one engine-private value slot after public slots. That slot points at a hidden-storage object whose compact slots hold hidden values.
- Function/constructor hidden slots attach to the function companion object. Setting a hidden slot lazily allocates a normal companion object if the function did not already have one.
- Hidden-storage objects carry a private hidden shape id in their shape word. Hidden-shape entries map numeric hidden-slot ids to dense storage indexes, and transition entries share `(parent shape, slot id)` layouts across objects.
- `JsHeap.hiddenGet` lowers to `hidden_slot_get_ic` while per-callsite monomorphic IC entries are available. The IC guards on hidden-storage shape id plus hidden-slot id and caches the dense storage index; entries contain no GC roots and are cleared on runtime initialization.
- Hidden-slot builtins are compiled in typed-pointer/no-GC mode and access object fields through typed struct/tail accessors. Runtime source in this path should not spell byte offsets, raw address arithmetic, or raw load/store markers.

## RuntimeContext Slots

All context fields below should stay in `RuntimeContext` unless marked otherwise.

| Slot(s) | Decision | Reason |
| --- | --- | --- |
| `AllocPtr`, `AllocEnd`, `HeapBase` | Stay | Allocator hot path and heap addressing. |
| `YoungFromBase`, `YoungToBase`, `YoungSize`, `OldGenBase`, `OldAllocPtr`, `OldGenEnd`, `CardTableBase`, `DirtyCardMin`, `DirtyCardMax`, `GcRootSpillBase`, `GcRootSpillCount`, `EntryRBP` | Stay | GC state and exact root scanning. |
| `ShapeTableBase`, `ShapeCount`, `ShapeTransitionBucketsBase`, `ShapeTransitionBucketCapacity`, `ShapeTransitionEntriesBase`, `ShapeTransitionEntryCapacity`, `ShapeTransitionCount`, `ValidityCellBase`, `NextValidityCell` | Stay | Public shape/IC/prototype invalidation machinery. Hidden shapes should be separate, not mixed into public shape descriptors. |
| `ICDataBase`, `ICSlotCount`, `CurrentBaselineFtIdx`, `PropertyLookupFound` | Stay | JIT and inline-cache coordination. |
| `ExceptionHandlerChain`, `ExceptionValue` | Stay | JIT exception/unwind protocol. |
| `MicrotaskQueueHead`, `MicrotaskQueueTail` | Stay | VM queue roots. |
| `GlobalThis` | Stay | Current world root. |
| `FunctionProtoAddr`, `ObjectProtoAddr`, `StringProtoAddr`, `NumberProtoAddr`, `BooleanProtoAddr`, `ArrayProtoAddr`, `RegExpProtoAddr`, `TypeErrorNullValue`, `TypeErrorUndefinedValue` | Stay | Runtime singleton/prototype roots. |
| `AccessorGetterFn`, `AccessorThisObj`, `AccessorSetterFn`, `AccessorSetterThisObj`, `AccessorSetterValue` | Stay | Transient accessor call protocol. Accessor descriptor state is object state: getters are stored as the public descriptor value and setters are stored in numeric hidden slots, with no old string-named backing properties. |
| `ProxyTarget`, `ProxyPropKey`, `ProxyReceiver` | Stay | Transient proxy trap call protocol. |
| `UcdBaseAddr`, `UcdCoreOff`, `UcdBprpOff`, `NumToStrFuncPtr`, `RegexScratchBase`, `RegexScratchSize` | Stay | Native helper tables/scratch. |
| `NativeRootTableBase`, `NativeRootCount` | Stay | Native root table, not per-object data. |
| `ConsoleOutputBase`, `ConsoleOutputPos` | Stay | Host output buffer. |
| `RuntimeScratchRoot0` through `RuntimeScratchRoot6` | Stay | Explicit short-lived JIT roots. Roots 0-3 are the caller-visible thunk/runtime protocol roots; roots 4-6 are reserved for nested runtime helpers so they do not clobber caller roots during allocation. |
| `BridgeSymbolScriptStarted`, `BridgeSymbolCeUp`, `BridgeSymbolHostHandle`, `BridgeSymbolAttrStore` | Stay for now | World-level private bridge symbols/values. If used as per-object data, migrate that per-object data to hidden slots. |
| `SymbolCtorAddr`, `SymbolProtoAddr`, `SymbolIteratorValue`, `SymbolToPrimitiveValue`, `SymbolToStringTagValue`, `SymbolHasInstanceValue` | Stay | Runtime singleton roots. |
| `NameTableBase`, `NameTableCount`, `NameTableCapacity`, `NameMapBase`, `NameMapCapacity`, `CurrentNameSymbol` | Stay | Name interning and named-property fast path. |
| `DynPropBucketsBase`, `DynPropBucketCapacity`, `DynPropEntriesBase`, `DynPropEntryCapacity`, `DynPropCount` | Stay for compatibility, shrink later | Public/dynamic string-key side table. Do not use for new hidden internal state. |
| `HiddenShapeTransitionBucketsBase`, `HiddenShapeTransitionCount`, `HiddenShapeEntriesBase`, `HiddenShapeEntryCapacity`, `HiddenShapeCount` | Stay | Hidden-shape tables. Hidden slots are object-attached storage; hidden shapes describe where each numeric hidden slot lives in that storage. The old object-keyed hidden-slot side table is gone; these fields contain no GC roots. |
| `HiddenSlotICEntriesBase`, `HiddenSlotICEntryCapacity` | Stay | Native monomorphic hidden-slot get IC table. Stores only shape ids, slot ids, and dense indexes; no heap roots. The `HiddenSlotIC` name is correct because these are IC entries for hidden-slot lookups, not hidden-shape storage. |
| `JsonParseNext`, `JsonParseSourceSlot` | Stay | Parser state/root. |
| `FetchResponseFactory`, `FetchCompleteHandler`, `WsDispatchHandler`, `DomNodeForHandleFunction`, `DomHostHandleOfFunction`, `DomScriptDidLoadHandler` | Stay | Runtime callback roots, not per-object state. These replace JS-visible internal bridge globals. |
| `TypedArraySetFn`, `TypedArraySubarrayFn`, `TypedArraySliceFn` | Stay | Shared builtin function roots. |

## QuoteLang HiddenSlot Ids

| Slot id | Current data | Status |
| --- | --- | --- |
| `domState` | Browser DOM state object on `globalThis` | Migrated. |
| `hostHandle` | DOM wrapper host node handle | Migrated. Keep values primitive handles. Write after wrapper public-surface/property setup so the slot attaches to the final wrapper value. |
| `domNodeType` | DOM wrapper cached node type | Migrated. Immutable wrapper metadata stays on the wrapper so `Node.nodeType` does not repeatedly cross to managed DOM. |
| `domDocumentElement`, `domHead`, `domBody` | Per-world cached document root wrappers on the `Document` object | Migrated. These are JS heap wrapper roots reset with the document object on each page/world install; host handles remain primitive and wrapper lifetime is still owned by the object cache/GC. |
| `iteratorIndex`, `iteratorSource`, `arrayIteratorSource` | Array/Map/Set iterator state | Migrated. |
| `mapKeys`, `mapValues`, `setItems` | Map/Set backing arrays | Migrated. |
| `weakMapKeys`, `weakMapValues`, `weakSetItems` | Current WeakMap/WeakSet compatibility backing arrays | Migrated. Long term replace with real weak ephemeron storage. |
| `animationTimeline`, `keyframeEffectKeyframes`, `keyframeEffectTiming`, `animationTimelineAnimations`, `animationTargetAnimations`, `animationFinishQueue`, `animationFinishToken`, `animationFinishedPromise`, `animationFinishedResolve`, `animationCurrentTime` | Web Animations shim state | Migrated. Timeline and target animation lists are hidden per-object state; public `getAnimations()` returns copies. The finish queue lives on `globalThis`; per-animation tokens invalidate stale scheduled finish jobs after pause/cancel/manual finish. `Animation.finished` is a per-play controlled promise resolved by the finish/cancel paths rather than JS-visible backing properties. `Animation.currentTime` is an accessor backed by hidden state so explicit seeks can update applied keyframe styles without exposing backing fields. |
| `shadowRoot`, `shadowHost`, `shadowMode` | Shadow DOM host/root links and mode | Migrated. `Element.shadowRoot` reads hidden state; `ShadowRoot.host` and `ShadowRoot.mode` are also materialized as public DOM API own properties when a root is created so polyfilled `ShadowRoot.prototype` replacements keep working. Native DOM attachment crosses the host boundary as primitive handles through the ring buffer. |
| `performanceStartMs` | `performance.timeOrigin`/`now()` start timestamp on the `performance` object | Migrated. |
| `dateMs` | Date instance timestamp | Migrated. |
| `promiseReactionQueue`, `promiseUnhandledQueue` | Per-world Promise queue roots on `globalThis` | Migrated. Acceptable as global hidden slots while queues are JS heap objects. |
| `promiseState`, `promiseValue`, `promiseHandlers`, `promiseHandled` | Promise instance state | Migrated. |
| `messageChannelQueue` | Per-world MessageChannel delivery queue on `globalThis` | Migrated. |
| `messagePortClosed`, `messagePortPeer` | MessagePort instance state | Migrated. |
| `browserTimerState` | Per-world timer state root on `globalThis` | Migrated. Acceptable as a global hidden slot while timer state is a JS heap object; host wake state remains native. |
| `blobText`, `responseText` | Blob/File/Response text compatibility backing | Migrated. Large payloads should continue to use host immutable buffer chains. |
| `fileReaderQueue` | Per-world FileReader completion queue on `globalThis` | Migrated. |
| `fileReaderToken` | FileReader instance cancellation token | Migrated. |
| `storageData` | Storage object backing map | Migrated. |
| `cacheStorageEntries`, `cacheEntries`, `cacheName` | CacheStorage/Cache backing state | Migrated. |
| `mediaQueryListeners` | MediaQueryList listener array | Migrated. |
| `customElementUpgraded`, `customElementState`, `customElementFlushCallback` | Custom-element upgrade/lifecycle state | Migrated. |
| `eventListeners`, `eventStopImmediatePropagation`, `eventDispatchPath` | EventTarget listener and dispatch state | Migrated. |
| `postMessageQueue` | Per-world postMessage queue on `globalThis` | Migrated. |
| `templateContent` | Template element content fragment | Migrated. |
| `mutationObserverCallback`, `mutationObserverRecords`, `mutationObserverTargets` | MutationObserver state | Migrated. |
| `intersectionObserverCallback`, `intersectionObserverTargets` | IntersectionObserver state | Migrated. |
| `mediaSource`, `mediaSourceOwner` | MediaSource/SourceBuffer shim state | Migrated. |
| `objectUrlRegistry`, `objectUrlNext` | Per-world object URL registry/id counter on `globalThis` | Migrated. Registry values should remain primitive ids or JS heap roots; host data stays in host buffers/registries. |
| `urlSearchParamsEntries`, `formDataEntries` | URLSearchParams/FormData backing arrays | Migrated. |
| `namespaceUri`, `locationHref` | DOM wrapper namespace/location backing state | Migrated. |
| `classListOwner`, `datasetOwner`, `styleOwner`, `styleComputed` | DOM wrapper owner/style state | Migrated. |
| `canvasContextHandle`, `canvasContext2d`, `canvasFillStyle`, `canvasStrokeStyle`, `canvasLineWidth`, `canvasGlobalAlpha`, `canvasFont` | Canvas context handle/style state | Migrated. Host handle remains primitive. |
| `requestUrl`, `requestMethod`, `requestHeaders`, `requestBody`, `requestCredentials` | Request internal slots | Migrated. Public Request properties may be shadowed by JS, but fetch/clone/new Request(Request) read these hidden slots. Large request bodies should remain in host immutable buffer chains when crossing to managed code. |
| `responseBody`, `headersMap` | Response body text and Headers backing map | Migrated. Large network bodies should stay in host immutable buffer chains. |
| `browserFetchState`, `browserFetchNextId` | Per-world fetch pending map/id counter on `globalThis`/fetch-state object | Migrated. Host completion crosses the boundary through primitive ids and host buffer chain ids. |
| `xhrListeners`, `xhrHeaders`, `xhrResponseHeaders`, `xhrMethod`, `xhrUrl`, `xhrAsync`, `xhrSeq`, `xhrAborted` | XMLHttpRequest instance state | Migrated. |
| `webSocketRegistry`, `webSocketNextId` | WebSocket constructor-owned registry/id counter | Migrated. Lives on the `WebSocket` constructor via function companion hidden slots. |
| `webSocketId`, `webSocketListeners` | WebSocket instance primitive id and listener map | Migrated. |

## Retired Managed HiddenSlot Data

The managed hidden-carrier table has been deleted. Former managed slots such as prototype shadows, function prototype state, host handles, collection backing stores, iterator/generator state, document state, symbol keys, dates, and object-extensibility flags must not be reintroduced as managed mirrors. Any remaining or future per-object state should live in native hidden slots on the owning JS object, in context slots only when it is truly world-global/transient runtime state, or in host registries addressed by primitive handles.

## JS-Visible Internal-Looking Data

These names are tracked because they were or still are JS-visible internal-looking strings. Rows marked migrated should not be live runtime backing state; remaining string hits should be tests that spoof old names, bridge/test exports, or historical references.

| Data | Decision |
| --- | --- |
| Old class metadata backing properties | Migrated to fixed numeric class metadata hidden slots. |
| Old accessor backing properties | Migrated. Getters are the public descriptor value; setters are stored in numeric hidden slots via `obj_set_accessor_setter` / `obj_get_accessor_setter`. Regression coverage verifies the old backing names are not discoverable own properties. |
| `__qlPerformanceStartMs` | Migrated to `performanceStartMs`. |
| `__qlPromiseState`, `__qlPromiseValue`, `__qlPromiseHandlers`, `__qlPromiseHandled`, `__qlPromiseReactionQueue`, `__qlPromiseUnhandledQueue` | Migrated to Promise hidden slots. |
| `__requestUrl`, `__requestMethod`, `__requestHeaders`, `__requestBody`, `__requestCredentials`, `__browserFetchState`, `__browserFetchNextId`, `__responseBody`, `__headersMap`, `__xhrMethod`, `__xhrUrl`, `__xhrAsync`, `__xhrHeaders`, `__xhrResponseHeaders`, `__xhrListeners`, `__xhrAborted`, `__xhrSeq` | Migrated to Request/fetch/Response/Headers/XHR hidden slots. Regression tests spoof or shadow visible names and verify runtime state ignores them. |
| `__browserWsRegistry`, `__browserWsNextId`, `__wsId`, `__listeners` | Migrated to WebSocket constructor/instance hidden slots. Constructor slots route through the function companion object. Regression tests spoof these visible names and verify runtime state ignores them. |
| `__browserTimerState`, `__browserRuntimeRunFor` | Timer state migrated to `browserTimerState`; runtime event-loop runner moved to a bridge-private `RuntimeContext` callback slot. `__browserRuntimeRunFor` should not be reintroduced. |
| `__qlMessageChannelQueue`, `__qlPostMessageQueue`, `__qlFileReaderQueue`, `__qlFileReaderToken` | Migrated to message/postMessage/FileReader hidden slots. |
| `__qlBlobText`, `__qlStorageData`, `__qlCacheStorageEntries`, `__qlCacheEntries`, `__qlCacheName`, `__qlObjectUrlRegistry`, `__qlObjectUrlNext` | Migrated to Blob/Storage/Cache/object URL hidden slots. Large data should stay in immutable host buffers. |
| `__qlEventListeners`, `__qlListeners`, `__qlStopImmediatePropagation`, `__qlDispatchPath` | Migrated to EventTarget/Event hidden slots. |
| `__qlMutationObserverCallback`, `__qlMutationObserverRecords`, `__qlMutationObserverTargets`, `__qlIntersectionObserverCallback`, `__qlIntersectionObserverTargets` | Migrated to observer hidden slots; mutation batches should use ring/message buffers when crossing host boundary. |
| `__qlCustomElementUpgraded`, `__qlCustomElementFlushCallback`, `__CE_state` | Migrated to custom-element hidden slots. Regression tests verify `__CE_state` is not visible runtime state. |
| `__qlTemplateContent`, `__qlNamespaceURI`, `__qlLocationHref` | Migrated to DOM wrapper hidden slots. |
| Shadow DOM host/root/mode backing | Migrated to numeric hidden slots. No JS-visible internal-name backing properties should be introduced for `attachShadow`, `shadowRoot`, `host`, or `mode`. |
| `__qlClassListOwner`, `__qlDatasetOwner`, `__qlStyleOwner`, `__qlComputedStyle` | Migrated to wrapper owner/style hidden slots. |
| `__qlCanvasContext2d`, `__qlCanvasCtx`, `__qlFillStyle`, `__qlStrokeStyle`, `__qlLineWidth`, `__qlGlobalAlpha`, `__qlFont` | Migrated to canvas context/style hidden slots; public API remains `fillStyle`, `strokeStyle`, etc. |
| `__qlMediaSource`, `__qlMediaSourceOwner` | Migrated to MediaSource/SourceBuffer hidden slots. |
| `__qlUrlSearchParamsEntries`, `__qlFormDataEntries`, `__text`, `__closed`, `__dateMs` | Migrated to URLSearchParams/FormData/Blob/MessagePort/Date hidden slots. |
| `__qlDomNodeForHandle`, `__qlDomHostHandleOf`, `__qlDomScriptDidLoad`, `__browserFetchComplete`, `__browserWsDispatch` | Migrated away from ordinary production globals. DOM callbacks live in `RuntimeContext`; fetch and WebSocket callbacks already use context callback roots. |
| `__browserTestReport`, `__browserTestReportBegin`, `__browserTestReportCodeUnit`, `__browserTestReportCommit`, `__browserTestRunFor` | Stay as test harness API; not production runtime state. |

## Follow-Up Work

1. Keep object layout to one hidden-storage reference unless measurement proves an extra in-object hidden-shape slot is worth it for host-handle-heavy workloads.
2. Snapshot hidden storage through ordinary heap cloning; any bootstrap-time object-local state such as `performance` should live in hidden storage or be reconstructed during runtime-image clone.
3. Audit `globalThis` hidden slots periodically: keep world-owned JS heap roots there, but move constructor-owned or instance-owned state to the owning object and move purely native scheduler/host state to context or host registries.
4. Keep the managed hidden-carrier table deleted; new per-object state belongs in native hidden slots or host primitive-handle registries.
