/// DocumentFragment (DOM §4.7).
module Browser.DomImpl.DocumentFragment

open Browser
open Browser.MutableDom

let is (node: DomNode) = nodeKind node = 11

let construct (ctx: VmDom.Context) () =
    VmDom.withOwner ctx ctx.Document (fun () -> createElement ctx.Factory "#fragment" [])
