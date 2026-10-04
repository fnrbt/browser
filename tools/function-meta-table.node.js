// Emits "root\tpath|name|len" lines for every built-in function reachable from the listed globals.
const roots = {};
const G=['Object','Function','Array','String','Number','Boolean','Symbol','Map','Set','WeakMap','WeakSet','WeakRef','FinalizationRegistry','Promise','RegExp','Date','Error','EvalError','RangeError','ReferenceError','SyntaxError','TypeError','URIError','AggregateError','Math','JSON','Reflect','ArrayBuffer','SharedArrayBuffer','Uint8Array','Int8Array','Uint8ClampedArray','Uint16Array','Int16Array','Uint32Array','Int32Array','Float32Array','Float64Array','BigInt64Array','BigUint64Array','DataView','Proxy','BigInt','Atomics','Iterator'];
for (const n of G) if (globalThis[n] !== undefined) roots[n] = globalThis[n];
const F=['parseInt','parseFloat','isNaN','isFinite','decodeURI','decodeURIComponent','encodeURI','encodeURIComponent','escape','unescape','eval','queueMicrotask','structuredClone','setTimeout','setInterval','clearTimeout','clearInterval'];
const ext = {
 '%ArrayIteratorPrototype%': Object.getPrototypeOf([][Symbol.iterator]()),
 '%IteratorPrototype%': Object.getPrototypeOf(Object.getPrototypeOf([][Symbol.iterator]())),
 '%MapIteratorPrototype%': Object.getPrototypeOf(new Map().entries()),
 '%SetIteratorPrototype%': Object.getPrototypeOf(new Set().values()),
 '%StringIteratorPrototype%': Object.getPrototypeOf(''[Symbol.iterator]()),
 '%RegExpStringIteratorPrototype%': Object.getPrototypeOf('a'.matchAll(/a/g)),
 '%GeneratorPrototype%': Object.getPrototypeOf(function*(){}).prototype,
 '%GeneratorFunction%': Object.getPrototypeOf(function*(){}).constructor,
 '%AsyncFunction%': Object.getPrototypeOf(async function(){}).constructor,
 '%TypedArray%': Object.getPrototypeOf(Uint8Array),
};
const syms = ['iterator','asyncIterator','hasInstance','toPrimitive','species','matchAll','match','replace','search','split'];
const out = [];
function emit(root, path, fn) { out.push(root + '\t' + path + '|' + fn.name + '|' + fn.length); }
function one(root, path, o) {
  const names = Object.getOwnPropertyNames(o).sort();
  const keys = names.map(k => [k, k]).concat(syms.map(s => ['@@' + s, Symbol[s]]));
  for (const [label, k] of keys) {
    const d = Object.getOwnPropertyDescriptor(o, k); if (!d) continue;
    if (label === 'prototype' || label === 'constructor') continue;
    if (label.indexOf('.') >= 0 || label.indexOf('|') >= 0) continue;
    const p = path ? path + '.' : '';
    if (typeof d.value === 'function') emit(root, p + label, d.value);
    if (d.get) emit(root, p + '<' + label, d.get);
    if (d.set) emit(root, p + '>' + label, d.set);
  }
}
for (const n of Object.keys(roots)) { const v = roots[n]; if (typeof v === 'function') emit(n, n, v); one(n, n, v); if (typeof v === 'function' && v.prototype) one(n, n + '.prototype', v.prototype); }
for (const n of F) if (typeof globalThis[n] === 'function') emit('globals', n, globalThis[n]);
for (const n of Object.keys(ext)) { const v = ext[n]; if (typeof v === 'function') { emit(n, n, v); one(n, n, v); if (v.prototype) one(n, n + '.prototype', v.prototype); } else one(n, n, v); }
console.log(out.join('\n'));
