/// Text layout with word breaking, line wrapping, and alignment
module Browser.TextLayout

open Browser.Style

let private reverseTextElements (text: string) : string =
    let scalarAt (index: int) =
        let high = text.[index]
        if System.Char.IsHighSurrogate high
           && index + 1 < text.Length
           && System.Char.IsLowSurrogate text.[index + 1] then
            0x10000 + (((int high) - 0xD800) <<< 10) + ((int text.[index + 1]) - 0xDC00), index + 2
        else
            int high, index + 1
    let isControlBreak =
        function
        | Rbt.Unicode.GraphemeClusterBreak.CR
        | Rbt.Unicode.GraphemeClusterBreak.LF
        | Rbt.Unicode.GraphemeClusterBreak.Control -> true
        | _ -> false
    let isHangulLead =
        function
        | Rbt.Unicode.GraphemeClusterBreak.L -> true
        | _ -> false
    let isHangulVowel =
        function
        | Rbt.Unicode.GraphemeClusterBreak.V
        | Rbt.Unicode.GraphemeClusterBreak.LV -> true
        | _ -> false
    let isHangulTail =
        function
        | Rbt.Unicode.GraphemeClusterBreak.T -> true
        | _ -> false

    let starts = ResizeArray<int>()
    starts.Add(0)
    let mutable index = 0
    let mutable previous = None
    let mutable regionalRun = 0
    let mutable clusterHasExtendedPictographic = false
    let mutable zwjAfterExtendedPictographic = false
    while index < text.Length do
        let start = index
        let codePoint, nextIndex = scalarAt index
        let current = Rbt.Unicode.Ucd.graphemeClusterBreak codePoint
        match previous with
        | None -> ()
        | Some prev ->
            let shouldBreak =
                match prev, current with
                | Rbt.Unicode.GraphemeClusterBreak.CR, Rbt.Unicode.GraphemeClusterBreak.LF -> false
                | _ when isControlBreak prev || isControlBreak current -> true
                | _ when isHangulLead prev
                         && (isHangulLead current || isHangulVowel current) -> false
                | _ when isHangulVowel prev
                         && (isHangulVowel current || isHangulTail current) -> false
                | Rbt.Unicode.GraphemeClusterBreak.LVT, current when isHangulTail current -> false
                | _ when current = Rbt.Unicode.GraphemeClusterBreak.Extend
                         || current = Rbt.Unicode.GraphemeClusterBreak.ZWJ
                         || current = Rbt.Unicode.GraphemeClusterBreak.SpacingMark -> false
                | Rbt.Unicode.GraphemeClusterBreak.Prepend, _ -> false
                | Rbt.Unicode.GraphemeClusterBreak.Regional_Indicator, Rbt.Unicode.GraphemeClusterBreak.Regional_Indicator
                    when regionalRun % 2 = 1 -> false
                | Rbt.Unicode.GraphemeClusterBreak.ZWJ, _ when zwjAfterExtendedPictographic
                                                          && Rbt.Unicode.Ucd.isExtendedPictographic codePoint -> false
                | _ -> true
            if shouldBreak then
                starts.Add(start)
                regionalRun <- 0
                clusterHasExtendedPictographic <- false
                zwjAfterExtendedPictographic <- false

        if current = Rbt.Unicode.GraphemeClusterBreak.Regional_Indicator then
            regionalRun <- regionalRun + 1
        elif current <> Rbt.Unicode.GraphemeClusterBreak.Extend
             && current <> Rbt.Unicode.GraphemeClusterBreak.ZWJ then
            regionalRun <- 0

        if Rbt.Unicode.Ucd.isExtendedPictographic codePoint then
            clusterHasExtendedPictographic <- true
        if current = Rbt.Unicode.GraphemeClusterBreak.ZWJ then
            zwjAfterExtendedPictographic <- clusterHasExtendedPictographic
        elif current <> Rbt.Unicode.GraphemeClusterBreak.Extend then
            zwjAfterExtendedPictographic <- false

        previous <- Some current
        index <- nextIndex

    let parts = ResizeArray<string>()
    for i = starts.Count - 1 downto 0 do
        let start = starts.[i]
        let finish = if i + 1 < starts.Count then starts.[i + 1] else text.Length
        parts.Add(text.Substring(start, finish - start))
    parts |> String.concat ""

/// Reorder a logical-order string to visual (display) order using the Unicode
/// Bidirectional Algorithm (UAX #9, via the Bidi library). Cheap no-op when the
/// text has no RTL characters and the paragraph direction is not rtl, so LTR-only
/// pages pay only a character scan. `isRtl` reflects `direction: rtl`.
let toVisualOrder (text: string) (isRtl: bool) (unicodeBidi: string option) : string =
    if isNull text || text.Length = 0 then text
    else
        let isOverride =
            match unicodeBidi with
            | Some "bidi-override" | Some "isolate-override" -> true
            | _ -> false
        if isOverride then
            if isRtl then reverseTextElements text else text
        else
            let needsBidi =
                isRtl ||
                text |> Seq.exists (fun c ->
                    let u = int c
                    // Hebrew/Arabic/Syriac/Thaana/NKo/Samaritan block + Arabic presentation forms
                    (u >= 0x0590 && u <= 0x08FF) || (u >= 0xFB1D && u <= 0xFEFC))
            if not needsBidi then text
            else
                let dir = if isRtl then Rbt.Bidi.Types.ForceRTL else Rbt.Bidi.Types.AutoLTR
                Rbt.Bidi.Algorithm.reorderString text (Rbt.Bidi.Algorithm.resolveWith text dir)

/// White space handling mode
type WhiteSpace = Normal | Nowrap | Pre | PreWrap | PreLine | BreakSpaces

/// Text alignment
type TextAlign = Left | Center | Right | Justify

/// Vertical alignment for inline elements
type VerticalAlign = Baseline | Top | Middle | Bottom

/// Word-break handling mode
type WordBreak = WordBreakNormal | BreakAll | KeepAll | BreakWord

