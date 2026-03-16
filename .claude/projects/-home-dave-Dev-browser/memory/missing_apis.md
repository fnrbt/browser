# JS/Web API Inventory

Comprehensive inventory of all implemented and missing APIs. Source files scanned:
- `js/Runtime/Prelude.fs` — core JS language globals
- `js/Runtime/Builtins.fs` — JIT builtins (IC slow path, shape allocation, property setting)
- `app/src/BrowserDomBridge.fs` — DOM bridge prelude + F# bridge handlers
- `js/Compile/BridgeClass.fs` — prototype object framework (used by Canvas 2D)

---

## IMPLEMENTED — Full Reference

### JS Core (Prelude.fs)

**Object**
- Static: `keys`, `values`, `entries`, `assign`, `defineProperty` (data+accessor descriptors), `getPrototypeOf`, `getOwnPropertyDescriptor`, `getOwnPropertyNames`, `create`, `freeze` (stub), `seal` (stub), `isFrozen` (stub), `isSealed` (stub)
- Prototype: `hasOwnProperty`, `toString`, `propertyIsEnumerable`, `isPrototypeOf`, `valueOf`

**Array**
- Constructor: `Array()`, `Array(n)`, `Array.isArray`, `Array.from` (iterable + arrayLike), `Array.of`
- Prototype: `push`, `pop`, `shift`, `unshift`, `slice`, `splice`, `join`, `reverse`, `sort` (with compareFn), `indexOf`, `lastIndexOf`, `includes`, `concat`, `forEach`, `map`, `filter`, `reduce`, `reduceRight`, `find`, `findIndex`, `every`, `some`, `fill`, `at`, `findLast`, `findLastIndex`, `keys`, `values`, `entries`, `flat`, `flatMap`

**String**
- Static: `fromCharCode`, `fromCodePoint`
- Prototype: `replace` (string + regex + function replacer), `split`, `charAt`, `charCodeAt`, `substring`, `slice`, `indexOf` (with fromIndex), `lastIndexOf`, `toUpperCase`, `toLowerCase`, `trim`, `trimStart`, `trimEnd`, `substr`, `startsWith`, `endsWith`, `includes`, `repeat`, `padStart`, `padEnd`, `match`, `search`, `at`, `concat`, `toString`, `valueOf`, `codePointAt`

**Number**
- Static: `isNaN`, `isFinite`, `isInteger`, `parseInt`, `parseFloat`, `MAX_SAFE_INTEGER`, `MIN_SAFE_INTEGER`, `EPSILON`, `NaN`, `POSITIVE_INFINITY`, `NEGATIVE_INFINITY`
- Prototype: `toString` (with radix), `valueOf`, `toFixed`

**Boolean**
- Constructor, prototype: `toString`, `valueOf`

**Math**
- Constants: `PI`, `E`, `LN2`, `LN10`, `LOG2E`, `LOG10E`, `SQRT2`, `SQRT1_2`
- Functions: `abs`, `floor`, `ceil`, `round`, `max`, `min`, `trunc`, `sign`, `random`, `pow`, `sqrt`, `log`, `log2`, `log10`, `exp`, `sin`, `cos`, `tan`, `cbrt`, `atan2`, `hypot`

**RegExp**
- Constructor, prototype: `test`, `exec`

**JSON**
- `stringify` (basic — no replacer, no indentation)
- `parse` (full recursive parser — no reviver)

**Function**
- Prototype: `call`, `apply`, `bind` (with partial application)
- Constructor: returns `globalThis` stub

**Promise**
- Constructor (executor with resolve/reject)
- Static: `resolve`, `reject`, `all`, `race`
- Prototype: `then`, `catch`, `finally`
- Note: resolution is synchronous (no microtask queue deferral)

**Map**
- Constructor (from iterable), `set`, `get`, `has`, `delete`, `forEach`, `entries`, `clear`, `size`, `Symbol.iterator`

**Set**
- Constructor (from iterable), `add`, `has`, `delete`, `forEach`, `clear`, `size`

**WeakMap** (non-weak, array-backed)
- `set`, `get`, `has`, `delete`

**WeakSet** (non-weak, array-backed)
- `add`, `has`, `delete`

**Error Types**
- `Error`, `TypeError`, `RangeError`, `SyntaxError`, `ReferenceError`, `URIError`, `EvalError`
- All have `message`, `name`, `toString()`

**Symbol** (well-known only)
- `Symbol.iterator`, `Symbol.toPrimitive`, `Symbol.toStringTag`, `Symbol.hasInstance`

