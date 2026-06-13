module FcsLayoutCompiler.DomSchema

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
    let windowPrototype = "__documentWorldWindowPrototype"
    let window = "window"
    let fakeInput = "__documentWorldFakeInput"
    let fakeInputRing = "__documentWorldFakeInputRing"
    let fakeFetch = "__documentWorldFakeFetch"
    let fakeFetchBody = "__documentWorldFakeFetchBody"
    let fakeFetchRing = "__documentWorldFakeFetchRing"

module DomNode =
    let typeName = "DomNode"
    let kindField = "kind"
    let parentField = "parent"
    let firstChildField = "firstChild"
    let lastChildField = "lastChild"
    let nextSiblingField = "nextSibling"
    let textField = "text"
    let xField = "x"
    let yField = "y"
    let widthField = "width"
    let heightField = "height"
    let dirtyField = "dirty"
    let parentSlot = recordFieldSlot typeName parentField
    let firstChildSlot = recordFieldSlot typeName firstChildField
    let lastChildSlot = recordFieldSlot typeName lastChildField
    let nextSiblingSlot = recordFieldSlot typeName nextSiblingField
    let textSlot = recordFieldSlot typeName textField
    let xSlot = recordFieldSlot typeName xField
    let ySlot = recordFieldSlot typeName yField
    let widthSlot = recordFieldSlot typeName widthField
    let heightSlot = recordFieldSlot typeName heightField
    let dirtySlot = recordFieldSlot typeName dirtyField
    let appendChild = "appendChild"
    let firstChild = "firstChild"
    let lastChild = "lastChild"
    let nextSibling = "nextSibling"
    let parentNode = "parentNode"
    let textContent = "textContent"
    let localName = "localName"
    let body = "body"
    let createElement = "createElement"
    let getFirstChild = "getFirstChild"
    let getTextContent = "getTextContent"
    let getLayoutWidth = "getLayoutWidth"
    let getLayoutHeight = "getLayoutHeight"
