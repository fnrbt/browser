/// MathML layout and rendering engine.
/// Handles baseline-relative layout for mathematical notation.
module Browser.MathLayout

open Browser.DrawOp
open Browser.MutableDom

// ── Types ──────────────────────────────────────────────────────────────

/// A laid-out math box with baseline-relative metrics.
/// Ascent is baseline-to-top (positive up), Descent is baseline-to-bottom (positive down).
/// Drawing ops are relative to (0, baseline-y).
type MathBox = {
    Width: float
    Ascent: float
    Descent: float
    Ops: DrawOp list
}

/// Operator dictionary entry for spacing and stretching.
type OperatorInfo = {
    Lspace: float   // em units
    Rspace: float   // em units
    Stretchy: bool
    LargeOp: bool
    Fence: bool
}

/// Context threaded through recursive layout.
type MathContext = {
    FontSize: float
    Color: Color
    Families: string list
    Weight: int
    Italic: bool
    DisplayStyle: bool
}

// ── Operator Dictionary ────────────────────────────────────────────────

let private thin = 3.0 / 18.0
let private med = 4.0 / 18.0
let private thick = 5.0 / 18.0

let private defaultOp = { Lspace = 0.0; Rspace = 0.0; Stretchy = false; LargeOp = false; Fence = false }

let private operatorDict =
    [
        // Fences
        "(", { defaultOp with Stretchy = true; Fence = true }
        ")", { defaultOp with Stretchy = true; Fence = true }
        "[", { defaultOp with Stretchy = true; Fence = true }
        "]", { defaultOp with Stretchy = true; Fence = true }
        "{", { defaultOp with Stretchy = true; Fence = true }
        "}", { defaultOp with Stretchy = true; Fence = true }
        "\u230A", { defaultOp with Stretchy = true; Fence = true } // floor left
        "\u230B", { defaultOp with Stretchy = true; Fence = true } // floor right
        "\u2308", { defaultOp with Stretchy = true; Fence = true } // ceil left
        "\u2309", { defaultOp with Stretchy = true; Fence = true } // ceil right
        "|", { defaultOp with Stretchy = true; Fence = true }
        "\u2016", { defaultOp with Stretchy = true; Fence = true } // double bar
        "\u27E8", { defaultOp with Stretchy = true; Fence = true } // angle left
        "\u27E9", { defaultOp with Stretchy = true; Fence = true } // angle right

        // Binary operators (medium spacing)
        "+", { defaultOp with Lspace = med; Rspace = med }
        "\u2212", { defaultOp with Lspace = med; Rspace = med } // minus
        "-", { defaultOp with Lspace = med; Rspace = med }
        "\u00B1", { defaultOp with Lspace = med; Rspace = med } // plus-minus
        "\u2213", { defaultOp with Lspace = med; Rspace = med } // minus-plus
        "\u00D7", { defaultOp with Lspace = med; Rspace = med } // times
        "\u00F7", { defaultOp with Lspace = med; Rspace = med } // divide
        "\u22C5", { defaultOp with Lspace = med; Rspace = med } // dot
        "\u2217", { defaultOp with Lspace = med; Rspace = med } // asterisk
        "\u2229", { defaultOp with Lspace = med; Rspace = med } // cap
        "\u222A", { defaultOp with Lspace = med; Rspace = med } // cup
        "\u2227", { defaultOp with Lspace = med; Rspace = med } // and
        "\u2228", { defaultOp with Lspace = med; Rspace = med } // or
        "\u2295", { defaultOp with Lspace = med; Rspace = med } // oplus
        "\u2297", { defaultOp with Lspace = med; Rspace = med } // otimes

        // Relations (thick spacing)
        "=", { defaultOp with Lspace = thick; Rspace = thick }
        "\u2260", { defaultOp with Lspace = thick; Rspace = thick } // neq
        "<", { defaultOp with Lspace = thick; Rspace = thick }
        ">", { defaultOp with Lspace = thick; Rspace = thick }
        "\u2264", { defaultOp with Lspace = thick; Rspace = thick } // leq
        "\u2265", { defaultOp with Lspace = thick; Rspace = thick } // geq
        "\u226A", { defaultOp with Lspace = thick; Rspace = thick } // ll
        "\u226B", { defaultOp with Lspace = thick; Rspace = thick } // gg
        "\u2248", { defaultOp with Lspace = thick; Rspace = thick } // approx
        "\u2261", { defaultOp with Lspace = thick; Rspace = thick } // equiv
        "\u223C", { defaultOp with Lspace = thick; Rspace = thick } // sim
        "\u2245", { defaultOp with Lspace = thick; Rspace = thick } // cong
        "\u221D", { defaultOp with Lspace = thick; Rspace = thick } // propto
        "\u2208", { defaultOp with Lspace = thick; Rspace = thick } // in
        "\u2209", { defaultOp with Lspace = thick; Rspace = thick } // notin
        "\u2282", { defaultOp with Lspace = thick; Rspace = thick } // subset
        "\u2283", { defaultOp with Lspace = thick; Rspace = thick } // supset
        "\u2286", { defaultOp with Lspace = thick; Rspace = thick } // subseteq
        "\u2287", { defaultOp with Lspace = thick; Rspace = thick } // supseteq
        "\u22A2", { defaultOp with Lspace = thick; Rspace = thick } // vdash
        "\u22A8", { defaultOp with Lspace = thick; Rspace = thick } // models
        "\u2192", { defaultOp with Lspace = thick; Rspace = thick } // rightarrow
        "\u2190", { defaultOp with Lspace = thick; Rspace = thick } // leftarrow
        "\u21D2", { defaultOp with Lspace = thick; Rspace = thick } // Rightarrow
        "\u21D0", { defaultOp with Lspace = thick; Rspace = thick } // Leftarrow
        "\u2194", { defaultOp with Lspace = thick; Rspace = thick } // leftrightarrow
        "\u21D4", { defaultOp with Lspace = thick; Rspace = thick } // Leftrightarrow

        // Punctuation (thin right spacing only)
        ",", { defaultOp with Rspace = thin }
        ";", { defaultOp with Rspace = thin }
        ":", { defaultOp with Lspace = thin; Rspace = thin }
        "!", { defaultOp with Lspace = thin }

        // Large operators
        "\u2211", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // sum
        "\u220F", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // prod
        "\u222B", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // int
        "\u222C", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // iint
        "\u222D", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // iiint
        "\u222E", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // oint
        "\u22C0", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // bigwedge
        "\u22C1", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // bigvee
        "\u22C2", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // bigcap
        "\u22C3", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // bigcup
        "\u2A01", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // bigoplus
        "\u2A02", { defaultOp with Lspace = thin; Rspace = thin; LargeOp = true } // bigotimes

        // Stretchy vertical bars and arrows
        "\u2191", { defaultOp with Stretchy = true } // uparrow
        "\u2193", { defaultOp with Stretchy = true } // downarrow
        "\u2195", { defaultOp with Stretchy = true } // updownarrow
    ] |> Map.ofList