**Date**
- `Date.now()` only

**console**
- `log`, `warn`, `error` (Prelude.fs version; browser mode overrides with silent stubs)

**Global functions**
- `isNaN`, `isFinite`, `parseInt` (with radix), `parseFloat`, `NaN`, `Infinity`

### DOM (BrowserDomBridge.fs)

**EventTarget prototype**
- `addEventListener` (type, listener, useCapture/options), `removeEventListener`, `dispatchEvent`
- Full capture/bubble/target phase dispatch

**Node prototype** (inherits EventTarget)
- Mutation: `appendChild`, `removeChild`, `insertBefore`, `replaceChild`, `remove`, `append`, `prepend`, `before`, `after`, `replaceWith`, `replaceChildren`
- Traversal: `nextSibling`, `previousSibling`, `parentNode`, `parentElement`, `firstChild`, `lastChild`, `childNodes`, `hasChildNodes`
- Info: `nodeType`, `nodeName`, `nodeValue`, `isConnected`, `ownerDocument`, `baseURI`
- Other: `cloneNode` (shallow+deep), `normalize`, `isSameNode`, `isEqualNode`, `compareDocumentPosition`, `contains`, `getRootNode`, `lookupPrefix`, `lookupNamespaceURI`, `isDefaultNamespace`
- Properties: `textContent` (get/set), `innerHTML` (get/set)

**Element prototype** (inherits Node)
- Attributes: `setAttribute`, `getAttribute`, `hasAttribute`, `removeAttribute`, `toggleAttribute`, `attributes` (NamedNodeMap-like)
- classList: `add`, `remove`, `toggle`, `contains`, `replace`, `item`, `forEach`, `entries`, `keys`, `values`, `length`, `value`
- Selectors: `matches`, `closest`, `querySelector`, `querySelectorAll`, `getElementsByClassName`, `getElementsByTagName`
- Insert: `insertAdjacentElement`, `insertAdjacentText`, `insertAdjacentHTML`
- Layout: `getBoundingClientRect`, `getClientRects`, `scrollIntoView`
- Properties: `id`, `className`, `tagName`, `nodeName`, `children`, `childElementCount`, `firstElementChild`, `lastElementChild`, `nextElementSibling`, `previousElementSibling`, `dataset`, `outerHTML`, `innerText`, `slot`, `assignedSlot`
- Other: `click`, `attachShadow` (stub)

**HTMLElement prototype** (inherits Element)
- Methods: `focus`, `blur`
- Properties: `hidden`, `tabIndex`, `title`, `dir`, `lang`, `offsetWidth`, `offsetHeight`, `offsetLeft`, `offsetTop`, `offsetParent`, `scrollWidth`, `scrollHeight`, `scrollLeft` (get/set), `scrollTop` (get/set), `clientWidth`, `clientHeight`

**Element style** (CSS proxy)
- 100+ CSS property name mappings (camelCase accessors)
- `style.getPropertyValue`, `style.setProperty`, `style.removeProperty`, `style.cssText`
- Per-property get/set for all mapped properties

**Element-specific prototypes** (43 total, all inherit HTMLElement):

