/// SVGElement (SVG 2 §4.6.1): so far its GlobalEventHandlers (Events.fs).
module Browser.DomImpl.SVGElement

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let is (node: DomNode) = nodeKind node = 1 && node.namespaceUri = Some svgNamespace