let private lookupOp (ch: string) =
    Map.tryFind ch operatorDict |> Option.defaultValue defaultOp

// ── Mathvariant character mapping ──────────────────────────────────────

let private mapCharVariant (variant: string) (c: char) : char =
    let code = int c
    match variant with
    | "bold" ->
        if c >= 'A' && c <= 'Z' then char (0x1D400 + code - int 'A')
        elif c >= 'a' && c <= 'z' then char (0x1D41A + code - int 'a')
        elif c >= '0' && c <= '9' then char (0x1D7CE + code - int '0')
        else c
    | "italic" ->
        if c >= 'A' && c <= 'Z' then char (0x1D434 + code - int 'A')
        elif c >= 'a' && c <= 'z' then
            if c = 'h' then '\u210E'
            else char (0x1D44E + code - int 'a')
        else c
    | "bold-italic" ->
        if c >= 'A' && c <= 'Z' then char (0x1D468 + code - int 'A')
        elif c >= 'a' && c <= 'z' then char (0x1D482 + code - int 'a')
        else c
    | "double-struck" ->
        if c >= 'A' && c <= 'Z' then
            match c with
            | 'C' -> '\u2102' | 'H' -> '\u210D' | 'N' -> '\u2115'
            | 'P' -> '\u2119' | 'Q' -> '\u211A' | 'R' -> '\u211D' | 'Z' -> '\u2124'
            | _ -> char (0x1D538 + code - int 'A')
        elif c >= 'a' && c <= 'z' then char (0x1D552 + code - int 'a')
        elif c >= '0' && c <= '9' then char (0x1D7D8 + code - int '0')
        else c
    | "fraktur" ->
        if c >= 'A' && c <= 'Z' then
            match c with
            | 'C' -> '\u212D' | 'H' -> '\u210C' | 'I' -> '\u2111'
            | 'R' -> '\u211C' | 'Z' -> '\u2128'
            | _ -> char (0x1D504 + code - int 'A')
        elif c >= 'a' && c <= 'z' then char (0x1D51E + code - int 'a')
        else c
    | "script" ->
        if c >= 'A' && c <= 'Z' then
            match c with
            | 'B' -> '\u212C' | 'E' -> '\u2130' | 'F' -> '\u2131'
            | 'H' -> '\u210B' | 'I' -> '\u2110' | 'L' -> '\u2112'
            | 'M' -> '\u2133' | 'R' -> '\u211B'
            | _ -> char (0x1D49C + code - int 'A')
        elif c >= 'a' && c <= 'z' then
            match c with
            | 'e' -> '\u212F' | 'g' -> '\u210A' | 'o' -> '\u2134'
            | _ -> char (0x1D4B6 + code - int 'a')
        else c
    | _ -> c

let private applyMathvariant (variant: string) (text: string) : string =
    if variant = "normal" || variant = "" then text
    else text |> String.map (mapCharVariant variant)

// ── Text measurement helpers ───────────────────────────────────────────

let private makeStyle (ctx: MathContext) : Browser.Style.Style =
    { Browser.Style.Style.defaults with
        FontSize = ctx.FontSize
        FontFamily = ctx.Families
        FontWeight = if ctx.Weight >= 700 then Browser.Style.Bold else Browser.Style.Normal
        FontStyle = if ctx.Italic then Browser.Style.Italic else Browser.Style.NormalStyle
        Color = ctx.Color }

let private measureText (ctx: MathContext) (text: string) : float =
    let style = makeStyle ctx
    Browser.TextMetrics.measureTextForStyle style text

let private textMetrics (ctx: MathContext) : Browser.TextMetrics.ScaledMetrics =
    let style = makeStyle ctx
    Browser.TextMetrics.metricsForStyle style

let private textOps (ctx: MathContext) (text: string) (x: float) (y: float) : DrawOp list =
    [ SetFont(ctx.Families, ctx.FontSize, ctx.Weight, ctx.Italic)
      FillText(text, x, y) ]

/// Create a MathBox from text content.
let private textBox (ctx: MathContext) (text: string) : MathBox =
    if text.Length = 0 then
        { Width = 0.0; Ascent = 0.0; Descent = 0.0; Ops = [] }
    else
        let w = measureText ctx text
        let m = textMetrics ctx
        let ascent = abs m.Ascender
        let descent = abs m.Descender
        let ops =
            [ SetFillColor ctx.Color ]
            @ textOps ctx text 0.0 0.0
        { Width = w; Ascent = ascent; Descent = descent; Ops = ops }

/// Empty box (for missing children, etc.)
let private emptyBox = { Width = 0.0; Ascent = 0.0; Descent = 0.0; Ops = [] }