| Prototype | Notable properties/methods |
|-----------|--------------------------|
| HTMLDivElement | (inherits HTMLElement) |
| HTMLSpanElement | (inherits HTMLElement) |
| HTMLAnchorElement | `href`, `target`, `rel`, `textContent`, `protocol`, `hostname`, `pathname`, `search`, `hash`, `host`, `port`, `origin`, `text`, `download`, `referrerPolicy`, `ping`, `type`, `hreflang`, `toString()` |
| HTMLBodyElement | (inherits HTMLElement) |
| HTMLInputElement | `value`, `placeholder`, `type`, `name`, `checked`, `disabled`, `required`, `readOnly`, `multiple`, `autofocus`, `maxLength`, `minLength`, `min`, `max`, `step`, `pattern`, `size`, `autocomplete`, `defaultValue`, `form`, `selectionStart`, `selectionEnd`, `select()`, `setSelectionRange()`, `checkValidity()`, `reportValidity()`, `setCustomValidity()` |
| HTMLCanvasElement | `getContext("2d")`, `toDataURL()`, `toBlob()`, `width` (get/set), `height` (get/set) |
| HTMLImageElement | `src`, `alt`, `width`, `height`, `naturalWidth`, `naturalHeight`, `complete`, `crossOrigin`, `loading`, `decoding`, `currentSrc`, `srcset`, `sizes`, `useMap`, `isMap`, `decode()` |
| HTMLButtonElement | `disabled`, `name`, `value`, `type`, `form`, `formAction`, `formMethod`, `checkValidity()`, `reportValidity()` |
| HTMLFormElement | `action`, `method`, `elements`, `submit()`, `reset()`, `requestSubmit()`, `checkValidity()`, `reportValidity()`, `enctype`, `encoding`, `acceptCharset`, `autocomplete`, `noValidate`, `target`, `name`, `length` |
| HTMLSelectElement | `value`, `selectedIndex`, `options`, `disabled`, `name`, `multiple`, `length`, `type`, `selectedOptions`, `required`, `add()`, `remove()`, `item()`, `checkValidity()`, `reportValidity()` |
| HTMLOptionElement | `value`, `selected`, `text`, `label`, `index`, `disabled`, `defaultSelected`, `form` |
| HTMLTextAreaElement | `value`, `placeholder`, `rows`, `cols`, `disabled`, `name`, `readOnly`, `required`, `maxLength`, `minLength`, `wrap`, `type`, `defaultValue`, `form`, `select()`, `setSelectionRange()`, `checkValidity()`, `reportValidity()` |
| HTMLTableElement | `rows`, `tBodies`, `tHead`, `tFoot`, `caption`, `createTHead()`, `createTBody()`, `createTFoot()`, `createCaption()`, `deleteTHead()`, `deleteTFoot()`, `deleteCaption()`, `insertRow()`, `deleteRow()`, `border`, `cellPadding`, `cellSpacing` |
| HTMLTableRowElement | `cells`, `rowIndex`, `sectionRowIndex`, `insertCell()`, `deleteCell()` |
| HTMLTableCellElement | `colSpan`, `rowSpan`, `cellIndex`, `headers`, `scope`, `abbr` |
| HTMLLabelElement | `htmlFor`, `control`, `form` |
| DocumentFragment | inherits Node |
| Text | `data`, `length`, `wholeText`, `splitText()`, `substringData()`, `appendData()`, `insertData()`, `deleteData()`, `replaceData()` |
| Comment | `data`, `length` |
| HTMLParagraphElement | (inherits HTMLElement) |
| HTMLHeadingElement | (inherits HTMLElement) |
| HTMLUListElement | (inherits HTMLElement) |
| HTMLOListElement | `start`, `reversed`, `type` |
| HTMLLIElement | `value` |
| HTMLPreElement | (inherits HTMLElement) |
| HTMLHRElement | (inherits HTMLElement) |
| HTMLBRElement | (inherits HTMLElement) |
| HTMLQuoteElement | `cite` |
| HTMLMediaElement | `src`, `currentSrc`, `currentTime`, `duration`, `paused`, `ended`, `muted`, `volume`, `playbackRate`, `defaultPlaybackRate`, `readyState`, `networkState`, `loop`, `autoplay`, `controls`, `preload`, `crossOrigin`, `poster` (video), `play()`, `pause()`, `load()`, `canPlayType()`, `addTextTrack()`, `textTracks` |
| HTMLVideoElement | `videoWidth`, `videoHeight`, `poster`, `playsInline` (inherits Media) |
| HTMLAudioElement | (inherits Media) |
| HTMLSourceElement | `src`, `type`, `media`, `srcset`, `sizes` |
| HTMLIFrameElement | `src`, `srcdoc`, `name`, `sandbox`, `allow`, `width`, `height`, `referrerPolicy`, `loading`, `contentWindow`, `contentDocument` |
| HTMLStyleElement | `type`, `media`, `disabled`, `sheet` (stub) |
| HTMLScriptElement | `src`, `type`, `async`, `defer`, `crossOrigin`, `noModule`, `integrity`, `charset`, `text` |
| HTMLLinkElement | `href`, `rel`, `type`, `media`, `disabled`, `as`, `crossOrigin`, `referrerPolicy`, `sheet` (stub) |
| HTMLMetaElement | `name`, `content`, `httpEquiv`, `charset` |

**Document prototype**
- Query: `getElementById`, `querySelector`, `querySelectorAll`, `getElementsByClassName`, `getElementsByTagName`, `elementFromPoint`, `elementsFromPoint`
- Creation: `createElement`, `createElementNS`, `createTextNode`, `createComment`, `createDocumentFragment`, `createEvent`, `createRange`, `createTreeWalker`, `createNodeIterator`
- Properties: `body`, `documentElement`, `head`, `activeElement`, `defaultView`, `readyState`, `hidden`, `visibilityState`, `scrollingElement`, `title` (get/set), `cookie` (get/set), `characterSet`, `contentType`, `compatMode`, `nodeType`, `URL`, `documentURI`, `domain`, `referrer`
- Collections: `forms`, `images`, `links`, `scripts`, `anchors`
- Methods: `hasFocus()`, `contains()`, `getSelection()`, `execCommand()`, `adoptNode()`, `importNode()`
- `document.implementation` with `createHTMLDocument()`

