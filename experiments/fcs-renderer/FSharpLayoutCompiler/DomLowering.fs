/// HighLang for the shared-heap DOM node model (SHARED-HEAP-DOM.md), keyed on DomSchema alone -
/// no front-end type information. Used by the typed front-end for the document-world `Native.*`
/// intrinsics and by the harness that installs the JS-visible DOM surface.
module FSharpLayoutCompiler.DomLowering

open Js.IR
open Js.IR.Types
open FSharpLayoutCompiler.LayoutEmit
open FSharpLayoutCompiler.LayoutIntrinsics

module HL = Js.IR.HighLang

let dwSmiLit value = intLit (smi value)

let dwHiddenSet obj slot value = sharedAbiBuiltin "hidden_slot_set" [ obj; intLit slot; value ]

let dwObjectSet obj (name: string) value = javaScriptInteropBuiltin "obj_set_by_val" [ obj; stringLit name; value ]

let dwSeqEffects effects result = List.foldBack emitIgnored effects result

let dwEq left right = HL.Op(ICmp(W64, Eq), [ left; right ])

/// A fresh DOM node: an object of `prototypeGlobal`'s prototype carrying the DomNode view - every
/// hidden slot initialised, `kind` projected onto the node (`kindCase` is "ElementNode" or
/// "TextNode").
let createNode (prototypeGlobal: string) (nodeType: int64) (kindCase: string) (tagName: HL.Expr) (textValue: HL.Expr) =
    let nodeId = freshIdent "document_world_node"
    let globalId = freshIdent "document_world_global"
    let protoId = freshIdent "document_world_proto"
    let node = HL.Var nodeId
    let caseTag, caseFieldSlot =
        match kindCase with
        | "ElementNode" -> DomSchema.NodeKind.elementTag, DomSchema.NodeKind.elementTagNameSlot
        | "TextNode" -> DomSchema.NodeKind.textTag, DomSchema.NodeKind.textTextSlot
        | _ -> failwithf "Unknown document-world node kind '%s'" kindCase
    let publicDataEffects =
        if kindCase = "TextNode" then [ dwObjectSet node DomSchema.DomNode.data textValue ] else []
    let baseEffects =
        [ dwObjectSet node "nodeType" (dwSmiLit nodeType)
          dwObjectSet node DomSchema.DomNode.localName tagName ]
    let hiddenEffects =
        [ dwHiddenSet node DomSchema.NodeKind.tagSlot (dwSmiLit caseTag)
          dwHiddenSet node caseFieldSlot (if kindCase = "TextNode" then textValue else tagName)
          dwHiddenSet node DomSchema.DomNode.parentSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.firstChildSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.lastChildSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.nextSiblingSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.textSlot textValue
          dwHiddenSet node DomSchema.DomNode.classNameSlot (stringLit "")
          dwHiddenSet node DomSchema.DomNode.xSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.ySlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.widthSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.heightSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleWidthSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleHeightSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleRSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleGSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.styleBSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleWidthSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleHeightSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleRSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleGSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.inlineStyleBSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.dirtySlot (dwSmiLit 1L)
          dwHiddenSet node DomSchema.DomNode.pendingInputSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.pendingFetchSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.pendingScriptSlot (stringLit "")
          dwHiddenSet node DomSchema.DomNode.inputDispatchCountSlot (dwSmiLit 0L)
          dwHiddenSet node DomSchema.DomNode.fetchDispatchCountSlot (dwSmiLit 0L) ]
    HL.Let(
        [ globalId ],
        javaScriptInteropBuiltin "load_global_this" [],
        HL.Let(
            [ protoId ],
            javaScriptInteropBuiltin "obj_get_by_val" [ HL.Var globalId; stringLit prototypeGlobal ],
            HL.Let(
                [ nodeId ],
                javaScriptInteropBuiltin "obj_create" [ HL.Var protoId ],
                dwSeqEffects (baseEffects @ publicDataEffects @ hiddenEffects) node)))

/// `parent.appendChild child` for a child that is not attached anywhere: link it last.
let appendChild (parent: HL.Expr) (child: HL.Expr) =
    let firstChild = freshIdent "document_world_first_child"
    let lastChild = freshIdent "document_world_last_child"
    let first = HL.Var firstChild
    let last = HL.Var lastChild
    let link =
        HL.IfRawBool(
            dwEq first dwJsNullLit,
            dwHiddenSet parent DomSchema.DomNode.firstChildSlot child,
            dwHiddenSet last DomSchema.DomNode.nextSiblingSlot child)
    let effects =
        [ link
          dwHiddenSet parent DomSchema.DomNode.lastChildSlot child
          dwHiddenSet parent DomSchema.DomNode.dirtySlot (dwSmiLit 1L)
          dwHiddenSet child DomSchema.DomNode.parentSlot parent
          dwHiddenSet child DomSchema.DomNode.nextSiblingSlot dwJsNullLit ]
    HL.Let(
        [ firstChild ],
        hiddenSlotGet parent DomSchema.DomNode.firstChildSlot,
        HL.Let([ lastChild ], hiddenSlotGet parent DomSchema.DomNode.lastChildSlot, dwSeqEffects effects child))
