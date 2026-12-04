/// Comment (DOM §4.14).
module Browser.DomImpl.Comment

open Browser
open Browser.MutableDom

let is (node: DomNode) = match node.kind with CommentNode _ -> true | _ -> false

let construct (ctx: VmDom.Context) (data: string) =
    VmDom.withOwner ctx ctx.Document (fun () -> createComment ctx.Factory data)