### Events (BrowserDomBridge.fs)

**Constructed event types** (all with appropriate prototype properties):
- `Event` — `type`, `bubbles`, `cancelable`, `defaultPrevented`, `eventPhase`, `target`, `currentTarget`, `timeStamp`, `isTrusted`, `composed`, `cancelBubble`, `returnValue`, `srcElement`, `preventDefault()`, `stopPropagation()`, `stopImmediatePropagation()`, `composedPath()`
- `CustomEvent` — adds `detail`
- `KeyboardEvent` — adds `key`, `code`, `keyCode`, `charCode`, `which`, `ctrlKey`, `altKey`, `shiftKey`, `metaKey`, `repeat`, `isComposing`, `location`, `getModifierState()`
- `MouseEvent` — adds `clientX`, `clientY`, `pageX`, `pageY`, `screenX`, `screenY`, `offsetX`, `offsetY`, `button`, `buttons`, `ctrlKey`, `altKey`, `shiftKey`, `metaKey`, `relatedTarget`, `movementX`, `movementY`, `getModifierState()`
- `FocusEvent` — adds `relatedTarget`
- `UIEvent` — adds `detail`, `view`
- `InputEvent` — adds `data`, `inputType`, `isComposing`
- `WheelEvent` — adds `deltaX`, `deltaY`, `deltaZ`, `deltaMode`
- `PointerEvent` — adds `pointerId`, `pointerType`, `width`, `height`, `pressure`, `tiltX`, `tiltY`, `twist`, `isPrimary`
- `TouchEvent` — adds `touches`, `targetTouches`, `changedTouches`, `ctrlKey`, `altKey`, `shiftKey`, `metaKey`
- `AnimationEvent` — adds `animationName`, `elapsedTime`, `pseudoElement`
- `TransitionEvent` — adds `propertyName`, `elapsedTime`, `pseudoElement`
- `ClipboardEvent` — adds `clipboardData`
- `DragEvent` — adds `dataTransfer`
- `ErrorEvent` — adds `message`, `filename`, `lineno`, `colno`, `error`
- `ProgressEvent` — adds `lengthComputable`, `loaded`, `total`
- `HashChangeEvent` — adds `oldURL`, `newURL`
- `PopStateEvent` — adds `state`
- `SubmitEvent` — adds `submitter`
- `PageTransitionEvent` — adds `persisted`
- `MediaQueryListEvent` — adds `matches`, `media`
- `MessageEvent` — adds `data`, `origin`, `source`

**DOM constructor globals** (accessible as `window.X`):
- `EventTarget`, `Node`, `Element`, `HTMLElement`, `Document`
- `HTMLDivElement`, `HTMLSpanElement`, `HTMLAnchorElement`, `HTMLBodyElement`, `HTMLInputElement`
- `HTMLCanvasElement`, `HTMLImageElement`, `HTMLButtonElement`, `HTMLFormElement`, `HTMLSelectElement`
- `HTMLOptionElement`, `HTMLTextAreaElement`, `HTMLTableElement`, `HTMLTableRowElement`, `HTMLTableCellElement`
- `HTMLLabelElement`, `HTMLParagraphElement`, `HTMLHeadingElement`, `HTMLUListElement`, `HTMLOListElement`
- `HTMLLIElement`, `HTMLPreElement`, `HTMLHRElement`, `HTMLBRElement`, `HTMLQuoteElement`
- `HTMLVideoElement`, `HTMLAudioElement`, `HTMLSourceElement`, `HTMLIFrameElement`
- `HTMLStyleElement`, `HTMLScriptElement`, `HTMLLinkElement`, `HTMLMetaElement`
- `HTMLMediaElement`, `DocumentFragment`, `Text`, `Comment`

### Web APIs (BrowserDomBridge.fs)

**Timers**
- `setTimeout`, `clearTimeout`, `setInterval`, `clearInterval`, `requestAnimationFrame`, `cancelAnimationFrame`

