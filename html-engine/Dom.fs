/// DOM model - generic elements with namespaces (like the real DOM spec)
module Browser.Dom

/// Element namespace (determines rendering behavior)
type Namespace =
    | HTML
    | SVG
    | MathML

/// DOM Node - the core tree structure
type Node =
    | Element of tag: string * ns: Namespace * attrs: (string * string) list * children: Node list
    | Text of string
    | Comment of string

module Node =
    /// Get tag name (or "#text" / "#comment" for non-elements)
    let tagName = function
        | Element (tag, _, _, _) -> tag
        | Text _ -> "#text"
        | Comment _ -> "#comment"

    /// Get namespace
    let ns = function
        | Element (_, ns, _, _) -> Some ns
        | Text _ | Comment _ -> None

    /// Get attribute value
    let attr key = function
        | Element (_, _, attrs, _) ->
            attrs |> List.tryPick (fun (k, v) -> if k = key then Some v else None)
        | Text _ | Comment _ -> None

    /// Get all attributes
    let attrs = function
        | Element (_, _, attrs, _) -> attrs
        | Text _ | Comment _ -> []

    /// Get children
    let children = function
        | Element (_, _, _, children) -> children
        | Text _ | Comment _ -> []

    /// Get text content
    let textContent = function
        | Text s -> Some s
        | _ -> None

    /// Check if element is in a namespace
    let isNamespace targetNs = function
        | Element (_, ns, _, _) -> ns = targetNs
        | _ -> false

    let isHTML node = isNamespace HTML node
    let isSVG node = isNamespace SVG node
    let isMathML node = isNamespace MathML node

/// Void elements (self-closing, no children)
let voidElements = Set.ofList [
    "area"; "base"; "br"; "col"; "embed"; "hr"; "img"; "input"
    "link"; "meta"; "source"; "track"; "wbr"
]

/// Inline elements (for default display)
let inlineElements = Set.ofList [
    "a"; "abbr"; "acronym"; "b"; "bdo"; "big"; "br"; "button"; "cite"
    "code"; "dfn"; "em"; "i"; "img"; "input"; "kbd"; "label"; "map"
    "object"; "output"; "q"; "samp"; "script"; "select"; "small"
    "span"; "strong"; "sub"; "sup"; "textarea"; "time"; "tt"; "var"
]

let isVoidElement tag = Set.contains tag voidElements
let isInlineElement tag = Set.contains tag inlineElements

// ============================================================================
// DSL helpers for building DOM trees
// ============================================================================

/// Create an HTML element
let el tag attrs children = Element (tag, HTML, attrs, children)

/// Create an SVG element
let svg tag attrs children = Element (tag, SVG, attrs, children)

/// Create a text node
let text s = Text s

/// Create a comment node
let comment s = Comment s

// Common HTML element helpers
let div attrs children = el "div" attrs children
let span attrs children = el "span" attrs children
let p attrs children = el "p" attrs children
let a attrs children = el "a" attrs children
let img attrs = el "img" attrs []
let br () = el "br" [] []
let hr attrs = el "hr" attrs []
let h1 attrs children = el "h1" attrs children
let h2 attrs children = el "h2" attrs children
let h3 attrs children = el "h3" attrs children
let h4 attrs children = el "h4" attrs children
let h5 attrs children = el "h5" attrs children
let h6 attrs children = el "h6" attrs children
let ul attrs children = el "ul" attrs children
let ol attrs children = el "ol" attrs children
let li attrs children = el "li" attrs children
let table attrs children = el "table" attrs children
let tr attrs children = el "tr" attrs children
let td attrs children = el "td" attrs children
let th attrs children = el "th" attrs children

// Common SVG element helpers
let svgRoot attrs children = svg "svg" attrs children
let rect attrs = svg "rect" attrs []
let circle attrs = svg "circle" attrs []
let ellipse attrs = svg "ellipse" attrs []
let line attrs = svg "line" attrs []
let polyline attrs = svg "polyline" attrs []
let polygon attrs = svg "polygon" attrs []
let path attrs = svg "path" attrs []
let g attrs children = svg "g" attrs children
let defs attrs children = svg "defs" attrs children
let svgUse attrs = svg "use" attrs []
let svgText attrs children = svg "text" attrs children

// ============================================================================
// Legacy type alias for gradual migration
// ============================================================================

/// Legacy alias - Element was the old name for Node
type Element = Node