// ── Cache for paint pass ───────────────────────────────────────────────

/// Cache of laid-out MathBoxes keyed by node ID, populated during measure.
let mutable private mathBoxCache : Map<NodeId, MathBox> = Map.empty

// ── Helper: parse attribute lengths ────────────────────────────────────

let private parseEmLength (fontSize: float) (s: string) : float option =
    let s = s.Trim()
    if s.EndsWith("em") then
        try Some (float (s.Substring(0, s.Length - 2)) * fontSize) with _ -> None
    elif s.EndsWith("px") then
        try Some (float (s.Substring(0, s.Length - 2))) with _ -> None
    elif s.EndsWith("pt") then
        try Some (float (s.Substring(0, s.Length - 2)) * 4.0 / 3.0) with _ -> None
    elif s.EndsWith("ex") then
        try Some (float (s.Substring(0, s.Length - 2)) * fontSize * 0.5) with _ -> None
    elif s.EndsWith("%") then
        try Some (float (s.Substring(0, s.Length - 1)) / 100.0 * fontSize) with _ -> None
    else
        try Some (float s) with _ -> None

// ── Translate ops helper ───────────────────────────────────────────────

let private translateOps (dx: float) (dy: float) (ops: DrawOp list) : DrawOp list =
    if ops.IsEmpty then []
    elif dx = 0.0 && dy = 0.0 then ops
    else [ Save; Translate(dx, dy) ] @ ops @ [ Restore ]

// ── Get element children (skip text whitespace nodes) ──────────────────

let private elementChildren (node: DomNode) : DomNode list =
    node.children |> List.filter (fun c ->
        match c.kind with
        | ElementNode _ -> true
        | TextNode t -> t.Trim().Length > 0
        | _ -> false)

/// Get attributes of a node.
let private nodeAttrs (node: DomNode) : Map<string, string> =
    match node.kind with
    | ElementNode (_, attrs, _, _) -> attrs
    | _ -> Map.empty

/// Get tag name of a node.
let private nodeTag (node: DomNode) : string =
    match node.kind with
    | ElementNode (tag, _, _, _) -> tag
    | _ -> ""

/// Get all text content recursively.
let private allText (node: DomNode) : string =
    MutableDom.getTextContent node

// ── Parse color ────────────────────────────────────────────────────────

let private tryParseColor (s: string) : Color option =
    let s = s.Trim().ToLowerInvariant()
    if s.StartsWith("#") && s.Length = 7 then
        try
            let r = System.Convert.ToByte(s.Substring(1, 2), 16)
            let g = System.Convert.ToByte(s.Substring(3, 2), 16)
            let b = System.Convert.ToByte(s.Substring(5, 2), 16)
            Some (Color.rgb r g b)
        with
        | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
        | _ -> None
    elif s.StartsWith("#") && s.Length = 4 then
        try
            let r = System.Convert.ToByte(string s.[1] + string s.[1], 16)
            let g = System.Convert.ToByte(string s.[2] + string s.[2], 16)
            let b = System.Convert.ToByte(string s.[3] + string s.[3], 16)
            Some (Color.rgb r g b)
        with
        | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
        | _ -> None
    else
        match s with
        | "black" -> Some Color.black
        | "white" -> Some Color.white
        | "red" -> Some (Color.rgb 255uy 0uy 0uy)
        | "green" -> Some (Color.rgb 0uy 128uy 0uy)
        | "blue" -> Some (Color.rgb 0uy 0uy 255uy)
        | "yellow" -> Some (Color.rgb 255uy 255uy 0uy)
        | "cyan" | "aqua" -> Some (Color.rgb 0uy 255uy 255uy)
        | "magenta" | "fuchsia" -> Some (Color.rgb 255uy 0uy 255uy)
        | "orange" -> Some (Color.rgb 255uy 165uy 0uy)
        | "gray" | "grey" -> Some (Color.gray 128uy)
        | _ -> None

// ── Token element layout ───────────────────────────────────────────────

let private layoutMi (node: DomNode) (ctx: MathContext) : MathBox =
    let text = (allText node).Trim()
    let attrs = nodeAttrs node
    let variant = attrs.TryFind "mathvariant" |> Option.defaultValue ""
    let text =
        if variant <> "" && variant <> "normal" then
            applyMathvariant variant text
        else text
    let ctx =
        if variant = "normal" then { ctx with Italic = false }
        elif text.Length = 1 && variant = "" then { ctx with Italic = true }
        elif variant = "bold" then { ctx with Weight = 700; Italic = false }
        elif variant = "bold-italic" then { ctx with Weight = 700; Italic = true }
        elif variant = "italic" then { ctx with Italic = true }
        else { ctx with Italic = false }
    textBox ctx text

let private layoutMn (node: DomNode) (ctx: MathContext) : MathBox =
    let text = (allText node).Trim()
    let ctx = { ctx with Italic = false }
    textBox ctx text

let private layoutMo (node: DomNode) (ctx: MathContext) : MathBox =
    let text = (allText node).Trim()
    let attrs = nodeAttrs node
    let opInfo = lookupOp text
    let ctx = { ctx with Italic = false }
    let ctx =
        if opInfo.LargeOp && ctx.DisplayStyle then
            { ctx with FontSize = ctx.FontSize * 1.4 }
        else ctx
    let box = textBox ctx text
    let lspace =
        match attrs.TryFind "lspace" with
        | Some s -> parseEmLength ctx.FontSize s |> Option.defaultValue (opInfo.Lspace * ctx.FontSize)
        | None -> opInfo.Lspace * ctx.FontSize
    let rspace =
        match attrs.TryFind "rspace" with
        | Some s -> parseEmLength ctx.FontSize s |> Option.defaultValue (opInfo.Rspace * ctx.FontSize)
        | None -> opInfo.Rspace * ctx.FontSize
    { box with
        Width = box.Width + lspace + rspace
        Ops = translateOps lspace 0.0 box.Ops }

