// A property keyed by a (heap) symbol was lost once a collection had moved the symbol.
// Run: SUSPEND_PROBE=<this file> dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Node: "1:1:true,object,true"   engine before the fix (2026-10-04): "undefined:0:false,undefined,false"
// Two causes, both fixed:
//  1. The property key of a symbol was "@@s<address>" (to_string / symbol_to_key /
//     obj_get_by_val / js_in / defineProperty key helpers), and every collection moves the
//     symbol. The key is now "@@s<id>": symbol_alloc numbers symbols from a counter in a
//     runtime context slot and keeps the id in the last slot of the symbol's property
//     array; Object.getOwnPropertySymbols finds the symbol of a key in
//     RuntimeContextSlot.symbolsByKey.
//  2. The collector sized every tag-5 object as 8 bytes and scanned one word. That is the
//     layout of a box (compiler/IR/LowerToLowIR.fs BoxLayout, slotCount 1); a symbol
//     (symbol_alloc, slotCount 4) has the 24-byte object layout, so a moved symbol kept
//     only its header and shape id - description, prototype link and id were gone, and
//     `Symbol.species.toString()` threw. objectSizeAt / scanObject in js/Runtime/Builtins.fs
//     now tell the two apart by slotCount.
function gc() { try { __forceMinorGC() } catch (e) {} }
var s = Symbol('u'); var o = {}; o[s] = 1;
var junk = []; for (var i = 0; i < 200000; i++) junk.push({ i: i });
gc(); gc();
log(o[s] + ':' + Object.getOwnPropertySymbols(o).length + ':' + (Object.getOwnPropertySymbols(o)[0] === s));
log(typeof Object.getOwnPropertyDescriptor(Array, Symbol.species));
log(Array[Symbol.species] === Array);
