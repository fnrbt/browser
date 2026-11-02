/// Object graphs for the collector measurement (docs/GC-RENDERING-MEASUREMENT.md), compiled
/// through the FCS path: packed aggregates with root masks, cons cells, options, JS strings,
/// the shapes the DOM, style and layout records take in the VM. The record fields follow
/// engine/MutableDom.fs (DomNode, NodeKind: the typed front-end treats those two names specially, so they are renamed here), engine/IncrementalLayout.fs and engine/Style.fs; Maps are written
/// as the sorted lists of pairs the VM's Map is.
///
/// `gcGraphBench n`: n = text * 1000000 + sizes * 1000 + frames; `text` is the length of a
/// text node in units of 62 characters (0 = a short id only, text kept off the heap). Grows the graph through the live-set steps
/// below (the first `sizes` of them), and at each step runs `frames` rounds of churn:
/// short-lived layout records, a few mutated nodes. JS_GC_STRESS sets how much allocation
/// lies between collections, JS_GC_PAUSE_LOG records them. The result is a checksum of a
/// full walk of the graph after the last collection: a wrong one means the collector or
/// the rooting lost something.
module Browser.FSharpGcGraphBench

type Listener = { EventType: string; CallbackId: int }

type GraphKind =
    | TextNode of string
    | ElementNode of tag: string * attrs: (string * string) list * styles: (string * string) list * listeners: Listener list
    | CommentNode of string

type InteractiveState =
    { mutable IsHovered: bool
      mutable IsFocused: bool
      mutable IsActive: bool }

type GraphNode =
    { id: int
      mutable kind: GraphKind
      mutable children: GraphNode list
      mutable parent: GraphNode option
      mutable dirty: bool
      mutable subtreeDirty: bool
      mutable interactiveState: InteractiveState
      mutable shadowRoot: GraphNode option
      mutable shadowStyles: string option }

type Sides = { Top: float; Right: float; Bottom: float; Left: float }

type Style =
    { Display: int
      Width: float option
      Height: float option
      Margin: Sides
      Padding: Sides
      Border: Sides
      Color: int
      BackgroundColor: int option
      BackgroundImages: string list
      FontFamily: string list
      FontSize: float
      FontWeight: int
      LineHeight: float option
      LetterSpacing: float option
      TextAlign: int
      Position: int
      Top: float option
      Left: float option
      ZIndex: int option
      Opacity: float
      Overflow: int
      Transform: string option
      FlexGrow: float
      FlexShrink: float
      Gap: float
      Extra1: int
      Extra2: int
      Extra3: int
      Extra4: int
      Extra5: int
      Extra6: int
      Extra7: int
      Extra8: int }

type LayoutBox =
    { nodeId: int
      tag: string
      text: string option
      computed: (string * string) list
      style: Style
      x: float
      y: float
      width: float
      height: float
      children: LayoutBox list
      recomputed: bool }

type Block =
    { dom: GraphNode
      layout: LayoutBox }

let private pad = "the quick brown fox jumps over the lazy dog and keeps running "
let private tags = [| "div"; "span"; "p"; "a"; "li"; "td"; "section"; "h2" |]
let private names = [| "class"; "href"; "id"; "style"; "title"; "aria-label" |]
let private props = [| "color"; "display"; "font-size"; "line-height"; "margin-top"; "padding-left"; "width"; "height" |]

let private makeStyle (i: int) (font: string list) : Style =
    let f = float (i % 97)
    let sides = { Top = f; Right = f + 1.0; Bottom = f + 2.0; Left = f + 3.0 }
    { Display = i % 5
      Width = if i % 3 = 0 then Some f else None
      Height = None
      Margin = sides
      Padding = { sides with Left = 1.0 }
      Border = { sides with Top = 2.0 }
      Color = i
      BackgroundColor = if i % 4 = 0 then Some i else None
      BackgroundImages = []
      FontFamily = font
      FontSize = 16.0
      FontWeight = 400
      LineHeight = Some 1.2
      LetterSpacing = None
      TextAlign = 0
      Position = 0
      Top = None
      Left = None
      ZIndex = None
      Opacity = 1.0
      Overflow = 0
      Transform = None
      FlexGrow = 0.0
      FlexShrink = 1.0
      Gap = 0.0
      Extra1 = i
      Extra2 = 0
      Extra3 = 0
      Extra4 = 0
      Extra5 = 0
      Extra6 = 0
      Extra7 = 0
      Extra8 = 0 }

let private makeAttrs (i: int) (count: int) : (string * string) list =
    let mutable acc = []
    let mutable k = 0
    while k < count do
        acc <- (names.[(i + k) % names.Length], "value-" + string (i + k)) :: acc
        k <- k + 1
    acc

let private makeComputed (i: int) (count: int) : (string * string) list =
    let mutable acc = []
    let mutable k = 0
    while k < count do
        acc <- (props.[k % props.Length], "v" + string (i % 251)) :: acc
        k <- k + 1
    acc

let private newState () : InteractiveState = { IsHovered = false; IsFocused = false; IsActive = false }