**Network**
- `fetch(url)` — GET only, returns Promise with `{ok, status, statusText, headers, url, text(), json(), arrayBuffer(), blob(), clone()}`
- `XMLHttpRequest` — full implementation: `open()`, `setRequestHeader()`, `getResponseHeader()`, `getAllResponseHeaders()`, `send()`, `abort()`, `readyState`, `status`, `statusText`, `responseText`, `responseType`, `response`, `responseURL`, `timeout`, `withCredentials`, events (`onreadystatechange`, `onload`, `onerror`, `ontimeout`, `onprogress`, `onabort`, `onloadstart`, `onloadend`)

**Storage**
- `localStorage` — `getItem`, `setItem`, `removeItem`, `clear`, `key`, `length` (persistent via StorageEngine)
- `sessionStorage` — same API (in-memory Dictionary)
- `document.cookie` — get/set (httpOnly filtering on JS reads; synced with HttpFetch cookieJar)

**IndexedDB**
- `indexedDB.open(name, version)` returns IDBOpenDBRequest
- `IDBDatabase` — `createObjectStore`, `deleteObjectStore`, `transaction`, `close`, `name`, `version`, `objectStoreNames`
- `IDBTransaction` — `objectStore`, `commit`, `abort`, `oncomplete`, `onerror`, `onabort`
- `IDBObjectStore` — `put`, `add`, `get`, `delete`, `clear`, `count`, `getAll`, `getAllKeys`, `openCursor`, `createIndex`, `name`, `keyPath`, `autoIncrement`
- `IDBCursor` — `continue`, `advance`, `key`, `value`, `primaryKey`, `direction`, `source`
- `IDBKeyRange` — `only`, `lowerBound`, `upperBound`, `bound`, `includes`, `lower`, `upper`, `lowerOpen`, `upperOpen`
- Callback queue via `__idbPending` / `__idbDrain()` (drained after each script turn)

**Canvas 2D** (via BridgeClass)
- Context: `fillRect`, `strokeRect`, `clearRect`, `beginPath`, `moveTo`, `lineTo`, `closePath`, `fill`, `stroke`, `arc`, `rect`, `quadraticCurveTo`, `bezierCurveTo`, `save`, `restore`, `translate`, `rotate`, `scale`, `setTransform`, `resetTransform`, `fillText` (stub), `measureText` (stub width)
- Style properties synced from JS object: `fillStyle`, `strokeStyle`, `lineWidth`, `globalAlpha`, `font`

**WebAssembly**
- `WebAssembly.instantiate(bytes)` — returns thenable with `{instance: {exports: {...}}}`
- `WebAssembly.instantiateStreaming`, `WebAssembly.compile`, `WebAssembly.compileStreaming`, `WebAssembly.validate`
- `WebAssembly.Module`, `WebAssembly.Instance`, `WebAssembly.Memory`, `WebAssembly.Table`
- Error types: `CompileError`, `LinkError`, `RuntimeError`
- JIT compiled to x86-64

**TypedArrays / ArrayBuffer / DataView**
- `Uint8Array`, `Int8Array`, `Uint16Array`, `Int16Array`, `Uint32Array`, `Int32Array`, `Float32Array`, `Float64Array`, `Uint8ClampedArray` — all share single `__TypedArray` implementation
- `ArrayBuffer` constructor (byteLength, `slice`)
- `DataView` constructor (stub — reads return 0, writes are no-ops)
- `__TypedArray` handles: numeric length constructor, array-like source, `length`, index access, `set()`, `subarray()`, `slice()`, `fill()`, `copyWithin()`, `indexOf()`, `forEach()`, `map()`, `filter()`, `reduce()`, `find()`, `findIndex()`, `every()`, `some()`, `includes()`, `reverse()`, `sort()`, `join()`, `entries()`, `keys()`, `values()`, `BYTES_PER_ELEMENT`

**URL**
- Constructor: parses `href`, `protocol`, `hostname`, `port`, `pathname`, `search`, `hash`, `host`, `origin`, `username`, `password`, `toString()`
- `URLSearchParams` — constructor + `get`, `set`, `has`, `delete`, `append`, `toString`, `entries`, `forEach`, `keys`, `values` (all stubs returning null/empty)

**AbortController / AbortSignal**
- `AbortController` with `signal` and `abort()`
- `AbortSignal` with `aborted`, `reason`, `addEventListener`, `removeEventListener`, `throwIfAborted()`

**postMessage**
- `window.postMessage(data, origin)` — queues MessageEvent
- `__pmPending` / `__postMessageDrain()` — drained alongside IDB after each script turn

**Encoding**
- `TextEncoder` — stub (`encode` returns empty array)
- `TextDecoder` — stub (`decode` returns empty string)
- `atob`, `btoa` — working