let private layoutMtext (node: DomNode) (ctx: MathContext) : MathBox =
    let text = allText node
    let ctx = { ctx with Italic = false }
    textBox ctx text

let private layoutMs (node: DomNode) (ctx: MathContext) : MathBox =
    let text = allText node
    let attrs = nodeAttrs node
    let lquote = attrs.TryFind "lquote" |> Option.defaultValue "\u201C"
    let rquote = attrs.TryFind "rquote" |> Option.defaultValue "\u201D"
    let ctx = { ctx with Italic = false }
    textBox ctx (lquote + text + rquote)

let private layoutMspace (node: DomNode) (ctx: MathContext) : MathBox =
    let attrs = nodeAttrs node
    let w = attrs.TryFind "width" |> Option.bind (parseEmLength ctx.FontSize) |> Option.defaultValue 0.0
    let h = attrs.TryFind "height" |> Option.bind (parseEmLength ctx.FontSize) |> Option.defaultValue 0.0
    let d = attrs.TryFind "depth" |> Option.bind (parseEmLength ctx.FontSize) |> Option.defaultValue 0.0
    { Width = w; Ascent = h; Descent = d; Ops = [] }

// ── Layout elements (recursive) ────────────────────────────────────────

/// Layout an mrow: children laid out left-to-right, baselines aligned.
let rec private layoutMrow (children: DomNode list) (ctx: MathContext) : MathBox =
    let childBoxes = children |> List.map (fun c -> layoutElement c ctx)
    combineHorizontal childBoxes

/// Combine boxes horizontally with baseline alignment.
and private combineHorizontal (boxes: MathBox list) : MathBox =
    match boxes with
    | [] -> emptyBox
    | [single] -> single
    | _ ->
        let maxAscent = boxes |> List.map (fun b -> b.Ascent) |> List.max
        let maxDescent = boxes |> List.map (fun b -> b.Descent) |> List.max
        let mutable x = 0.0
        let allOps =
            boxes |> List.collect (fun b ->
                let dy = maxAscent - b.Ascent
                let ops = translateOps x dy b.Ops
                x <- x + b.Width
                ops)
        { Width = x; Ascent = maxAscent; Descent = maxDescent; Ops = allOps }

/// Layout a fraction: numerator over denominator with a bar.
and private layoutMfrac (children: DomNode list) (attrs: Map<string, string>) (ctx: MathContext) : MathBox =
    match children with
    | [] -> emptyBox
    | _ ->
        let num = children.[0]
        let den = if children.Length > 1 then children.[1] else children.[0]
        let scriptCtx = { ctx with FontSize = ctx.FontSize * 0.707 }
        let numBox = layoutElement num scriptCtx
        let denBox = layoutElement den scriptCtx
        let lineThickness =
            match attrs.TryFind "linethickness" with
            | Some "0" -> 0.0
            | Some s -> parseEmLength ctx.FontSize s |> Option.defaultValue (ctx.FontSize * 0.06)
            | None -> ctx.FontSize * 0.06
        let pad = ctx.FontSize * 0.15
        let barWidth = max numBox.Width denBox.Width + pad * 2.0
        let axisHeight = ctx.FontSize * 0.25
        let numGap = ctx.FontSize * 0.15
        let numShift = axisHeight + lineThickness / 2.0 + numGap + numBox.Descent
        let numX = (barWidth - numBox.Width) / 2.0
        let numOps = translateOps numX (-numShift) numBox.Ops
        let denGap = ctx.FontSize * 0.15
        let denShift = -axisHeight + lineThickness / 2.0 + denGap + denBox.Ascent
        let denX = (barWidth - denBox.Width) / 2.0
        let denOps = translateOps denX denShift denBox.Ops
        let barY = -axisHeight
        let barOps =
            if lineThickness > 0.0 then
                [ SetStrokeColor ctx.Color
                  SetLineWidth lineThickness
                  DrawLine(0.0, barY, barWidth, barY, Solid) ]
            else []
        let totalAscent = numShift + numBox.Ascent
        let totalDescent = denShift + denBox.Descent
        { Width = barWidth
          Ascent = totalAscent
          Descent = totalDescent
          Ops = numOps @ denOps @ barOps }

/// Layout subscript.
and private layoutMsub (children: DomNode list) (ctx: MathContext) : MathBox =
    match children with
    | [] -> emptyBox
    | _ ->
        let base_ = children.[0]
        let sub = if children.Length > 1 then children.[1] else children.[0]
        let baseBox = layoutElement base_ ctx
        let scriptCtx = { ctx with FontSize = ctx.FontSize * 0.707 }
        let subBox = layoutElement sub scriptCtx
        let subShift = ctx.FontSize * 0.25
        let subOps = translateOps baseBox.Width subShift subBox.Ops
        let totalWidth = baseBox.Width + subBox.Width
        let totalAscent = max baseBox.Ascent (subBox.Ascent - subShift)
        let totalDescent = max baseBox.Descent (subBox.Descent + subShift)
        { Width = totalWidth
          Ascent = totalAscent
          Descent = totalDescent
          Ops = baseBox.Ops @ subOps }

/// Layout superscript.
and private layoutMsup (children: DomNode list) (ctx: MathContext) : MathBox =
    match children with
    | [] -> emptyBox
    | _ ->
        let base_ = children.[0]
        let sup = if children.Length > 1 then children.[1] else children.[0]
        let baseBox = layoutElement base_ ctx
        let scriptCtx = { ctx with FontSize = ctx.FontSize * 0.707 }
        let supBox = layoutElement sup scriptCtx
        let supShift = baseBox.Ascent * 0.6
        let supOps = translateOps baseBox.Width (-supShift) supBox.Ops
        let totalWidth = baseBox.Width + supBox.Width
        let totalAscent = max baseBox.Ascent (supBox.Ascent + supShift)
        let totalDescent = max baseBox.Descent (supBox.Descent - supShift)
        { Width = totalWidth
          Ascent = totalAscent
          Descent = max 0.0 totalDescent
          Ops = baseBox.Ops @ supOps }