/// One subtree: a section with `kids` elements, each holding a text node, and its layout.
let private makeBlock (seed: int) (kids: int) (styles: Style[]) (body: string) : Block =
    let sectionNode =
        { id = seed
          kind = ElementNode("section", makeAttrs seed 2, [], [])
          children = []
          parent = None
          dirty = false
          subtreeDirty = false
          interactiveState = newState ()
          shadowRoot = None
          shadowStyles = None }
    let mutable domKids : GraphNode list = []
    let mutable boxKids : LayoutBox list = []
    let mutable i = 0
    while i < kids do
        let n = seed + 1 + i * 2
        let tag = tags.[n % tags.Length]
        let text = body + string n
        let textNode =
            { id = n + 1
              kind = TextNode text
              children = []
              parent = None
              dirty = false
              subtreeDirty = false
              interactiveState = newState ()
              shadowRoot = None
              shadowStyles = None }
        let element =
            { id = n
              kind = ElementNode(tag, makeAttrs n (1 + n % 3), [], [])
              children = [ textNode ]
              parent = Some sectionNode
              dirty = false
              subtreeDirty = false
              interactiveState = newState ()
              shadowRoot = None
              shadowStyles = None }
        textNode.parent <- Some element
        domKids <- element :: domKids
        let style = styles.[n % styles.Length]
        let textBox =
            { nodeId = n + 1
              tag = "text"
              text = Some text
              computed = []
              style = style
              x = 0.0
              y = float i
              width = 300.0
              height = 18.0
              children = []
              recomputed = false }
        let box =
            { nodeId = n
              tag = tag
              text = None
              computed = makeComputed n 12
              style = style
              x = 0.0
              y = float i
              width = 300.0
              height = 18.0
              children = [ textBox ]
              recomputed = false }
        boxKids <- box :: boxKids
        i <- i + 1
    sectionNode.children <- domKids
    let sectionBox =
        { nodeId = seed
          tag = "section"
          text = None
          computed = makeComputed seed 12
          style = styles.[seed % styles.Length]
          x = 0.0
          y = 0.0
          width = 800.0
          height = float kids * 18.0
          children = boxKids
          recomputed = false }
    { dom = sectionNode; layout = sectionBox }

let private blockChecksum (b: Block) : int64 =
    let mutable sum = 0L
    let walkText (n: GraphNode) =
        match n.kind with
        | TextNode t -> int64 t.Length
        | ElementNode(tag, attrs, _, _) -> int64 tag.Length + int64 (List.length attrs)
        | CommentNode _ -> 0L
    for e in b.dom.children do
        sum <- sum + int64 e.id + walkText e
        // Written by `churn` into a node that may be old: lost if a barrier is missing.
        match e.shadowStyles with
        | Some s -> sum <- sum + int64 s.Length
        | None -> ()
        if e.interactiveState.IsHovered then sum <- sum + 1L
        for t in e.children do
            sum <- sum + int64 t.id + walkText t
            match t.parent with
            | Some p -> if p.id <> e.id then sum <- sum + 1000000L
            | None -> sum <- sum + 1000000L
    for box in b.layout.children do
        sum <- sum + int64 box.nodeId + int64 box.style.Extra1 + int64 (List.length box.computed) + int64 box.height
    sum

/// Frame-like garbage: layout records that die at the end of the round. `round` keeps a
/// few nodes dirty, as a style change would.
let private churn (blocks: Block[]) (count: int) (round: int) : int64 =
    let mutable sum = 0L
    let mutable keep : LayoutBox list = []
    let mutable i = 0
    // Spread over the heap: a dirty card near the end of the old generation is the
    // expensive case for the collector's dirty scan.
    let block = blocks.[(round * 7919) % blocks.Length]
    let style = block.layout.style
    while i < count do
        let box =
            { nodeId = i
              tag = "churn"
              text = None
              computed = makeComputed i 4
              style = style
              x = float i
              y = 0.0
              width = 1.0
              height = 1.0
              children = []
              recomputed = true }
        keep <- if i % 64 = 0 then [ box ] else box :: keep
        sum <- sum + int64 box.nodeId
        i <- i + 1
    match block.dom.children with
    | e :: _ ->
        e.dirty <- not e.dirty
        e.interactiveState <- newState ()
        e.shadowStyles <- Some ("dirty-" + string round)
    | [] -> ()
    sum + int64 (List.length keep)

[<Literal>]
let private KidsPerBlock = 64

let gcGraphBench (n: int) : int64 =
    let textUnits = n / 1000000
    let sizes = (n / 1000) % 1000
    let frames = n % 1000
    let font = [ "Inter"; "system-ui"; "sans-serif" ]
    let styles = Array.init 512 (fun i -> makeStyle i font)
    let mutable body = ""
    let mutable u = 0
    while u < textUnits do
        body <- body + pad
        u <- u + 1
    // Only places the steps; the live bytes in the pause log are what is reported.
    let bytesPerBlock = 74000L + 2L * int64 (KidsPerBlock * body.Length)
    let steps = [| 10L; 50L; 100L; 200L; 500L; 800L |]
    let blocks = ResizeArray<Block>()
    let mutable seed = 1
    let mutable sum = 0L
    let mutable step = 0
    while step < sizes && step < steps.Length do
        let target = steps.[step] * 1048576L / bytesPerBlock
        while int64 blocks.Count < target do
            blocks.Add(makeBlock seed KidsPerBlock styles body)
            seed <- seed + 2 * KidsPerBlock + 3
        let all = blocks.ToArray()
        let mutable f = 0
        while f < frames do
            sum <- sum + churn all 200000 (f + step)
            f <- f + 1
        step <- step + 1
    let mutable check = 0L
    let mutable b = 0
    while b < blocks.Count do
        check <- check + blockChecksum blocks.[b]
        b <- b + 1
    check + sum