**Misc window/global**
- `navigator` — `userAgent`, `language`, `languages`, `platform`, `cookieEnabled`, `onLine`, `hardwareConcurrency`, `maxTouchPoints`, `vendor`, `appName`, `appVersion`, `product`, `productSub`, `doNotTrack`, `connection`, `mediaDevices`, `serviceWorker`, `permissions`, `geolocation`, `clipboard`, `locks`, `storage`, `credentials`, `sendBeacon()`
- `screen` — `width`, `height`, `availWidth`, `availHeight`, `colorDepth`, `pixelDepth`, `orientation`
- `location` — `href`, `protocol`, `host`, `hostname`, `port`, `pathname`, `search`, `hash`, `origin`, `assign()`, `replace()`, `reload()`, `toString()`
- `history` — `pushState`, `replaceState`, `back`, `forward`, `go`, `length`, `state`, `scrollRestoration` (stubs)
- `performance` — `now()` (returns 0), `timing`, `navigation`, `getEntriesByType()`, `getEntriesByName()`, `mark()`, `measure()`
- `matchMedia()` — returns `{matches: false, media, addListener, removeListener, addEventListener, removeEventListener, onchange, dispatchEvent}`
- `getComputedStyle()` — full CSS cascade via `Cascade.computeElementStyle` (selector matching, specificity, inheritance)
- `structuredClone()` — JSON round-trip
- `queueMicrotask()`
- `alert()`, `confirm()`, `prompt()` — stubs
- `scrollTo`, `scrollBy`, `scroll`, `scrollX`, `scrollY`, `pageXOffset`, `pageYOffset`
- `innerWidth`, `innerHeight`, `outerWidth`, `outerHeight`, `devicePixelRatio`
- `self`, `globalThis`, `top`, `parent`, `frames`
- `DOMParser` — stub, `XMLSerializer` — stub
- `MutationObserver` — stub (observe/disconnect/takeRecords are no-ops)
- `ResizeObserver` — stub
- `IntersectionObserver` — stub
- `DOMContentLoaded` and `load` events fired after page scripts

### JIT Builtins (Builtins.fs)

- `ic_slow_get` — monomorphic IC slow path (property lookup through shapes, arrays, functions, strings, prototype chains, accessor getters)
- `poly_ic_slow_get` — polymorphic IC with 4-entry FIFO cache
- `allocate_shape` — allocates shape descriptors in shape table
- `add_prop_desc` — adds property descriptors to shapes
- `obj_set_prop` — runtime property setting with shape transitions

### Bridge Infrastructure (BridgeClass.fs)

- `registerClass` / `materializeClass` — two-phase class creation (JIT code survives reset; heap objects recreated per navigation)
- `defineClass` — one-shot convenience wrapper
- `createObject`, `createFunctionFromIndex`, `createFunction` — heap allocation helpers
- `setProperty`, `setProto` — IC-compatible property/proto setting
- `generateAccessorGlue` — generates Object.defineProperty JS for getter/setter wiring
- `registerGlobal` — exposes prototype as global JS variable

### Language Features (Compiler)

async/await, generators (function*/yield/yield*), optional chaining (?.), nullish coalescing (??), template literals, tagged template literals, destructuring (array + object, nested, defaults), spread/rest (...), for...of (with Symbol.iterator), for...in, ES modules (parse only — no loader), classes (constructor, methods, extends, super, static), arrow functions, computed properties, typeof, instanceof, delete, void, comma operator, labeled statements, try/catch/finally, throw, with (stub), debugger (no-op)

---

## MISSING — Organized by Impact

### HIGH IMPACT — Blocks many real sites

**External script loading**
- `<script src="...">` tags not fetched/executed
- Many sites load JS via external scripts
- ES modules (`import`/`export`) parsed but module loader not wired to HTTP fetch

**Date constructor + methods (Prelude.fs)**
- `new Date()`, `new Date(ms)`, `new Date(string)`, `new Date(y,m,d,...)`
- Instance: `getTime`, `getFullYear`, `getMonth`, `getDate`, `getDay`, `getHours`, `getMinutes`, `getSeconds`, `getMilliseconds`, `getTimezoneOffset`
- `toISOString`, `toJSON`, `toLocaleDateString`, `toLocaleString`, `toString`, `toUTCString`, `toDateString`, `toTimeString`
- UTC variants of all getters/setters
- Static: `Date.parse(string)`, `Date.UTC(y,m,...)`
- Only `Date.now()` currently exists

