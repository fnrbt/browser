/// HighLang for the shared-heap DOM node model (SHARED-HEAP-DOM.md), keyed on DomSchema alone -
/// no front-end type information. Used by the typed front-end for the document-world `Native.*`
/// intrinsics and by the harness that installs the JS-visible DOM surface.
module FSharpLayoutCompiler.DomLowering

open Js.IR
open Js.IR.Types
open Rbt.Compiler.FSharpFrontend.LayoutEmit
open Rbt.Compiler.FSharpFrontend.LayoutIntrinsics
open Rbt.Compiler.FSharpFrontend.LayoutShapes

module HL = Js.IR.HighLang

let dwSmiLit value = intLit (smi value)

/// A plain JS object (object tag) that has no hidden storage yet: one JS created.
let private isFreshPlainObject (obj: HL.Expr) =
    let objectTag = 2L
    HL.IfRawBool(
        HL.Op(IAnd W64, [ HL.Op(ICmp(W64, Eq), [ HL.Op(IAnd W64, [ obj; intLit 7L ]); intLit 0L ])
                          HL.Op(ICmp(W64, Ne), [ obj; intLit 0L ]) ]),
        HL.IfRawBool(
            HL.Op(ICmp(W64, Eq), [ HL.Load(W8, LoadKind.stated ValueKind.Int, HL.Op(IAdd W64, [ HL.HeapBase; obj ])); intLit objectTag ]),
            HL.Op(ICmp(W64, Eq),
                [ HL.Load(W32, LoadKind.stated ValueKind.Value,
                    HL.Op(IAdd W64, [ HL.Op(IAdd W64, [ HL.HeapBase; obj ]); intLit Js.QuoteLang.TypedPtr.Offsets.ObjHiddenRef ]))
                  intLit 0L ]),
            intLit 0L),
        intLit 0L)

/// Give a node JS created the fixed layout of the fixture's shared record (TypedLower: SHARED
/// RECORDS) before its first hidden slot is set: its fields' slots, in declaration order, all
/// undefined - what an unset hidden slot reads anyway. The F# code reads the fields at their
/// dense indices.
let reserveFixedLayout (obj: HL.Expr) =
    let undefinedLit = intLit (int64 Js.Value.Tagged.jsUndefined)
    HL.IfRawBool(
        isFreshPlainObject obj,
        List.foldBack
            (fun slot acc -> emitIgnored (sharedAbiValue "hidden_slot_set" [ obj; intLit slot; undefinedLit ]) acc)
            DomSchema.DomNode.fieldSlotsInOrder
            (intLit 0L),
        intLit 0L)

let dwHiddenSet obj slot value =
    let objId = freshIdent "document_world_hidden_target" |> Js.IR.Ident.withKind ValueKind.Value
    HL.Let([ objId ], obj,
        emitIgnored (reserveFixedLayout (HL.Var objId)) (sharedAbiValue "hidden_slot_set" [ HL.Var objId; intLit slot; value ]))

let dwObjectSet obj (name: string) value = javaScriptInteropBuiltin "obj_set_by_val" [ obj; stringLit name; value ]

let dwSeqEffects effects result = List.foldBack emitIgnored effects result

/// Encode the fixture's numeric defaults using the same representation as typed
/// shared-record fields. The literal fast path is the constant form of that encoder.
let numericDefaultEffects node =
    DomSchema.DomNode.numericDefaults
    |> List.map (fun (slot, value) ->
        let stored =
            if value >= -0x10000000L && value < 0x10000000L then dwSmiLit value
            else scannedSlotIntStore (IntValue(W64, Signed)) (intLit value)
        dwHiddenSet node slot stored)

let dwEq left right = HL.Op(ICmp(W64, Eq), [ left; right ])

let kindValue tag caseName payload =
    fsharpUnionNewNamed DomSchema.NodeKind.typeName caseName [ dwSmiLit tag; payload ] [ true ]

/// A fresh fixture node with an ordinary immutable compact union in its hidden kind field.
let createNode (prototypeGlobal: string) (nodeType: int64) (kindCase: string) (tagName: HL.Expr) (textValue: HL.Expr) =
    let nodeId = freshIdent "document_world_node"
    let globalId = freshIdent "document_world_global"
    let protoId = freshIdent "document_world_proto"
    let node = HL.Var nodeId
    let isText = nodeType = 3L
    let kindPayload = if isText then textValue else tagName
    let caseTag = if isText then DomSchema.NodeKind.textTag else DomSchema.NodeKind.elementTag
    let publicDataEffects =
        if isText then [ dwObjectSet node DomSchema.DomNode.data textValue ] else []
    let baseEffects =
        [ dwObjectSet node "nodeType" (dwSmiLit nodeType)
          dwObjectSet node DomSchema.DomNode.localName tagName ]
    let hiddenEffects =
        [ dwHiddenSet node DomSchema.NodeKind.fieldSlot (kindValue caseTag kindCase kindPayload)
          dwHiddenSet node DomSchema.DomNode.parentSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.firstChildSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.lastChildSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.nextSiblingSlot dwJsNullLit
          dwHiddenSet node DomSchema.DomNode.textSlot textValue
          dwHiddenSet node DomSchema.DomNode.classNameSlot (stringLit "")
          dwHiddenSet node DomSchema.DomNode.pendingScriptSlot (stringLit "") ]
        @ numericDefaultEffects node
    HL.Let(
        [ globalId ],
        javaScriptValueBuiltin "load_global_this" [],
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