/// Layout subscript + superscript.
and private layoutMsubsup (children: DomNode list) (ctx: MathContext) : MathBox =
    match children with
    | [] | [_] -> emptyBox
    | _ ->
        let base_ = children.[0]
        let sub = children.[1]
        let sup = if children.Length > 2 then children.[2] else children.[0]
        let baseBox = layoutElement base_ ctx
        let scriptCtx = { ctx with FontSize = ctx.FontSize * 0.707 }
        let subBox = layoutElement sub scriptCtx
        let supBox = layoutElement sup scriptCtx
        let subShift = ctx.FontSize * 0.25
        let supShift = baseBox.Ascent * 0.6
        let scriptWidth = max subBox.Width supBox.Width
        let subOps = translateOps baseBox.Width subShift subBox.Ops
        let supOps = translateOps baseBox.Width (-supShift) supBox.Ops
        let totalWidth = baseBox.Width + scriptWidth
        let totalAscent = max baseBox.Ascent (supBox.Ascent + supShift)
        let totalDescent = max baseBox.Descent (subBox.Descent + subShift)
        { Width = totalWidth
          Ascent = totalAscent
          Descent = totalDescent
          Ops = baseBox.Ops @ subOps @ supOps }

/// Layout square root.
and private layoutMsqrt (children: DomNode list) (ctx: MathContext) : MathBox =
    let content = layoutMrow children ctx
    let radicalWidth = ctx.FontSize * 0.6
    let overbarPad = ctx.FontSize * 0.1
    let totalAscent = content.Ascent + overbarPad + ctx.FontSize * 0.1
    let totalDescent = content.Descent + ctx.FontSize * 0.05
    let totalHeight = totalAscent + totalDescent
    let contentX = radicalWidth + ctx.FontSize * 0.05
    let totalWidth = contentX + content.Width + ctx.FontSize * 0.05
    let surdX = 0.0
    let surdTop = -totalAscent
    let surdBottom = totalDescent
    let radPath =
        sprintf "M %.1f %.1f L %.1f %.1f L %.1f %.1f L %.1f %.1f"
            surdX (surdTop + totalHeight * 0.6)
            (surdX + radicalWidth * 0.35) (surdTop + totalHeight * 0.5)
            (surdX + radicalWidth * 0.55) surdBottom
            (surdX + radicalWidth) surdTop
    let barOps =
        [ SetStrokeColor ctx.Color
          SetLineWidth (ctx.FontSize * 0.05)
          StrokePath radPath
          DrawLine(surdX + radicalWidth, surdTop, totalWidth, surdTop, Solid) ]
    let contentOps = translateOps contentX 0.0 content.Ops
    { Width = totalWidth
      Ascent = totalAscent
      Descent = totalDescent
      Ops = barOps @ contentOps }

/// Layout root with index (e.g., cube root).
and private layoutMroot (children: DomNode list) (ctx: MathContext) : MathBox =
    match children with
    | [] -> emptyBox
    | _ ->
        let base_ = children.[0]
        let index = if children.Length > 1 then children.[1] else children.[0]
        let sqrtBox = layoutMsqrt [base_] ctx
        let indexCtx = { ctx with FontSize = ctx.FontSize * 0.5 }
        let indexBox = layoutElement index indexCtx
        let indexX = ctx.FontSize * 0.05
        let indexY = -(sqrtBox.Ascent - ctx.FontSize * 0.2)
        let indexOps = translateOps indexX indexY indexBox.Ops
        let extraLeft = max 0.0 (indexBox.Width - ctx.FontSize * 0.35)
        if extraLeft > 0.0 then
            let shiftedSqrt = translateOps extraLeft 0.0 sqrtBox.Ops
            { Width = sqrtBox.Width + extraLeft
              Ascent = max sqrtBox.Ascent (indexBox.Ascent - indexY)
              Descent = sqrtBox.Descent
              Ops = indexOps @ shiftedSqrt }
        else
            { sqrtBox with
                Ascent = max sqrtBox.Ascent (indexBox.Ascent - indexY)
                Ops = indexOps @ sqrtBox.Ops }

/// Layout overscript.
and private layoutMover (children: DomNode list) (attrs: Map<string, string>) (ctx: MathContext) : MathBox =
    match children with
    | [] -> emptyBox
    | _ ->
        let base_ = children.[0]
        let over = if children.Length > 1 then children.[1] else children.[0]
        let baseBox = layoutElement base_ ctx
        let accent = attrs.TryFind "accent" |> Option.defaultValue "false" = "true"
        let overCtx = if accent then ctx else { ctx with FontSize = ctx.FontSize * 0.707 }
        let overBox = layoutElement over overCtx
        let gap = if accent then ctx.FontSize * 0.05 else ctx.FontSize * 0.15
        let totalWidth = max baseBox.Width overBox.Width
        let overShift = baseBox.Ascent + gap + overBox.Descent
        let baseX = (totalWidth - baseBox.Width) / 2.0
        let overX = (totalWidth - overBox.Width) / 2.0
        let baseOps = translateOps baseX 0.0 baseBox.Ops
        let overOps = translateOps overX (-overShift) overBox.Ops
        { Width = totalWidth
          Ascent = overShift + overBox.Ascent
          Descent = baseBox.Descent
          Ops = baseOps @ overOps }