**encodeURIComponent / decodeURIComponent (Prelude.fs)**
- `encodeURI`, `decodeURI`, `encodeURIComponent`, `decodeURIComponent`
- `escape`, `unescape` (legacy)
- Many sites use these for URL manipulation, cookie values, form encoding

**TextEncoder / TextDecoder (BrowserDomBridge.fs)**
- Currently stubs (encode returns [], decode returns "")
- Used by many sites for string/binary conversion, especially fetch + WASM interop

**URL.searchParams (BrowserDomBridge.fs)**
- Currently all methods return null/empty
- `get`, `set`, `has`, `delete`, `append`, `toString`, `entries`, `forEach`, `keys`, `values`
- Need actual query string parsing and building

**fetch() improvements (BrowserDomBridge.fs)**
- POST/PUT/PATCH/DELETE with body
- Custom headers forwarding (method, headers, body from options)
- Currently only does GET regardless of options
- Response headers access (`.headers.get()`)

### MEDIUM IMPACT — Needed by many sites but workarounds exist

**Typed Arrays — bit accuracy (BrowserDomBridge.fs)**
- All 9 types share single `__TypedArray` — no per-type byte widths
- Missing: `.buffer` (actual ArrayBuffer backing), `.byteOffset`, `.byteLength`
- Missing: `TypedArray.from()`, `TypedArray.of()`
- Missing: correct clamping for Uint8ClampedArray, correct int size wrapping
- Missing: proper byte-level views into shared ArrayBuffer

**DataView (BrowserDomBridge.fs)**
- Currently stub — all reads return 0, writes are no-ops
- `getUint8/16/32`, `getInt8/16/32`, `getFloat32/64`, `getBigInt64/BigUint64`
- `set*` equivalents, endianness parameter

**performance.now() (BrowserDomBridge.fs)**
- Currently returns 0
- Should return high-res timestamp (ms since page load)
- Used by many sites for timing, animation, performance monitoring

**crypto.getRandomValues (not implemented)**
- `window.crypto.getRandomValues(typedArray)` — needed by UUID generators, crypto libs
- `crypto.randomUUID()` — growing adoption
- `crypto.subtle` — probably too complex for now

**Object.fromEntries, Object.is, Object.setPrototypeOf, Object.defineProperties, Object.getOwnPropertySymbols (Prelude.fs)**
- `Object.fromEntries(iterable)` — inverse of `Object.entries`, used heavily by modern code
- `Object.is(a, b)` — strict equality with NaN/+0/-0 handling
- `Object.setPrototypeOf(obj, proto)`
- `Object.defineProperties(obj, descriptors)`
- `Object.getOwnPropertySymbols(obj)`

**String.replaceAll, String.matchAll, String.normalize, String.localeCompare (Prelude.fs)**
- `replaceAll` — common in modern JS
- `matchAll` — returns iterator of matches
- `normalize` — Unicode normalization
- `localeCompare` — locale-aware string comparison
- `String.raw` — tagged template literal helper

**Math missing functions (Prelude.fs)**
- Trig: `asin`, `acos`, `atan`, `sinh`, `cosh`, `tanh`, `asinh`, `acosh`, `atanh`
- Other: `expm1`, `log1p`, `clz32`, `fround`, `imul`

**Array improvements (Prelude.fs)**
- Proper iterator objects from `.keys()`, `.values()`, `.entries()` (need `{value, done}` protocol with `next()`)
- `Array.from()` with mapping function (2nd arg)
- `Array.prototype.toSorted`, `toReversed`, `toSpliced`, `with` (ES2023)
- `Array.prototype[Symbol.iterator]`

**Set/Map iteration (Prelude.fs)**
- Set missing: `.keys()`, `.values()`, `.entries()`, `Symbol.iterator`, `size` as getter
- Map missing: `.keys()`, `.values()` (has `.entries()`)
- Both need proper iterator protocol

**Promise improvements (Prelude.fs)**
- `Promise.allSettled`, `Promise.any`
- Microtask queue deferral (currently synchronous — affects `then` ordering)

**JSON improvements (Prelude.fs)**
- `JSON.stringify(value, replacer, space)` — replacer function/array + indentation
- `JSON.parse(text, reviver)` — reviver function

**MutationObserver (BrowserDomBridge.fs)**
- Currently stub (observe/disconnect/takeRecords are no-ops)
- Used by many frameworks (React, Vue, Angular) for DOM change monitoring

