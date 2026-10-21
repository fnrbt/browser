module FSharpLayoutCompiler.DomSchema

open System.Text

let private stableSlot (parts: string list) =
    let bytes = Encoding.UTF8.GetBytes(String.concat "/" parts)
    let mutable hash = 1469598103934665603UL
    for b in bytes do
        hash <- hash ^^^ uint64 b
        hash <- hash * 1099511628211UL
    20000L + int64 (hash &&& 0x3FFFFFFFUL)

let recordFieldSlot recordName fieldName =
    stableSlot ["record"; recordName; fieldName]

let unionTagSlot unionName =
    stableSlot ["union"; unionName; "tag"]

let unionFieldSlot unionName caseName fieldName =
    stableSlot ["union"; unionName; caseName; fieldName]

let unionProjectionTagSlot recordName fieldName =
    stableSlot ["record-union"; recordName; fieldName; "tag"]

let unionProjectionFieldSlot recordName fieldName caseName index =
    stableSlot ["record-union"; recordName; fieldName; caseName; string index]

module Globals =
    let domRoot = "__domRoot"
    let domSame = "__domSame"
    let document = "document"
    let scriptElement = "__documentWorldElement"
    let scriptSecondElement = "__documentWorldSecondElement"
    let scriptText = "__documentWorldText"
    let scriptSecondText = "__documentWorldSecondText"
    let nodePrototype = "__documentWorldNodePrototype"
    let documentPrototype = "__documentWorldDocumentPrototype"
    let elementPrototype = "__documentWorldElementPrototype"
    let textPrototype = "__documentWorldTextPrototype"
    let windowPrototype = "__documentWorldWindowPrototype"
    let window = "window"
    let fakeInput = "__documentWorldFakeInput"
    let fakeInputRing = "__documentWorldFakeInputRing"
    let fakeFetch = "__documentWorldFakeFetch"
    let fakeFetchBody = "__documentWorldFakeFetchBody"
    let fakeFetchRing = "__documentWorldFakeFetchRing"
    let scriptTextNode = "__documentWorldTextNode"
    let traceFetch = "__documentWorldTraceFetch"
    let traceFetchBody = "__documentWorldTraceFetchBody"
    let traceFetchRing = "__documentWorldTraceFetchRing"
    let traceHtmlTextNode = "__documentWorldTraceHtmlTextNode"
    let traceStyleElement = "__documentWorldTraceStyleElement"
    let traceScriptNode = "__documentWorldTraceParsedScriptNode"
    let traceScriptElement = "__documentWorldTraceScriptElement"
    let traceScriptTextNode = "__documentWorldTraceScriptTextNode"
    let traceScriptRan = "__documentWorldTraceScriptRan"

