// Compute FNV-1a hash for common property names to find 0x40212B92B6EB047A
var props = [
    "call", "apply", "bind", "prototype", "constructor", "toString",
    "valueOf", "hasOwnProperty", "length", "name", "message",
    "get", "set", "enumerable", "configurable", "writable", "value",
    "next", "done", "then", "catch", "finally",
    "push", "pop", "shift", "unshift", "splice", "slice", "concat",
    "map", "filter", "reduce", "forEach", "find", "findIndex",
    "indexOf", "lastIndexOf", "includes", "some", "every",
    "join", "sort", "reverse", "fill", "flat", "flatMap",
    "keys", "values", "entries", "from", "of", "isArray",
    "assign", "create", "freeze", "defineProperty", "getPrototypeOf",
    "getOwnPropertyDescriptor", "getOwnPropertyNames", "getOwnPropertySymbols",
    "now", "parse", "stringify", "replace", "split", "trim",
    "toLowerCase", "toUpperCase", "match", "search", "startsWith",
    "endsWith", "repeat", "padStart", "padEnd", "charAt", "charCodeAt",
    "codePointAt", "normalize", "compile", "test", "exec",
    "Symbol", "iterator", "toPrimitive", "toStringTag", "hasInstance",
    "species", "isConcatSpreadable", "unscopables",
    "nodeType", "nodeName", "nodeValue", "parentNode", "childNodes",
    "firstChild", "lastChild", "nextSibling", "previousSibling",
    "ownerDocument", "textContent", "innerHTML", "outerHTML",
    "tagName", "className", "classList", "id", "style",
    "attributes", "children", "parentElement",
    "addEventListener", "removeEventListener", "dispatchEvent",
    "createElement", "createTextNode", "createDocumentFragment",
    "getElementById", "getElementsByTagName", "getElementsByClassName",
    "querySelector", "querySelectorAll", "appendChild", "removeChild",
    "insertBefore", "replaceChild", "cloneNode", "contains",
    "document", "window", "navigator", "location", "history",
    "setTimeout", "setInterval", "clearTimeout", "clearInterval",
    "console", "log", "warn", "error", "info", "debug",
    "Math", "max", "min", "abs", "floor", "ceil", "round", "random",
    "pow", "sqrt", "sin", "cos", "tan", "atan2", "PI", "E",
    "JSON", "Array", "Object", "String", "Number", "Boolean", "Date",
    "RegExp", "Error", "TypeError", "ReferenceError", "SyntaxError",
    "RangeError", "Promise", "Map", "Set", "WeakMap", "WeakSet",
    "Proxy", "Reflect", "Symbol",
    // Vue-specific
    "render", "setup", "data", "computed", "methods", "watch",
    "mounted", "created", "beforeMount", "beforeCreate",
    "updated", "beforeUpdate", "destroyed", "beforeDestroy",
    "template", "components", "props", "emits", "expose",
    "reactive", "ref", "computed", "effect", "track", "trigger",
    "createApp", "mount", "unmount", "use", "component", "directive",
    "provide", "inject", "h", "createVNode", "Fragment", "Text",
    "Comment", "Static", "Teleport", "Suspense", "KeepAlive",
    "resolveComponent", "mergeProps", "normalizeClass", "normalizeStyle",
    "toDisplayString", "openBlock", "createBlock", "createElementBlock",
    "createElementVNode", "renderList", "withCtx", "pushScopeId", "popScopeId",
    // More specific
    "proxy", "target", "handler", "receiver",
    "currentRenderingInstance", "instance", "subTree", "vnode",
    "type", "shapeFlag", "children", "el", "component", "anchor",
    "suspense", "transition", "dirs", "dynamicChildren",
    "patchFlag", "dynamicProps", "ctx",
    "rawCurrentTarget", "stopPropagation", "preventDefault",
    // Scheduler
    "queueJob", "queuePostFlushCb", "flushJobs", "flushPostFlushCbs",
    "isFlushing", "isFlushPending", "queue", "pendingPostFlushCbs",
    // Common from minified code
    "_", "__", "$", "$$", "_n", "_c", "_v", "_s", "_e", "_q",
    "default", "exports", "module", "__esModule",
    // Property access patterns
    "deleteProperty", "has", "ownKeys", "isExtensible", "preventExtensions",
    "setPrototypeOf", "getPrototypeOf",
    // DOM API extras
    "setAttribute", "getAttribute", "removeAttribute",
    "dataset", "offsetWidth", "offsetHeight", "scrollTop", "scrollLeft",
    "clientWidth", "clientHeight", "getBoundingClientRect",
    // CSS
    "display", "visibility", "opacity", "color", "background",
    "width", "height", "margin", "padding", "border",
    "position", "top", "left", "right", "bottom", "zIndex",
    "fontSize", "fontWeight", "fontFamily", "lineHeight",
    "textAlign", "textDecoration", "textTransform",
    "overflow", "cursor", "pointerEvents",
    "transform", "transition", "animation",
    // Numbers/conversion
    "toFixed", "toPrecision", "toExponential",
    "isNaN", "isFinite", "isInteger", "isSafeInteger",
    "parseInt", "parseFloat", "MAX_SAFE_INTEGER", "MIN_SAFE_INTEGER",
    "POSITIVE_INFINITY", "NEGATIVE_INFINITY", "EPSILON",
    // Array buffer
    "buffer", "byteLength", "byteOffset",
    // RegExp
    "source", "flags", "global", "ignoreCase", "multiline",
    "sticky", "unicode", "dotAll", "lastIndex"
];

function fnv1a_64(str) {
    // FNV-1a 64-bit on UTF-16 code units
    var h = BigInt("0xcbf29ce484222325");
    var prime = BigInt("0x100000001b3");
    var mask = BigInt("0xffffffffffffffff");
    for (var i = 0; i < str.length; i++) {
        var code = str.charCodeAt(i);
        // low byte
        h = ((h ^ BigInt(code & 0xff)) * prime) & mask;
        // high byte
        h = ((h ^ BigInt((code >> 8) & 0xff)) * prime) & mask;
    }
    return h;
}

var target = BigInt("0x40212B92B6EB047A");
for (var i = 0; i < props.length; i++) {
    if (fnv1a_64(props[i]) === target) {
        console.log("MATCH: " + props[i]);
    }
}
console.log("DONE");