/// Layout underscript.
and private layoutMunder (children: DomNode list) (attrs: Map<string, string>) (ctx: MathContext) : MathBox =
    match children with
    | [] -> emptyBox
    | _ ->
        let base_ = children.[0]
        let under = if children.Length > 1 then children.[1] else children.[0]
        let baseBox = layoutElement base_ ctx
        let accentunder = attrs.TryFind "accentunder" |> Option.defaultValue "false" = "true"
        let underCtx = if accentunder then ctx else { ctx with FontSize = ctx.FontSize * 0.707 }
        let underBox = layoutElement under underCtx
        let gap = if accentunder then ctx.FontSize * 0.05 else ctx.FontSize * 0.15
        let totalWidth = max baseBox.Width underBox.Width
        let underShift = baseBox.Descent + gap + underBox.Ascent
        let baseX = (totalWidth - baseBox.Width) / 2.0
        let underX = (totalWidth - underBox.Width) / 2.0
        let baseOps = translateOps baseX 0.0 baseBox.Ops
        let underOps = translateOps underX underShift underBox.Ops
        { Width = totalWidth
          Ascent = baseBox.Ascent
          Descent = underShift + underBox.Descent
          Ops = baseOps @ underOps }

/// Layout underscript + overscript.
and private layoutMunderover (children: DomNode list) (attrs: Map<string, string>) (ctx: MathContext) : MathBox =
    match children with
    | [] | [_] -> emptyBox
    | _ ->
        let base_ = children.[0]
        let under = children.[1]
        let over = if children.Length > 2 then children.[2] else children.[0]
        let baseBox = layoutElement base_ ctx
        let accent = attrs.TryFind "accent" |> Option.defaultValue "false" = "true"
        let accentunder = attrs.TryFind "accentunder" |> Option.defaultValue "false" = "true"
        let overCtx = if accent then ctx else { ctx with FontSize = ctx.FontSize * 0.707 }
        let underCtx = if accentunder then ctx else { ctx with FontSize = ctx.FontSize * 0.707 }
        let overBox = layoutElement over overCtx
        let underBox = layoutElement under underCtx
        let overGap = if accent then ctx.FontSize * 0.05 else ctx.FontSize * 0.15
        let underGap = if accentunder then ctx.FontSize * 0.05 else ctx.FontSize * 0.15
        let totalWidth = max (max baseBox.Width overBox.Width) underBox.Width
        let overShift = baseBox.Ascent + overGap + overBox.Descent
        let underShift = baseBox.Descent + underGap + underBox.Ascent
        let baseX = (totalWidth - baseBox.Width) / 2.0
        let overX = (totalWidth - overBox.Width) / 2.0
        let underX = (totalWidth - underBox.Width) / 2.0
        let baseOps = translateOps baseX 0.0 baseBox.Ops
        let overOps = translateOps overX (-overShift) overBox.Ops
        let underOps = translateOps underX underShift underBox.Ops
        { Width = totalWidth
          Ascent = overShift + overBox.Ascent
          Descent = underShift + underBox.Descent
          Ops = baseOps @ overOps @ underOps }

/// Layout mfenced: synthesize mrow with open/close delimiters and separators.
and private layoutMfenced (children: DomNode list) (attrs: Map<string, string>) (ctx: MathContext) : MathBox =
    let openDelim = attrs.TryFind "open" |> Option.defaultValue "("
    let closeDelim = attrs.TryFind "close" |> Option.defaultValue ")"
    let separators = attrs.TryFind "separators" |> Option.defaultValue ","
    let sepChars = separators.Replace(" ", "")
    let childBoxes = children |> List.map (fun c -> layoutElement c ctx)
    let delimCtx = { ctx with Italic = false }
    let contentHeight =
        if childBoxes.IsEmpty then ctx.FontSize
        else
            let maxA = childBoxes |> List.map (fun b -> b.Ascent) |> List.max
            let maxD = childBoxes |> List.map (fun b -> b.Descent) |> List.max
            maxA + maxD
    let openBox =
        if openDelim <> "" then stretchDelimiter openDelim contentHeight delimCtx
        else emptyBox
    let closeBox =
        if closeDelim <> "" then stretchDelimiter closeDelim contentHeight delimCtx
        else emptyBox
    let sepBoxes =
        if sepChars.Length > 0 then
            [ for i in 0 .. children.Length - 2 do
                let sepChar = if i < sepChars.Length then string sepChars.[i] else string sepChars.[sepChars.Length - 1]
                yield textBox delimCtx sepChar ]
        else []
    let mutable allBoxes = [ openBox ]
    for i in 0 .. childBoxes.Length - 1 do
        allBoxes <- allBoxes @ [ childBoxes.[i] ]
        if i < sepBoxes.Length then
            allBoxes <- allBoxes @ [ sepBoxes.[i] ]
    allBoxes <- allBoxes @ [ closeBox ]
    combineHorizontal allBoxes

