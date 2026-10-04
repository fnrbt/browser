#!/usr/bin/env python3
# Regenerates compiler/QuoteLang/FunctionMetaRuntime.fs from Node's view of the built-ins:
#   node tools/function-meta-table.node.js > table.node.txt
#   python3 tools/function-meta-table.py compiler/QuoteLang/FunctionMetaRuntime.fs   (reads ./table.node.txt)
import collections,sys
rows=collections.OrderedDict()
for line in open('table.node.txt'):
    line=line.rstrip('\n')
    if not line: continue
    root,rest=line.split('\t',1)
    rows.setdefault(root,[]).append(rest)
def esc(s): return s.replace('\\','\\\\').replace('"','\\"')
chunks=[]
for root,items in rows.items():
    # keep each literal under ~1500 chars
    cur=[];n=0
    for it in items:
        if n+len(it)+1>1500 and cur:
            chunks.append(cur);cur=[];n=0
        cur.append(it);n+=len(it)+1
    if cur: chunks.append(cur)
applies='\n'.join('       "%s"' % esc('\\n'.join(c)+'\\n').replace('\\\\n','\\n') for c in chunks)
src='''/// Spec `name` and `length` of the built-in functions.
///
/// GENERATED TABLE (`table`, at the end): the lines are what Node 24 reports for every function
/// reachable from the standard globals (tools/function-meta-table.node.js and .py,
/// `path|name|length`; a path segment `<key` / `>key` is the getter / setter of an
/// accessor, `@@x` the well-known symbol `Symbol.x`). After the runtime is installed,
/// each path that exists in this engine gets that name and length as the function's
/// intrinsic metadata (JsHeap.functionMetaSet: the header name and the length bits of the
/// call-metadata word), so `name` / `length` read, reflect and redefine like any other
/// function's. Paths the engine does not have are skipped.
module Js.QuoteLang.FunctionMetaRuntime

open Microsoft.FSharp.Quotations
module JsHeap = Js.QuoteLang.JsHeap
module ContextSlot = Js.QuoteLang.CoroutineLayout.ContextSlot

let functionMetaQuotation : Expr<JsHeap.Value> =
    <@
        let rec usable (value: JsHeap.Value) =
            let kind = JsHeap.kind value
            kind <> JsHeap.ValueKind.undefined && kind <> JsHeap.ValueKind.null_

        and isObjectLike (value: JsHeap.Value) =
            let kind = JsHeap.kind value
            kind = JsHeap.ValueKind.object || kind = JsHeap.ValueKind.function_ || kind = JsHeap.ValueKind.array

        and addRoot (roots: JsHeap.Value) (name: JsHeap.Value) (value: JsHeap.Value) =
            if usable value then JsHeap.defineOwnDataByValue roots name value |> ignore

        and apply (table: JsHeap.Value) =
            let globalObj = JsHeap.globalThis()
            let symbolCtor = JsHeap.get globalObj (JsHeap.nameLiteral "Symbol")
            // Path roots: the intrinsics no global names; anything else is a global.
            let roots = JsHeap.newObject()
            let intrinsics = JsHeap.runtimeContextGet JsHeap.RuntimeContextSlot.iteratorIntrinsics
            addRoot roots (JsHeap.stringLiteral "%ArrayIteratorPrototype%") (JsHeap.runtimeContextGet JsHeap.RuntimeContextSlot.arrayIteratorPrototype)
            addRoot roots (JsHeap.stringLiteral "%GeneratorPrototype%") (JsHeap.runtimeContextGet ContextSlot.generatorPrototype)
            if JsHeap.kind intrinsics = JsHeap.ValueKind.array then
                addRoot roots (JsHeap.stringLiteral "%IteratorPrototype%") (JsHeap.arrayGet intrinsics JsHeap.IteratorIntrinsic.iteratorPrototype)
                addRoot roots (JsHeap.stringLiteral "%MapIteratorPrototype%") (JsHeap.arrayGet intrinsics JsHeap.IteratorIntrinsic.mapIteratorPrototype)
                addRoot roots (JsHeap.stringLiteral "%SetIteratorPrototype%") (JsHeap.arrayGet intrinsics JsHeap.IteratorIntrinsic.setIteratorPrototype)
                addRoot roots (JsHeap.stringLiteral "%StringIteratorPrototype%") (JsHeap.arrayGet intrinsics JsHeap.IteratorIntrinsic.stringIteratorPrototype)
                addRoot roots (JsHeap.stringLiteral "%RegExpStringIteratorPrototype%") (JsHeap.arrayGet intrinsics JsHeap.IteratorIntrinsic.regExpStringIteratorPrototype)
            let n = JsHeap.stringLength table
            let mutable pos = 0L
            while pos < n do
                let mutable p1 = pos
                while p1 < n && JsHeap.stringCharCodeAt table p1 <> 124L do
                    p1 <- p1 + 1L
                let mutable p2 = p1 + 1L
                while p2 < n && JsHeap.stringCharCodeAt table p2 <> 124L do
                    p2 <- p2 + 1L
                let mutable p3 = p2 + 1L
                let mutable length = 0L
                while p3 < n && JsHeap.stringCharCodeAt table p3 <> 10L do
                    length <- length * 10L + (JsHeap.stringCharCodeAt table p3 - 48L)
                    p3 <- p3 + 1L
                // Walk the path [pos, p1).
                let mutable current = roots
                let mutable first = true
                let mutable segStart = pos
                while segStart < p1 && isObjectLike current do
                    let mutable segEnd = segStart
                    while segEnd < p1 && JsHeap.stringCharCodeAt table segEnd <> 46L do
                        segEnd <- segEnd + 1L
                    let c0 = JsHeap.stringCharCodeAt table segStart
                    let accessor = c0 = 60L || c0 = 62L
                    let keyStart = if accessor then segStart + 1L else segStart
                    let key =
                        if segEnd - keyStart > 2L
                           && JsHeap.stringCharCodeAt table keyStart = 64L
                           && JsHeap.stringCharCodeAt table (keyStart + 1L) = 64L then
                            JsHeap.getByValue symbolCtor (JsHeap.stringSlice table (keyStart + 2L) (segEnd - keyStart - 2L))
                        else
                            JsHeap.stringSlice table keyStart (segEnd - keyStart)
                    if not (usable key) then
                        current <- JsHeap.undefined()
                    elif accessor then
                        let descriptor = JsHeap.getOwnPropertyDescriptor current key
                        current <-
                            if isObjectLike descriptor then
                                (if c0 = 60L then JsHeap.get descriptor (JsHeap.nameLiteral "get")
                                 else JsHeap.get descriptor (JsHeap.nameLiteral "set"))
                            else JsHeap.undefined()
                    elif first then
                        let rooted = JsHeap.getByValue roots key
                        current <- if usable rooted then rooted else JsHeap.getByValue globalObj key
                    else
                        current <- JsHeap.getByValue current key
                    first <- false
                    segStart <- segEnd + 1L
                if JsHeap.kind current = JsHeap.ValueKind.function_ then
                    let triple = JsHeap.newArray 0L
                    JsHeap.arrayPush triple current |> ignore
                    JsHeap.arrayPush triple (JsHeap.stringSlice table (p1 + 1L) (p2 - p1 - 1L)) |> ignore
                    JsHeap.arrayPush triple (JsHeap.int length) |> ignore
                    JsHeap.functionMetaSet triple |> ignore
                pos <- p3 + 1L
            JsHeap.undefined()

        apply (JsHeap.runtimeScratchRoot0())
    @>

/// The table, in chunks (one runtime string each, handed to the quotation above).
let table : string[] =
    [|
__APPLIES__
    |]
'''
open(sys.argv[1],'w').write(src.replace('__APPLIES__',applies))
print(len(chunks),'chunks')