/// Overflow-wrap handling mode
type OverflowWrap = OverflowWrapNormal | OverflowWrapBreakWord | OverflowWrapAnywhere

/// Measured word with dimensions
type Word = {
    Text: string
    Width: float
    Height: float
}

/// Apply text transformation
let applyTextTransform (text: string) (transform: Style.TextTransform) : string =
    match transform with
    | Style.NoTransform -> text
    | Style.Uppercase -> text.ToUpperInvariant()
    | Style.Lowercase -> text.ToLowerInvariant()
    | Style.Capitalize ->
        // CSS Text §2.1: titlecase the first typographic *letter* of each word; leave
        // the rest of the word unchanged (NOT lowercased). A word starts after any
        // whitespace, and leading punctuation/digits are skipped to find that letter
        // ("(hello" → "(Hello", "iPhone" → "IPhone").
        let sb = System.Text.StringBuilder(text.Length)
        let mutable atBoundary = true
        for ch in text do
            if System.Char.IsWhiteSpace ch then
                atBoundary <- true
                sb.Append(ch) |> ignore
            elif atBoundary && System.Char.IsLetter ch then
                sb.Append(System.Char.ToUpperInvariant ch) |> ignore
                atBoundary <- false
            else
                sb.Append(ch) |> ignore
                if System.Char.IsLetter ch then atBoundary <- false
        sb.ToString()

let private scalarAt (text: string) (index: int) : int * int =
    let high = text.[index]
    if System.Char.IsHighSurrogate high
       && index + 1 < text.Length
       && System.Char.IsLowSurrogate text.[index + 1] then
        0x10000 + (((int high) - 0xD800) <<< 10) + ((int text.[index + 1]) - 0xDC00), index + 2
    else
        int high, index + 1

/// Check if a Unicode scalar is CJK (Chinese, Japanese, Korean) and can be a line break point.
let private isCJKScalar (code: int) : bool =
    // CJK Unified Ideographs
    (code >= 0x4E00 && code <= 0x9FFF) ||
    // CJK Extension A
    (code >= 0x3400 && code <= 0x4DBF) ||
    // CJK Extensions B through H
    (code >= 0x20000 && code <= 0x3134F) ||
    // CJK Compatibility Ideographs
    (code >= 0xF900 && code <= 0xFAFF) ||
    // CJK Compatibility Ideographs Supplement
    (code >= 0x2F800 && code <= 0x2FA1F) ||
    // Hiragana
    (code >= 0x3040 && code <= 0x309F) ||
    // Katakana
    (code >= 0x30A0 && code <= 0x30FF) ||
    // Hangul Syllables
    (code >= 0xAC00 && code <= 0xD7AF) ||
    // Hangul Jamo
    (code >= 0x1100 && code <= 0x11FF) ||
    // CJK Symbols and Punctuation
    (code >= 0x3000 && code <= 0x303F) ||
    // Fullwidth Forms
    (code >= 0xFF00 && code <= 0xFFEF)

/// Check if a character is CJK (Chinese, Japanese, Korean) and can be a line break point.
let private isCJK (c: char) : bool =
    isCJKScalar (int c)

/// Break text into segments, treating each CJK scalar as its own segment.
let private breakWithCJK (text: string) : string list =
    if text.Length = 0 then []
    else
        let result = ResizeArray<string>()
        let current = System.Text.StringBuilder()
        let mutable i = 0
        while i < text.Length do
            let code, next = scalarAt text i
            let scalarText = text.Substring(i, next - i)
            if isCJKScalar code then
                // Flush any accumulated non-CJK text
                if current.Length > 0 then
                    result.Add(current.ToString())
                    current.Clear() |> ignore
                // Add CJK scalar as its own segment
                result.Add(scalarText)
            else
                current.Append(scalarText) |> ignore
            i <- next
        // Flush remaining
        if current.Length > 0 then
            result.Add(current.ToString())
        result |> List.ofSeq

/// Break text into words/segments for layout
/// Returns list of (text, isNewline) where isNewline indicates a forced line break
type TextSegment = { Text: string; IsNewline: bool }

let expandTabs (tabSize: int option) (text: string) : string =
    let tab = tabSize |> Option.defaultValue 8 |> max 1
    if isNull text || text.IndexOf('\t') < 0 then
        text
    else
        let sb = System.Text.StringBuilder(text.Length)
        let mutable column = 0
        for ch in text do
            match ch with
            | '\t' ->
                let spaces = tab - (column % tab)
                sb.Append(' ', spaces) |> ignore
                column <- column + spaces
            | '\n' ->
                sb.Append(ch) |> ignore
                column <- 0
            | '\r' ->
                sb.Append(ch) |> ignore
                column <- 0
            | _ ->
                sb.Append(ch) |> ignore
                column <- column + 1
        sb.ToString()