**ResizeObserver / IntersectionObserver (BrowserDomBridge.fs)**
- Currently stubs
- Used by lazy-loading images, infinite scroll, responsive components

**matchMedia (BrowserDomBridge.fs)**
- Always returns `{matches: false}`
- Should at least match `prefers-color-scheme`, viewport width queries
- `addListener`/`addEventListener` for change events

**structuredClone (BrowserDomBridge.fs)**
- Currently JSON round-trip — loses undefined, Date, typed arrays, functions, circular refs
- Should handle at least Date, TypedArrays, ArrayBuffer, Map, Set, RegExp

### LOWER IMPACT — Nice to have

**Proxy / Reflect (not implemented)**
- `new Proxy(target, handler)` — meta-object protocol
- `Reflect.get`, `.set`, `.has`, `.apply`, etc.
- Used by Vue 3 reactivity, some libraries

**WebSocket (not implemented)**
- Real-time communication; many chat/notification features use it

**Web Workers (not implemented)**
- `new Worker(url)`, `postMessage`, `onmessage`
- `SharedWorker`, `ServiceWorker`

**Custom Elements (not implemented)**
- `customElements.define(name, class)`
- Web components standard

**Shadow DOM (BrowserDomBridge.fs)**
- `attachShadow` returns plain object, no actual shadow tree
- Style isolation, component encapsulation

**Clipboard API (not implemented)**
- `navigator.clipboard.writeText()`, `readText()`

**History API (BrowserDomBridge.fs)**
- `pushState`/`replaceState` are stubs — no actual URL/state change
- `popstate` event not dispatched on back/forward

**Number missing (Prelude.fs)**
- `Number.MAX_VALUE`, `Number.MIN_VALUE`
- `toPrecision`, `toExponential`

**Error.prototype.stack (Prelude.fs)**
- Many error reporting libs read `error.stack`
- No stack trace capture

**Weak references (Prelude.fs)**
- `WeakRef`, `FinalizationRegistry`
- WeakMap/WeakSet exist but aren't actually weak (array-backed)

**Symbol (Prelude.fs)**
- `Symbol()` constructor (create new symbols)
- `Symbol.for()`, `Symbol.keyFor()` (global registry)
- `Symbol.description`
- Only well-known symbols currently exist

**Canvas advanced (BrowserDomBridge.fs)**
- `drawImage`, `getImageData`, `putImageData`, `createImageData`
- Gradients (`createLinearGradient`, `createRadialGradient`)
- Patterns (`createPattern`)
- `clip`, `arcTo`, `ellipse`
- `textAlign`, `textBaseline`, actual text rendering metrics
- `lineCap`, `lineJoin`, `miterLimit`, `setLineDash`, `getLineDash`
- `globalCompositeOperation`
- `isPointInPath`, `isPointInStroke`

**WASM advanced**
- Import objects (host functions called from WASM)
- Memory growth beyond initial
- `WebAssembly.Global`
- Multi-value returns, bulk memory ops

**CSS Object Model**
- `document.styleSheets`, `CSSStyleSheet.cssRules`
- `insertRule`, `deleteRule`
- Constructable stylesheets

**eval() (global)**
- Currently not implemented
- Some sites/libraries use it (e.g., JSON eval fallback, code generation)

**Intl (not implemented)**
- `Intl.DateTimeFormat`, `Intl.NumberFormat`, `Intl.Collator`, etc.
- Locale-aware formatting used by many sites

**Generators as iterators**
- Generator objects need full `{value, done}` protocol
- `for...of` needs to consume `Symbol.iterator` returning `{next()}`

**Class features**
- Private fields (`#field`)
- Static initializer blocks
- `class` field declarations

**RegExp improvements (Prelude.fs)**
- Named capture groups (`(?<name>...)`)
- `dotAll` flag (`s`)
- Lookbehind assertions
- `RegExp.prototype[Symbol.match/replace/search/split]`
- `flags`, `source`, `sticky`, `unicode` properties

**FormData (not implemented)**
- `new FormData(form)`, `append`, `get`, `set`, `has`, `delete`, `entries`
- Used by many form submission + fetch workflows

**Blob / File (not implemented)**
- `new Blob(parts, options)`, `slice`, `text()`, `arrayBuffer()`, `stream()`
- `File` extends Blob with `name`, `lastModified`
- `FileReader`

**requestIdleCallback (not implemented)**
- `requestIdleCallback(cb)`, `cancelIdleCallback(id)`
- Used by React scheduler

**CSS.supports (not implemented)**
- `CSS.supports(property, value)` or `CSS.supports(conditionText)`