/// Layout mtable.
and private layoutMtable (children: DomNode list) (ctx: MathContext) : MathBox =
    let rows =
        children |> List.map (fun row ->
            let cells =
                match row.kind with
                | ElementNode ("mtr", _, _, _) | ElementNode ("mlabeledtr", _, _, _) ->
                    row.children |> List.filter (fun c -> nodeTag c = "mtd")
                | _ -> [row]
            cells |> List.map (fun cell ->
                let cellChildren = elementChildren cell
                layoutMrow cellChildren ctx))
    if rows.IsEmpty then emptyBox
    else
        let numCols = rows |> List.map List.length |> List.max
        let colWidths = Array.create numCols 0.0
        for row in rows do
            for ci in 0 .. row.Length - 1 do
                if ci < numCols then
                    colWidths.[ci] <- max colWidths.[ci] row.[ci].Width
        let colPad = ctx.FontSize * 0.4
        let rowMetrics =
            rows |> List.map (fun row ->
                let maxAsc = row |> List.map (fun b -> b.Ascent) |> List.max
                let maxDesc = row |> List.map (fun b -> b.Descent) |> List.max
                (maxAsc, maxDesc))
        let rowPad = ctx.FontSize * 0.2
        let totalWidth = (colWidths |> Array.sumBy (fun w -> w + colPad)) - colPad
        let mutable yPos = 0.0
        let allOps =
            (rows, rowMetrics) ||> List.map2 (fun row (maxAsc, maxDesc) ->
                let mutable xPos = 0.0
                let ops =
                    row |> List.mapi (fun ci cell ->
                        let cw = if ci < numCols then colWidths.[ci] else cell.Width
                        let cellX = xPos + (cw - cell.Width) / 2.0
                        let cellY = yPos + maxAsc - cell.Ascent
                        xPos <- xPos + cw + colPad
                        translateOps cellX cellY cell.Ops)
                    |> List.concat
                yPos <- yPos + maxAsc + maxDesc + rowPad
                ops)
            |> List.concat
        let totalHeight = yPos - rowPad
        let axisHeight = ctx.FontSize * 0.25
        let halfHeight = totalHeight / 2.0
        let shift = -(halfHeight - axisHeight)
        { Width = totalWidth
          Ascent = halfHeight + axisHeight
          Descent = halfHeight - axisHeight
          Ops = translateOps 0.0 shift allOps }

/// Layout menclose.
and private layoutMenclose (children: DomNode list) (attrs: Map<string, string>) (ctx: MathContext) : MathBox =
    let content = layoutMrow children ctx
    let notation = attrs.TryFind "notation" |> Option.defaultValue "longdiv"
    let pad = ctx.FontSize * 0.15
    let boxWidth = content.Width + pad * 2.0
    let boxAscent = content.Ascent + pad
    let boxDescent = content.Descent + pad
    let contentOps = translateOps pad 0.0 content.Ops
    let decorOps =
        match notation with
        | "box" | "roundedbox" ->
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              StrokeRect(0.0, -boxAscent, boxWidth, boxAscent + boxDescent) ]
        | "left" ->
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              DrawLine(0.0, -boxAscent, 0.0, boxDescent, Solid) ]
        | "right" ->
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              DrawLine(boxWidth, -boxAscent, boxWidth, boxDescent, Solid) ]
        | "top" ->
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              DrawLine(0.0, -boxAscent, boxWidth, -boxAscent, Solid) ]
        | "bottom" ->
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              DrawLine(0.0, boxDescent, boxWidth, boxDescent, Solid) ]
        | "horizontalstrike" ->
            let midY = (-boxAscent + boxDescent) / 2.0
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              DrawLine(0.0, midY, boxWidth, midY, Solid) ]
        | "verticalstrike" ->
            let midX = boxWidth / 2.0
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              DrawLine(midX, -boxAscent, midX, boxDescent, Solid) ]
        | "updiagonalstrike" ->
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              DrawLine(0.0, boxDescent, boxWidth, -boxAscent, Solid) ]
        | "downdiagonalstrike" ->
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              DrawLine(0.0, -boxAscent, boxWidth, boxDescent, Solid) ]
        | "longdiv" ->
            let path = sprintf "M %.1f %.1f Q %.1f %.1f %.1f %.1f" pad (-boxAscent) 0.0 0.0 pad boxDescent
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              StrokePath path
              DrawLine(pad, -boxAscent, boxWidth, -boxAscent, Solid) ]
        | _ ->
            [ SetStrokeColor ctx.Color
              SetLineWidth (ctx.FontSize * 0.04)
              StrokeRect(0.0, -boxAscent, boxWidth, boxAscent + boxDescent) ]
    { Width = boxWidth
      Ascent = boxAscent
      Descent = boxDescent
      Ops = contentOps @ decorOps }

/// Stretchy delimiter approximation.
and private stretchDelimiter (ch: string) (targetHeight: float) (ctx: MathContext) : MathBox =
    let normalBox = textBox ctx ch
    let normalHeight = normalBox.Ascent + normalBox.Descent
    if targetHeight <= normalHeight * 1.2 then
        normalBox
    else
        let scaleY = targetHeight / (max normalHeight 1.0)
        let halfTarget = targetHeight / 2.0
        let axisHeight = ctx.FontSize * 0.25
        let scaledOps =
            [ Save
              Translate(0.0, -axisHeight)
              Scale(1.0, scaleY)
              Translate(0.0, axisHeight / scaleY) ]
            @ normalBox.Ops
            @ [ Restore ]
        { Width = normalBox.Width
          Ascent = halfTarget + axisHeight
          Descent = halfTarget - axisHeight
          Ops = scaledOps }

/// Layout mpadded.
and private layoutMpadded (children: DomNode list) (attrs: Map<string, string>) (ctx: MathContext) : MathBox =
    let content = layoutMrow children ctx
    let w = attrs.TryFind "width" |> Option.bind (parseEmLength ctx.FontSize) |> Option.defaultValue content.Width
    let h = attrs.TryFind "height" |> Option.bind (parseEmLength ctx.FontSize) |> Option.defaultValue content.Ascent
    let d = attrs.TryFind "depth" |> Option.bind (parseEmLength ctx.FontSize) |> Option.defaultValue content.Descent
    { Width = w; Ascent = h; Descent = d; Ops = content.Ops }

/// Layout mphantom (invisible, but takes space).
and private layoutMphantom (children: DomNode list) (ctx: MathContext) : MathBox =
    let content = layoutMrow children ctx
    { content with Ops = [] }