let breakWordsWithBreak (text: string) (whiteSpace: WhiteSpace) (wordBreak: WordBreak) : TextSegment list =
    match (Browser.Fonts.installed ()).TraceText with Some t -> t.Segments <- t.Segments + 1 | None -> ()
    let breakWordSegments word =
        if wordBreak = KeepAll then [word]
        else breakWithCJK word
    match whiteSpace with
    | Pre ->
        // Preserve all whitespace including newlines - split on newlines, keep spaces
        text.Split([|'\n'|])
        |> Array.toList
        |> List.collect (fun line ->
            if line.Length = 0 then
                [{ Text = ""; IsNewline = true }]
            else
                [{ Text = line; IsNewline = false }; { Text = ""; IsNewline = true }])
        |> (fun segs -> if segs.Length > 0 then segs |> List.take (segs.Length - 1) else segs)  // Remove trailing newline marker

    | PreWrap ->
        // Preserve whitespace including newlines, but allow wrapping
        // Break CJK into individual characters for line breaking unless word-break:keep-all suppresses it.
        text.Split([|'\n'|])
        |> Array.toList
        |> List.collect (fun line ->
            // Split line into words but preserve spaces
            let words = line.Split([|' '|]) |> Array.toList
            let wordSegs =
                words
                |> List.collect (fun w ->
                    breakWordSegments w |> List.map (fun seg -> { Text = seg; IsNewline = false }))
            wordSegs @ [{ Text = ""; IsNewline = true }])
        |> (fun segs -> if segs.Length > 0 then segs |> List.take (segs.Length - 1) else segs)

    | PreLine ->
        // Collapse spaces but preserve newlines, allow wrapping
        // Break CJK into individual characters for line breaking unless word-break:keep-all suppresses it.
        text.Split([|'\n'|])
        |> Array.toList
        |> List.collect (fun line ->
            let words =
                line.Split([|' '; '\t'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
                |> Array.toList
                |> List.collect (fun w ->
                    breakWordSegments w |> List.map (fun seg -> { Text = seg; IsNewline = false }))
            words @ [{ Text = ""; IsNewline = true }])
        |> (fun segs -> if segs.Length > 0 then segs |> List.take (segs.Length - 1) else segs)

    | BreakSpaces ->
        // Preserve spaces and allow a wrap opportunity after each preserved space.
        text.Split([|'\n'|])
        |> Array.toList
        |> List.collect (fun line ->
            let segs = ResizeArray<TextSegment>()
            let mutable i = 0
            while i < line.Length do
                if line.[i] = ' ' then
                    segs.Add({ Text = " "; IsNewline = false })
                    i <- i + 1
                else
                    let start = i
                    while i < line.Length && line.[i] <> ' ' do i <- i + 1
                    let chunk = line.Substring(start, i - start)
                    for part in breakWordSegments chunk do
                        segs.Add({ Text = part; IsNewline = false })
            (segs |> List.ofSeq) @ [{ Text = ""; IsNewline = true }])
        |> (fun segs -> if segs.Length > 0 then segs |> List.take (segs.Length - 1) else segs)

    | Normal ->
        // Collapse whitespace, wrap lines
        // Also break CJK characters into individual segments for proper line breaking unless word-break:keep-all suppresses it.
        text.Split([|' '; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList
        |> List.collect (fun w ->
            breakWordSegments w |> List.map (fun seg -> { Text = seg; IsNewline = false }))

    | Nowrap ->
        // Collapse whitespace, no wrapping (but still need CJK segments for measurement)
        text.Split([|' '; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList
        |> List.map (fun w -> { Text = w; IsNewline = false })

let breakWords (text: string) (whiteSpace: WhiteSpace) : TextSegment list =
    breakWordsWithBreak text whiteSpace WordBreakNormal

/// Measured segment with dimensions
type MeasuredSegment = {
    Text: string
    Width: float
    Height: float
    IsNewline: bool
    DiscretionaryHyphenAfter: bool
}

let private softHyphen = '\u00AD'

let stripSoftHyphens (text: string) : string =
    if isNull text || text.IndexOf(softHyphen) < 0 then text
    else text.Replace(string softHyphen, "")

/// Measure base text width (without letter-spacing)
let private measureBaseWidth (style: Style) (text: string) : float =
    Browser.TextMetrics.measureTextForStyle style (stripSoftHyphens text)

/// Measure word/segment dimensions
let measureWord (style: Style) (word: string) : Word =
    let baseWidth = measureBaseWidth style word
    let letterSpacing = style.LetterSpacing |> Option.defaultValue 0.0
    let displayText = stripSoftHyphens word
    let width = baseWidth + float (max 0 (displayText.Length - 1)) * letterSpacing
    let height = style.FontSize * (match style.LineHeight with Some lh -> lh | None -> 1.15)
    { Text = displayText; Width = width; Height = height }

/// Measure a text segment
let measureSegment (style: Style) (segment: TextSegment) : MeasuredSegment =
    let baseWidth = measureBaseWidth style segment.Text
    let letterSpacing = style.LetterSpacing |> Option.defaultValue 0.0
    let displayText = stripSoftHyphens segment.Text
    let width = baseWidth + float (max 0 (displayText.Length - 1)) * letterSpacing
    let height = style.FontSize * (match style.LineHeight with Some lh -> lh | None -> 1.15)
    { Text = segment.Text; Width = width; Height = height; IsNewline = segment.IsNewline; DiscretionaryHyphenAfter = false }

let private lineHeightOrDefault (defaultHeight: float) (segments: MeasuredSegment list) =
    match segments with
    | [] -> defaultHeight
    | first :: rest ->
        let rec loop (maxHeight: float) (remaining: MeasuredSegment list) =
            match remaining with
            | [] -> maxHeight
            | segment :: tail ->
                let nextHeight =
                    if segment.Height > maxHeight then segment.Height else maxHeight
                loop nextHeight tail
        loop first.Height rest

/// Line of text with positioned words
type TextLine = {
    Words: (Word * float) list  // (word, x-offset)
    Text: string                // the line as drawn: words joined only where a space separates them
    Width: float
    Height: float
    Y: float
}

let parseTextAlignLastDir (value: string option) (isRtl: bool) : TextAlign option =
    match value with
    | Some "center" -> Some Center
    | Some "justify" -> Some Justify
    | Some "right" -> Some Right
    | Some "left" -> Some Left
    | Some "end" -> Some (if isRtl then Left else Right)
    | Some "start" -> Some (if isRtl then Right else Left)
    | Some "auto" | None -> None
    | _ -> None

// ── Shared word-breaking primitives ───────────────────────────────────────────────
// Both line-layout paths — the pure-text wrapper (`layoutSegmentsWithBreak`, below) and the
// on-screen inline formatting context (`IncrementalLayout.buildLineBoxesWithFloats`) — break
// over-wide words through these, so the two engines stay consistent (CSS Text §6 / UAX #14).

/// Greedy split of `text` into chunks that each fit `maxW`, for `word-break: break-all` /
/// `overflow-wrap` (CSS Text §6 forbids a break before the first char). `measure` returns the
/// rendered width of a substring (including letter-spacing where relevant).
let splitAtCharBoundaries (measure: string -> float) (text: string) (maxW: float) : string list =
    if text.Length <= 1 || maxW <= 0.0 then [text]
    else
        let chunks = ResizeArray<string>()
        let mutable start = 0
        for i in 0 .. text.Length - 1 do
            if i > start && measure (text.Substring(start, i - start + 1)) > maxW then
                chunks.Add(text.Substring(start, i - start)); start <- i
        if start < text.Length then chunks.Add(text.Substring(start))
        List.ofSeq chunks

type BreakPiece = {
    Text: string
    DiscretionaryHyphenAfter: bool
}

/// Split `text` after each hyphen-minus or solidus — UAX #14 break opportunities — and after
/// manual soft hyphens when `hyphens` allows them. Hard break chars stay with the preceding piece;
/// soft hyphens are hidden unless the breaker actually chooses that break.
let splitAtBreakOpportunities (hyphens: string option) (text: string) : BreakPiece list =
    let allowSoftHyphen =
        match hyphens with
        | Some "none" -> false
        | _ -> true
    let pieces = ResizeArray<string>()
    let discretionary = ResizeArray<bool>()
    let sb = System.Text.StringBuilder()
    for i in 0 .. text.Length - 1 do
        if text.[i] = softHyphen then
            if allowSoftHyphen && sb.Length > 0 && i < text.Length - 1 then
                pieces.Add(sb.ToString())
                discretionary.Add(true)
                sb.Clear() |> ignore
        else
            sb.Append(text.[i]) |> ignore
            if (text.[i] = '-' || text.[i] = '/') && i < text.Length - 1 then
                pieces.Add(sb.ToString())
                discretionary.Add(false)
                sb.Clear() |> ignore
    if sb.Length > 0 then
        pieces.Add(sb.ToString())
        discretionary.Add(false)
    if pieces.Count = 0 then
        [{ Text = stripSoftHyphens text; DiscretionaryHyphenAfter = false }]
    else
        [ for i in 0 .. pieces.Count - 1 ->
            { Text = stripSoftHyphens pieces.[i]; DiscretionaryHyphenAfter = discretionary.[i] } ]

// ===========================================================================
// Shared line-breaking core
// ===========================================================================
// One greedy line breaker, used by BOTH the measurement path
// (layoutSegmentsWithBreak) and the on-screen inline formatting context
// (IncrementalLayout.buildLineBoxesWithFloats). The two callers differ only in
// (a) how they prepare items and emit output, and (b) the available-width
// function: the measurer passes a constant width and never drops below floats;
// the inline FC passes a float-aware width and a drop-below callback. The break
// DECISION — and the running x / line-height / whitespace-collapse that it
// depends on — lives here, once.
//
// 'p is an opaque per-item payload the caller maps back to its own box type.

/// A single inline-level item handed to the breaker. Widths/spaces are already
/// measured by the caller; the breaker only decides line membership + x.
type BreakItem<'p> =
    { Width: float            // content advance width (excludes horizontal margins)
      MarginLeft: float
      MarginRight: float
      Above: float            // extent above the line baseline (line ascent contribution)
      Below: float            // extent below the line baseline (line descent contribution)
      StrutAbove: float       // extra ascent folded in unconditionally (atomic strut); 0 if none
      StrutBelow: float       // extra descent folded in unconditionally (atomic strut); 0 if none
      // A box aligned to the line box edges (vertical-align top / bottom, CSS 2.1 §10.8.1) is
      // outside the baseline extents: its height only makes the line at least that tall, after
      // the baseline-aligned content (strut included) is sized. 0 if not such a box.
      TopAlignedHeight: float
      BottomAlignedHeight: float
      LeadingSpace: float     // collapsible whitespace before this item
      TrailingSpace: float    // collapsible whitespace after this item
      IsSignal: bool          // zero-width whitespace marker: records pending space, occupies no width
      IsOutOfFlow: bool       // static-position marker, with no effect on the line
      IsBr: bool              // forced line break (<br>)
      NoWrap: bool            // item's white-space forbids soft-wrapping (pre / nowrap)
      BrAscent: float         // ascent reserved for an otherwise-empty <br> line
      BrDefaultHeight: float  // line-height reserved for an otherwise-empty <br> line
      BreakSuffixWidth: float // discretionary suffix emitted only when a line breaks after this item
      BreakSuffixPayload: 'p option
      Payload: 'p }

/// One produced line. Items carry their natural x within the line (no alignment
/// offset applied — each caller layers its own text-align/justify on top).
type BreakLine<'p> =
    { Items: ('p * float) list   // (payload, natural x), in source order
      Y: float
      LeftOffset: float          // left inset from floats at this line's band
      AvailWidth: float          // available content width at this line's band
      Width: float               // content width actually used
      Height: float
      Baseline: float }          // distance from line top to the shared baseline

/// Max-content width of a run of inline items on one line. A collapsed space between items
/// occupies no box width but does advance the line, and so does the space a text item starts with
/// (`leadingSpace`), which is not in its width either. `lineEnds`: the run fills its line, so a space
/// at either end collapses away; inside an inline element it may separate it from a neighbour.
let inlineMaxContentWidth (lineEnds: bool) (isCollapsedSpace: 'a -> bool) (spaceWidth: 'a -> float) (leadingSpace: 'a -> float) (width: 'a -> float) (items: 'a list) : float =
    let trimmed =
        if lineEnds then
            items |> List.skipWhile isCollapsedSpace |> List.rev |> List.skipWhile isCollapsedSpace
        else items
    trimmed
    |> List.mapi (fun i item ->
        if isCollapsedSpace item then spaceWidth item
        elif i = 0 && lineEnds then width item
        else leadingSpace item + width item)
    |> List.sum

/// Default item: a plain run with no margins/spaces/strut/br.
let breakItem (width: float) (above: float) (below: float) (payload: 'p) : BreakItem<'p> =
    { Width = width; MarginLeft = 0.0; MarginRight = 0.0; Above = above; Below = below
      StrutAbove = 0.0; StrutBelow = 0.0; TopAlignedHeight = 0.0; BottomAlignedHeight = 0.0
      LeadingSpace = 0.0; TrailingSpace = 0.0
      IsSignal = false; IsOutOfFlow = false; IsBr = false; NoWrap = false; BrAscent = 0.0; BrDefaultHeight = 0.0
      BreakSuffixWidth = 0.0; BreakSuffixPayload = None; Payload = payload }

/// How far a line may run over its available width and still fit (one 1/64px layout unit).
let lineFitTolerance = 1.0 / 64.0

/// Greedy break. `widthAt y lineHeight -> (availWidth, leftOffset)` answers the
/// available band at a vertical position (float-aware for the inline FC, constant
/// for the measurer). `dropBelow y -> Some y'` drops past the shortest float when
/// an item cannot fit beside floats even on an empty line (None when no floats).
let breakIntoLines (items: BreakItem<'p> list)
                   (widthAt: float -> float -> float * float)
                   (dropBelow: float -> float option)
                   (startY: float) : BreakLine<'p> list =
    let lines = ResizeArray<BreakLine<'p>>()
    let mutable currentLine : ('p * float) list = []   // (payload, x), reversed
    let mutable currentX = 0.0
    let mutable lineAscent = 0.0
    let mutable lineDescent = 0.0
    let mutable lineTopAligned = 0.0
    let mutable lineBottomAligned = 0.0
    let mutable currentY = startY
    let mutable pendingSpace = 0.0
    let mutable prevNoWrap = false
    let mutable currentBreakSuffix : ('p * float * float) option = None
    // The line's final ascent / descent: a bottom-aligned box taller than the baseline content
    // pushes the baseline down, then a top-aligned one taller than that extends the line below.
    let lineExtents () =
        let ascent = lineAscent + max 0.0 (lineBottomAligned - (lineAscent + lineDescent))
        let descent = lineDescent + max 0.0 (lineTopAligned - (ascent + lineDescent))
        (ascent, descent)
    let currentLineHeight () =
        let (ascent, descent) = lineExtents ()
        if ascent + descent > 0.0 then ascent + descent else 20.0
    let applyBreakSuffix () =
        match currentBreakSuffix with
        | Some (payload, width, x) ->
            currentLine <- (payload, x) :: currentLine
            currentX <- currentX + width
            currentBreakSuffix <- None
        | None -> ()
    let finishLine () =
        let (ascent, descent) = lineExtents ()
        if not (List.isEmpty currentLine) || ascent + descent > 0.0 then
            let (availW, leftOff) = widthAt currentY (currentLineHeight ())
            lines.Add
                { Items = List.rev currentLine
                  Y = currentY; LeftOffset = leftOff; AvailWidth = availW
                  Width = currentX; Height = ascent + descent; Baseline = ascent }
            currentY <- currentY + ascent + descent
            currentLine <- []
            currentX <- 0.0
            lineAscent <- 0.0
            lineDescent <- 0.0
            lineTopAligned <- 0.0
            lineBottomAligned <- 0.0
            prevNoWrap <- false
            currentBreakSuffix <- None
    let itemArr = Array.ofList items
    for idx = 0 to itemArr.Length - 1 do
        let item = itemArr.[idx]
        if item.IsOutOfFlow then
            currentLine <- (item.Payload, currentX) :: currentLine
        elif item.IsSignal then
            // Whitespace-only run that collapsed to zero width: record the pending
            // space and keep the marker in the line so it survives relayout.
            pendingSpace <- max pendingSpace item.LeadingSpace
            if not item.NoWrap then prevNoWrap <- false
            currentLine <- (item.Payload, currentX) :: currentLine
            currentBreakSuffix <- None
        elif item.IsBr then
            if lineAscent + lineDescent = 0.0 then
                lineAscent <- max lineAscent item.BrAscent
                lineDescent <- max lineDescent (max 0.0 (item.BrDefaultHeight - item.BrAscent))
            // The break's payload ends the line it breaks (zero size), so the line boxes keep it.
            currentLine <- (item.Payload, currentX) :: currentLine
            finishLine ()
            pendingSpace <- 0.0
        else
            let interElementSpace = if currentX > 0.0 then max pendingSpace item.LeadingSpace else 0.0
            let totalChildWidth = item.Width + item.MarginLeft + item.MarginRight + interElementSpace
            // When entering a contiguous white-space: pre/nowrap run after a wrappable boundary,
            // measure the entire unbreakable run ahead so the whole run moves to the next line together.
            let runWidth =
                if item.NoWrap && not prevNoWrap then
                    let mutable w = totalChildWidth
                    let mutable nextPending = item.TrailingSpace
                    let mutable j = idx + 1
                    let mutable scanning = true
                    while scanning && j < itemArr.Length do
                        let nxt = itemArr.[j]
                        if nxt.IsOutOfFlow then
                            j <- j + 1
                        elif nxt.IsSignal then
                            if nxt.NoWrap then
                                nextPending <- max nextPending nxt.LeadingSpace
                                j <- j + 1
                            else scanning <- false
                        elif nxt.IsBr || not nxt.NoWrap then
                            scanning <- false
                        else
                            let sp = max nextPending nxt.LeadingSpace
                            w <- w + sp + nxt.MarginLeft + nxt.Width + nxt.MarginRight
                            nextPending <- nxt.TrailingSpace
                            j <- j + 1
                    w
                else totalChildWidth
            let (availW0, _) = widthAt currentY (currentLineHeight ())
            // A line fits up to 1/64px over: widths are sums of measured floats, and a box sized to
            // its max-content (react.dev's "API Reference": 30.26 + 3.6805 + 84.745) hands its text
            // that width back minus padding, a few ulps short, which broke the line. Browsers lay
            // out in 1/64px units and never see the difference.
            if currentX > 0.0 && not (prevNoWrap && item.NoWrap) && currentX + runWidth > availW0 + lineFitTolerance then
                applyBreakSuffix ()
                finishLine ()
            // Too wide even for an empty line beside floats: drop below the shortest float.
            let dropNeed = if item.NoWrap && not prevNoWrap then runWidth else totalChildWidth
            let mutable attempts = 0
            while currentX = 0.0 && (fst (widthAt currentY (currentLineHeight ())) + lineFitTolerance < dropNeed) && attempts < 10 do
                match dropBelow currentY with
                | None -> attempts <- 10
                | Some y -> currentY <- y; attempts <- attempts + 1
            if currentX > 0.0 then currentX <- currentX + interElementSpace
            currentX <- currentX + item.MarginLeft
            currentLine <- (item.Payload, currentX) :: currentLine
            currentX <- currentX + item.Width + item.MarginRight
            lineAscent <- max lineAscent item.Above
            lineDescent <- max lineDescent item.Below
            lineAscent <- max lineAscent item.StrutAbove
            lineDescent <- max lineDescent item.StrutBelow
            lineTopAligned <- max lineTopAligned item.TopAlignedHeight
            lineBottomAligned <- max lineBottomAligned item.BottomAlignedHeight
            pendingSpace <- item.TrailingSpace
            prevNoWrap <- item.NoWrap
            currentBreakSuffix <-
                item.BreakSuffixPayload
                |> Option.map (fun payload -> (payload, item.BreakSuffixWidth, currentX))
    finishLine ()
    List.ofSeq lines

/// Break a word into smaller segments at character boundaries (shared primitive above).
let private breakWordAtChars (style: Style) (text: string) (maxWidth: float) (letterSpacing: float) : MeasuredSegment list =
    if text.Length = 0 then []
    else
        let height = style.FontSize * (match style.LineHeight with Some lh -> lh | None -> 1.15)
        let measure (s: string) =
            let displayText = stripSoftHyphens s
            measureBaseWidth style displayText + float (max 0 (displayText.Length - 1)) * letterSpacing
        splitAtCharBoundaries measure text maxWidth
        |> List.map (fun substr -> { Text = stripSoftHyphens substr; Width = measure substr; Height = height; IsNewline = false; DiscretionaryHyphenAfter = false })

/// Layout segments with word-break and overflow-wrap support
let layoutSegmentsWithBreak (segments: MeasuredSegment list) (maxWidth: float) (align: TextAlign) (whiteSpace: WhiteSpace) (wordSpacing: float option) (defaultHeight: float) (wordBreak: WordBreak) (overflowWrap: OverflowWrap) (style: Style option) : TextLine list =
    match (Browser.Fonts.installed ()).TraceText with
    | Some t ->
        t.LineLayouts <- t.LineLayouts + 1
        match whiteSpace with
        | Pre | PreWrap | BreakSpaces -> t.PreservedLineLayouts <- t.PreservedLineLayouts + 1
        | _ -> ()
    | None -> ()
    // A single input segment never needs inter-word spacing (even if wrapping
    // splits it: pieces of one word are glued). Don't measure a space for it.
    let spaceWidth =
        match segments with
        | _ :: _ :: _ ->
            let baseWidth =
                match style with
                | Some s ->
                    let measured = Browser.TextMetrics.measureTextForStyle s " "
                    if measured > 0.0 then measured else s.FontSize * 0.25
                | None ->
                    let width = segments.Head.Width
                    if width > 0.0 then width * 0.3 else 5.0
            baseWidth + Option.defaultValue 0.0 wordSpacing
        | _ -> 0.0
    let letterSpacing = style |> Option.bind (fun s -> s.LetterSpacing) |> Option.defaultValue 0.0

    // Should we break long words?
    let shouldBreakWords =
        wordBreak = BreakAll ||
        wordBreak = BreakWord ||
        overflowWrap = OverflowWrapBreakWord ||
        overflowWrap = OverflowWrapAnywhere

    let textAlignLast =
        style
        |> Option.bind (fun s -> parseTextAlignLastDir s.TextAlignLast (s.Direction = Some "rtl"))

    // `words` pairs each word with whether it is glued to the previous one: a piece of the same
    // source word (split at a hyphen, a solidus, or a character boundary, or a break hyphen), which
    // has no space before it.
    let finalizeLine (words: (MeasuredSegment * bool) list) (width: float) (height: float) (y: float) (align: TextAlign) (isLastLine: bool) : TextLine =
        let words = List.rev words
        let filteredWords =
            words
            |> List.map (fun (w, glued) -> ({ w with Text = stripSoftHyphens w.Text; DiscretionaryHyphenAfter = false }, glued))
            |> List.filter (fun (w, _) -> w.Text.Length > 0)
        let wordCount = filteredWords.Length
        let isSingleCJK (text: string) = text.Length = 1 && isCJK text.[0]
        let wordsArr = filteredWords |> Array.ofList
        // No space, and no justification opportunity, between word i and word i + 1.
        let skipSpaceAfter (i: int) =
            let (current, _) = wordsArr.[i]
            let (next, nextGlued) = wordsArr.[i + 1]
            nextGlued || (isSingleCJK current.Text && isSingleCJK next.Text)

        // For the last line, use text-align-last if specified
        let effectiveAlign =
            if isLastLine then
                textAlignLast |> Option.defaultValue (if align = Justify then Left else align)
            else
                align

        // Calculate base offset and extra spacing for justify
        let (xOffset, justifyExtraSpace) =
            match effectiveAlign with
            | Left -> (0.0, 0.0)
            | Center -> ((maxWidth - width) / 2.0, 0.0)
            | Right -> (maxWidth - width, 0.0)
            | Justify ->
                // Distribute extra space between word gaps; a line with none stays as it is
                let mutable gaps = 0
                for i in 0 .. wordCount - 2 do
                    if not (skipSpaceAfter i) then gaps <- gaps + 1
                if gaps = 0 then
                    (0.0, 0.0)
                else
                    let extraSpace = maxWidth - width
                    (0.0, extraSpace / float gaps)

        // Position words with justify spacing
        let mutable x = xOffset
        let wordsWithPos =
            wordsArr
            |> Array.mapi (fun i (w, _) ->
                let pos = x
                let skipSpace = i < wordCount - 1 && skipSpaceAfter i
                let spaceBetween = if i < wordCount - 1 && not skipSpace then spaceWidth else 0.0
                // Add extra space for justify (but not after the last word, and not between CJK)
                let extraSpace = if i < wordCount - 1 && not skipSpace then justifyExtraSpace else 0.0
                x <- x + w.Width + spaceBetween + extraSpace
                ({ Text = w.Text; Width = w.Width; Height = w.Height }, pos))
            |> Array.toList

        let lineText = System.Text.StringBuilder()
        for i in 0 .. wordCount - 1 do
            let (w, _) = wordsArr.[i]
            lineText.Append(w.Text) |> ignore
            if i < wordCount - 1 && not (skipSpaceAfter i) then lineText.Append(' ') |> ignore

        { Words = wordsWithPos; Text = lineText.ToString(); Width = width; Height = (if height > 0.0 then height else defaultHeight); Y = y }

    match whiteSpace with
    | Nowrap | Pre ->
        // Handle newlines but no soft wrapping
        let rec buildLines (remaining: MeasuredSegment list) (currentLine: (MeasuredSegment * bool) list) (currentWidth: float) (yOffset: float) (lines: TextLine list) : TextLine list =
            match remaining with
            | [] ->
                if currentLine |> List.exists (fun (s, _) -> s.Text.Length > 0) then
                    let height = lineHeightOrDefault defaultHeight (currentLine |> List.map fst)
                    let line = finalizeLine currentLine currentWidth height yOffset align true  // Last line
                    List.rev (line :: lines)
                elif not lines.IsEmpty then
                    List.rev lines
                else
                    []
            | seg :: rest ->
                if seg.IsNewline then
                    // Force line break - check if there's more content after
                    let hasMoreContent = rest |> List.exists (fun s -> s.Text.Length > 0 || s.IsNewline)
                    let height = lineHeightOrDefault defaultHeight (currentLine |> List.map fst)
                    let line = finalizeLine currentLine currentWidth height yOffset align (not hasMoreContent)
                    buildLines rest [] 0.0 (yOffset + height) (line :: lines)
                else
                    // Add to current line (no wrapping)
                    let newWidth = if currentLine.IsEmpty then seg.Width else currentWidth + spaceWidth + seg.Width
                    buildLines rest ((seg, false) :: currentLine) newWidth yOffset lines

        buildLines segments [] 0.0 0.0 []

    | Normal | PreWrap | PreLine | BreakSpaces ->
        // Multi-line with wrapping (and newline handling for PreWrap/PreLine).
        // The greedy wrap DECISION is delegated to the shared core
        // (breakIntoLines), so this path and the on-screen inline FC break
        // identically. This wrapper only (a) splits at forced newlines to
        // preserve blank lines, (b) prepares items (CJK-aware spacing, over-wide
        // word pre-splitting), and (c) positions each line via finalizeLine
        // (justify / text-align-last / CJK skip-space).
        let isSingleCJK (text: string) = text.Length = 1 && isCJK text.[0]

        // Split the segment stream into runs separated by forced newlines.
        // N newlines ⇒ N+1 runs; an empty run between two newlines is a blank line.
        let runs =
            let acc = ResizeArray<MeasuredSegment list>()
            let cur = ResizeArray<MeasuredSegment>()
            for seg in segments do
                if seg.IsNewline then
                    acc.Add(List.ofSeq cur); cur.Clear()
                else cur.Add(seg)
            acc.Add(List.ofSeq cur)
            List.ofSeq acc

        let measureSegmentText (s: Style) (text: string) (discretionaryHyphenAfter: bool) =
            let displayText = stripSoftHyphens text
            let width = measureBaseWidth s displayText + float (max 0 (displayText.Length - 1)) * letterSpacing
            let height = s.FontSize * (match s.LineHeight with Some lh -> lh | None -> 1.15)
            { Text = displayText; Width = width; Height = height; IsNewline = false; DiscretionaryHyphenAfter = discretionaryHyphenAfter }

        let splitAtOpportunitiesForSegment (seg: MeasuredSegment) =
            match style with
            | Some s ->
                let pieces = splitAtBreakOpportunities s.Hyphens seg.Text
                if pieces.Length = 1 then
                    let p = pieces.Head
                    let measured = measureSegmentText s p.Text p.DiscretionaryHyphenAfter
                    [{ seg with Text = measured.Text; Width = measured.Width; DiscretionaryHyphenAfter = measured.DiscretionaryHyphenAfter }]
                else
                    pieces |> List.map (fun p -> measureSegmentText s p.Text p.DiscretionaryHyphenAfter)
            | None -> [{ seg with Text = stripSoftHyphens seg.Text; DiscretionaryHyphenAfter = false }]

        // Prepare one run's words into break items. Words are first split at real
        // UAX/manual opportunities, then over-wide pieces are pre-split at character
        // boundaries when word-break/overflow-wrap allows.
        let buildItemsForRun (run: MeasuredSegment list) : BreakItem<MeasuredSegment * bool> list =
            let items = ResizeArray<BreakItem<MeasuredSegment * bool>>()
            let mutable prevWord : MeasuredSegment option = None
            let explicitSpaces = whiteSpace = BreakSpaces
            for seg in run do
                if seg.Text.Length = 0 then () else
                let opportunityParts = splitAtOpportunitiesForSegment seg
                let parts =
                    opportunityParts
                    |> List.collect (fun part ->
                        if shouldBreakWords && part.Width > maxWidth && part.Text.Length > 1 then
                            match style with
                            | Some s ->
                                let broken = breakWordAtChars s part.Text maxWidth letterSpacing
                                if broken.Length <= 1 then [part] else broken
                            | None -> [part]
                        else [part])
                parts |> List.iteri (fun k part ->
                    // Inter-word space: a single space, except suppressed between
                    // two adjacent single CJK characters, and zero between the
                    // glued character-chunks of a single broken word.
                    let leading =
                        if k > 0 then 0.0
                        elif explicitSpaces then 0.0
                        else
                            match prevWord with
                            | None -> 0.0
                            | Some pw -> if isSingleCJK pw.Text && isSingleCJK part.Text then 0.0 else spaceWidth
                    let breakSuffix =
                        match part.DiscretionaryHyphenAfter, style with
                        | true, Some s -> Some (measureSegmentText s "-" false)
                        | _ -> None
                    items.Add
                        { Width = part.Width; MarginLeft = 0.0; MarginRight = 0.0
                          Above = part.Height; Below = 0.0
                          StrutAbove = 0.0; StrutBelow = 0.0; TopAlignedHeight = 0.0; BottomAlignedHeight = 0.0
                          LeadingSpace = leading; TrailingSpace = 0.0
                          IsSignal = false; IsOutOfFlow = false; IsBr = false; NoWrap = false; BrAscent = 0.0; BrDefaultHeight = 0.0
                          BreakSuffixWidth = breakSuffix |> Option.map (fun s -> s.Width) |> Option.defaultValue 0.0
                          BreakSuffixPayload = breakSuffix |> Option.map (fun s -> (s, true))
                          Payload = (part, k > 0) })
                prevWord <- List.tryLast parts
            List.ofSeq items

        let widthAtConst _ _ = (maxWidth, 0.0)
        let dropNone _ = None

        // Collect line specs (words in source order, width, height, y), then
        // finalize. Only the last emitted line is the "last line" (text-align-last).
        let specs = ResizeArray<(MeasuredSegment * bool) list * float * float * float>()
        let mutable currentY = 0.0
        let lastIdx = runs.Length - 1
        runs |> List.iteri (fun i run ->
            if run |> List.exists (fun s -> s.Text.Length > 0) then
                let items = buildItemsForRun run
                let bls = breakIntoLines items widthAtConst dropNone currentY
                for bl in bls do
                    specs.Add(bl.Items |> List.map fst, bl.Width, bl.Height, bl.Y)
                match List.tryLast bls with
                | Some bl -> currentY <- bl.Y + bl.Height
                | None -> ()
            elif i < lastIdx then
                // Empty run before a newline ⇒ a forced blank line.
                specs.Add([], 0.0, defaultHeight, currentY)
                currentY <- currentY + defaultHeight)

        let count = specs.Count
        specs
        |> Seq.mapi (fun i (words, w, h, y) ->
            // finalizeLine reverses its input back to source order.
            finalizeLine (List.rev words) w h y align (i = count - 1))
        |> List.ofSeq

/// Layout segments into lines with wrapping and newline handling (default word-break)
let layoutSegments (segments: MeasuredSegment list) (maxWidth: float) (align: TextAlign) (whiteSpace: WhiteSpace) (wordSpacing: float option) (defaultHeight: float) : TextLine list =
    layoutSegmentsWithBreak segments maxWidth align whiteSpace wordSpacing defaultHeight WordBreakNormal OverflowWrapNormal None

/// Layout words into lines with wrapping (legacy interface)
let layoutWords (words: Word list) (maxWidth: float) (align: TextAlign) (whiteSpace: WhiteSpace) (wordSpacing: float option) : TextLine list =
    // Convert Words to MeasuredSegments
    let segments = words |> List.map (fun w -> { Text = w.Text; Width = w.Width; Height = w.Height; IsNewline = false; DiscretionaryHyphenAfter = false })
    let defaultHeight = words |> List.tryHead |> Option.map (fun w -> w.Height) |> Option.defaultValue 16.0
    layoutSegments segments maxWidth align whiteSpace wordSpacing defaultHeight

/// Parse white-space property
let parseWhiteSpace (value: string option) : WhiteSpace =
    match value with
    | Some "nowrap" -> Nowrap
    | Some "pre" -> Pre
    | Some "pre-wrap" -> PreWrap
    | Some "pre-line" -> PreLine
    | Some "break-spaces" -> BreakSpaces
    | _ -> Normal

/// Parse text-align property. start/end resolve against the inline base direction;
/// the engine only supports left-to-right, so start=left and end=right.
/// Resolve text-align, mapping the direction-relative `start`/`end` (and the unset
/// default, which is `start`) per the inline base direction: in LTR, start=left;
/// in RTL, start=right. `isRtl` reflects `direction: rtl`.
let parseTextAlignDir (value: string option) (isRtl: bool) : TextAlign =
    match value with
    | Some "center" -> Center
    | Some "justify" -> Justify
    | Some "right" -> Right
    | Some "left" -> Left
    | Some "end" -> if isRtl then Left else Right
    | Some "start" | None -> if isRtl then Right else Left
    | _ -> if isRtl then Right else Left

let parseTextAlign (value: string option) : TextAlign = parseTextAlignDir value false

/// Parse vertical-align property
let parseVerticalAlign (value: string option) : VerticalAlign =
    match value with
    | Some "top" -> Top
    | Some "middle" -> Middle
    | Some "bottom" -> Bottom
    | _ -> Baseline

/// Parse word-break property
let parseWordBreak (value: string option) : WordBreak =
    match value with
    | Some "break-all" -> BreakAll
    | Some "keep-all" -> KeepAll
    | Some "break-word" -> BreakWord
    | _ -> WordBreakNormal

/// Parse overflow-wrap property
let parseOverflowWrap (value: string option) : OverflowWrap =
    match value with
    | Some "break-word" -> OverflowWrapBreakWord
    | Some "anywhere" -> OverflowWrapAnywhere
    | _ -> OverflowWrapNormal