module DomNode =
    let typeName = "DomNode"
    let kindField = "kind"
    let parentField = "parent"
    let firstChildField = "firstChild"
    let lastChildField = "lastChild"
    let nextSiblingField = "nextSibling"
    let textField = "text"
    let classNameField = "className"
    let xField = "x"
    let yField = "y"
    let widthField = "width"
    let heightField = "height"
    let styleWidthField = "styleWidth"
    let styleHeightField = "styleHeight"
    let styleRField = "styleR"
    let styleGField = "styleG"
    let styleBField = "styleB"
    let inlineStyleWidthField = "inlineStyleWidth"
    let inlineStyleHeightField = "inlineStyleHeight"
    let inlineStyleRField = "inlineStyleR"
    let inlineStyleGField = "inlineStyleG"
    let inlineStyleBField = "inlineStyleB"
    let dirtyField = "dirty"
    let pendingInputField = "pendingInput"
    let pendingFetchField = "pendingFetch"
    let pendingScriptField = "pendingScript"
    let inputDispatchCountField = "inputDispatchCount"
    let fetchDispatchCountField = "fetchDispatchCount"
    let parentSlot = recordFieldSlot typeName parentField
    let firstChildSlot = recordFieldSlot typeName firstChildField
    let lastChildSlot = recordFieldSlot typeName lastChildField
    let nextSiblingSlot = recordFieldSlot typeName nextSiblingField
    let textSlot = recordFieldSlot typeName textField
    let classNameSlot = recordFieldSlot typeName classNameField
    let xSlot = recordFieldSlot typeName xField
    let ySlot = recordFieldSlot typeName yField
    let widthSlot = recordFieldSlot typeName widthField
    let heightSlot = recordFieldSlot typeName heightField
    let styleWidthSlot = recordFieldSlot typeName styleWidthField
    let styleHeightSlot = recordFieldSlot typeName styleHeightField
    let styleRSlot = recordFieldSlot typeName styleRField
    let styleGSlot = recordFieldSlot typeName styleGField
    let styleBSlot = recordFieldSlot typeName styleBField
    let inlineStyleWidthSlot = recordFieldSlot typeName inlineStyleWidthField
    let inlineStyleHeightSlot = recordFieldSlot typeName inlineStyleHeightField
    let inlineStyleRSlot = recordFieldSlot typeName inlineStyleRField
    let inlineStyleGSlot = recordFieldSlot typeName inlineStyleGField
    let inlineStyleBSlot = recordFieldSlot typeName inlineStyleBField
    let dirtySlot = recordFieldSlot typeName dirtyField
    let pendingInputSlot = recordFieldSlot typeName pendingInputField
    let pendingFetchSlot = recordFieldSlot typeName pendingFetchField
    let pendingScriptSlot = recordFieldSlot typeName pendingScriptField
    let inputDispatchCountSlot = recordFieldSlot typeName inputDispatchCountField
    let fetchDispatchCountSlot = recordFieldSlot typeName fetchDispatchCountField
    let appendChild = "appendChild"
    let removeChild = "removeChild"
    let firstChild = "firstChild"
    let lastChild = "lastChild"
    let nextSibling = "nextSibling"
    let parentNode = "parentNode"
    let textContent = "textContent"
    let className = "className"
    let classList = "classList"
    let style = "style"
    let styleWidth = "width"
    let styleHeight = "height"
    let styleBackgroundColor = "backgroundColor"
    let classListAdd = "add"
    let classListRemove = "remove"
    let classListContains = "contains"
    let classListToggle = "toggle"
    let data = "data"
    let localName = "localName"
    let body = "body"
    let createElement = "createElement"
    let createTextNode = "createTextNode"
    let getFirstChild = "getFirstChild"
    let getTextContent = "getTextContent"
    let getLayoutWidth = "getLayoutWidth"
    let getLayoutHeight = "getLayoutHeight"
    let getInputDispatchCount = "getInputDispatchCount"
    let getFetchDispatchCount = "getFetchDispatchCount"
    let getPendingScriptSource = "__getPendingScriptSource"
    let setPendingScriptSource = "__setPendingScriptSource"

/// The `kind: NodeKind` field of DomNode is not a reference to a separate union object: its
/// case tag and case fields are hidden slots of the node itself (SHARED-HEAP-DOM.md). The
/// fixtures declare `ElementNode of tagName: string | TextNode of text: string` in that order, so
/// the tags are the declaration indexes; a front-end checks the declaration against these.
module NodeKind =
    let typeName = "NodeKind"
    let elementCase = "ElementNode"
    let textCase = "TextNode"
    let elementTag = 0L
    let textTag = 1L
    let tagSlot = unionProjectionTagSlot DomNode.typeName DomNode.kindField
    let caseFieldSlot caseName index = unionProjectionFieldSlot DomNode.typeName DomNode.kindField caseName index
    let elementTagNameSlot = caseFieldSlot elementCase 0
    let textTextSlot = caseFieldSlot textCase 0

module SharedContract =
    let sharedRecordSourceTypes =
        Set.ofList [
            DomNode.typeName
            "SharedDomLowering.DomNode"
            "SharedDomApiLayout.DomNode"
            "DocumentWorldLayout.DomNode"
        ]

    let sharedRecordTypes =
        Set.ofList [
            DomNode.typeName
        ]

    let sharedGlobalNames =
        Set.ofList [
            Globals.domRoot
            Globals.domSame
            Globals.document
            Globals.window
            Globals.documentPrototype
            Globals.elementPrototype
            Globals.textPrototype
            Globals.windowPrototype
        ]

    let isSharedRecordType recordName =
        Set.contains recordName sharedRecordTypes

    let isSharedRecordSourceType typeName =
        Set.contains typeName sharedRecordSourceTypes

    let isSharedGlobalName name =
        Set.contains name sharedGlobalNames