/// Layout merror.
and private layoutMerror (children: DomNode list) (ctx: MathContext) : MathBox =
    let content = layoutMrow children ctx
    let pad = ctx.FontSize * 0.1
    let errorOps =
        [ SetStrokeColor (Color.rgb 255uy 0uy 0uy)
          SetLineWidth (ctx.FontSize * 0.04)
          StrokeRect(-pad, -(content.Ascent + pad), content.Width + pad * 2.0, content.Ascent + content.Descent + pad * 2.0) ]
    { Width = content.Width + pad * 2.0
      Ascent = content.Ascent + pad
      Descent = content.Descent + pad
      Ops = translateOps pad 0.0 content.Ops @ errorOps }

/// Build context from attributes, applying mathcolor/mathsize/displaystyle/mathvariant.
and private applyAttrs (attrs: Map<string, string>) (ctx: MathContext) : MathContext =
    let ctx =
        match attrs.TryFind "mathcolor" with
        | Some c ->
            match tryParseColor c with
            | Some color -> { ctx with Color = color }
            | None -> ctx
        | None -> ctx
    let ctx =
        match attrs.TryFind "mathsize" with
        | Some s ->
            match parseEmLength ctx.FontSize s with
            | Some sz -> { ctx with FontSize = sz }
            | None -> ctx
        | None -> ctx
    let ctx =
        match attrs.TryFind "displaystyle" with
        | Some "true" -> { ctx with DisplayStyle = true }
        | Some "false" -> { ctx with DisplayStyle = false }
        | _ -> ctx
    match attrs.TryFind "mathvariant" with
    | Some "bold" -> { ctx with Weight = 700 }
    | Some "bold-italic" -> { ctx with Weight = 700; Italic = true }
    | Some "italic" -> { ctx with Italic = true }
    | Some "normal" -> { ctx with Italic = false; Weight = 400 }
    | _ -> ctx

/// Main recursive layout dispatch.
and private layoutElement (node: DomNode) (ctx: MathContext) : MathBox =
    match node.kind with
    | TextNode text ->
        let text = text.Trim()
        if text.Length = 0 then emptyBox
        else textBox ctx text
    | CommentNode _ -> emptyBox
    | ElementNode (tag, attrs, _, _) ->
        let ctx = applyAttrs attrs ctx
        let children = elementChildren node
        match tag with
        | "mi" -> layoutMi node ctx
        | "mn" -> layoutMn node ctx
        | "mo" -> layoutMo node ctx
        | "mtext" -> layoutMtext node ctx
        | "ms" -> layoutMs node ctx
        | "mspace" -> layoutMspace node ctx
        | "mrow" -> layoutMrow children ctx
        | "mfrac" -> layoutMfrac children attrs ctx
        | "msub" -> layoutMsub children ctx
        | "msup" -> layoutMsup children ctx
        | "msubsup" | "mmultiscripts" -> layoutMsubsup children ctx
        | "msqrt" -> layoutMsqrt children ctx
        | "mroot" -> layoutMroot children ctx
        | "mover" -> layoutMover children attrs ctx
        | "munder" -> layoutMunder children attrs ctx
        | "munderover" -> layoutMunderover children attrs ctx
        | "mfenced" -> layoutMfenced children attrs ctx
        | "mtable" -> layoutMtable children ctx
        | "mtr" | "mlabeledtr" -> layoutMrow children ctx
        | "mtd" -> layoutMrow children ctx
        | "menclose" -> layoutMenclose children attrs ctx
        | "mpadded" -> layoutMpadded children attrs ctx
        | "mphantom" -> layoutMphantom children ctx
        | "merror" -> layoutMerror children ctx
        | "mstyle" -> layoutMrow children ctx
        | "math" ->
            let ctx =
                match attrs.TryFind "display" with
                | Some "block" -> { ctx with DisplayStyle = true }
                | _ -> ctx
            layoutMrow children ctx
        | "semantics" ->
            match children with
            | first :: _ -> layoutElement first ctx
            | [] -> emptyBox
        | "annotation" | "annotation-xml" -> emptyBox
        | "none" | "mprescripts" -> emptyBox
        | _ -> layoutMrow children ctx

// ── Context builder ────────────────────────────────────────────────────

let private ctxFromStyle (style: Browser.Style.Style) : MathContext =
    let weight =
        match style.FontWeight with
        | Browser.Style.Normal -> 400
        | Browser.Style.Bold -> 700
        | Browser.Style.Weight w -> w
    let italic =
        match style.FontStyle with
        | Browser.Style.Italic | Browser.Style.Oblique -> true
        | Browser.Style.NormalStyle -> false
    let ctx = {
        FontSize = style.FontSize
        Color = style.Color
        Families = if style.FontFamily.IsEmpty then ["serif"] else style.FontFamily
        Weight = weight
        Italic = italic
        DisplayStyle = false
    }
    ctx

// ── Public API ─────────────────────────────────────────────────────────

/// Measure a <math> element, returning (width, height) for CSS layout.
/// Called from IncrementalLayout.fs to determine intrinsic size.
let measure (node: DomNode) (style: Browser.Style.Style) : float * float =
    let ctx = ctxFromStyle style
    let ctx =
        match getAttribute node "display" with
        | Some "block" -> { ctx with DisplayStyle = true }
        | _ -> ctx
    let box = layoutElement node ctx
    // Cache for paint pass
    mathBoxCache <- Map.add node.id box mathBoxCache
    (box.Width, box.Ascent + box.Descent)

/// Paint a <math> element at absolute position (x, y).
/// Called from Paint.fs. Returns DrawOp list.
/// The (x, y) is the top-left corner of the math box.
let paintMath (nodeId: NodeId) (style: Browser.Style.Style) (attrs: Map<string, string>) (x: float) (y: float) : DrawOp list =
    match Map.tryFind nodeId mathBoxCache with
    | Some mathBox ->
        let baselineY = y + mathBox.Ascent
        [ Save; Translate(x, baselineY) ] @ mathBox.Ops @ [ Restore ]
    | None ->
        // Cache miss (should not happen in normal flow)
        []
