/// Text layout with word breaking, line wrapping, and alignment
module Browser.TextLayout

open Browser.Style

/// White space handling mode
type WhiteSpace = Normal | Nowrap | Pre | PreWrap | PreLine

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
        // Capitalize first letter of each word
        let words = text.Split(' ')
        words
        |> Array.map (fun w ->
            if w.Length > 0 then
                System.Char.ToUpperInvariant(w.[0]).ToString() + w.Substring(1).ToLowerInvariant()
            else w)
        |> String.concat " "

/// Break text into words/segments for layout
/// Returns list of (text, isNewline) where isNewline indicates a forced line break
type TextSegment = { Text: string; IsNewline: bool }

let breakWords (text: string) (whiteSpace: WhiteSpace) : TextSegment list =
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
        text.Split([|'\n'|])
        |> Array.toList
        |> List.collect (fun line ->
            // Split line into words but preserve spaces
            let words = line.Split([|' '|]) |> Array.toList
            let wordSegs = words |> List.map (fun w -> { Text = w; IsNewline = false })
            wordSegs @ [{ Text = ""; IsNewline = true }])
        |> (fun segs -> if segs.Length > 0 then segs |> List.take (segs.Length - 1) else segs)

    | PreLine ->
        // Collapse spaces but preserve newlines, allow wrapping
        text.Split([|'\n'|])
        |> Array.toList
        |> List.collect (fun line ->
            let words =
                line.Split([|' '; '\t'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
                |> Array.toList
                |> List.map (fun w -> { Text = w; IsNewline = false })
            words @ [{ Text = ""; IsNewline = true }])
        |> (fun segs -> if segs.Length > 0 then segs |> List.take (segs.Length - 1) else segs)

    | Normal ->
        // Collapse whitespace, wrap lines
        text.Split([|' '; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList
        |> List.map (fun w -> { Text = w; IsNewline = false })

    | Nowrap ->
        // Collapse whitespace, no wrapping
        text.Split([|' '; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.toList
        |> List.map (fun w -> { Text = w; IsNewline = false })

/// Measured segment with dimensions
type MeasuredSegment = {
    Text: string
    Width: float
    Height: float
    IsNewline: bool
}

/// Measure word/segment dimensions (simplified: 0.6em per char)
let measureWord (style: Style) (word: string) : Word =
    let charWidth = style.FontSize * 0.6
    let letterSpacing = style.LetterSpacing |> Option.defaultValue 0.0
    let width = float word.Length * charWidth + float (max 0 (word.Length - 1)) * letterSpacing
    let height = style.FontSize * (match style.LineHeight with Some lh -> lh | None -> 1.2)
    { Text = word; Width = width; Height = height }

/// Measure a text segment
let measureSegment (style: Style) (segment: TextSegment) : MeasuredSegment =
    let charWidth = style.FontSize * 0.6
    let letterSpacing = style.LetterSpacing |> Option.defaultValue 0.0
    let width = float segment.Text.Length * charWidth + float (max 0 (segment.Text.Length - 1)) * letterSpacing
    let height = style.FontSize * (match style.LineHeight with Some lh -> lh | None -> 1.2)
    { Text = segment.Text; Width = width; Height = height; IsNewline = segment.IsNewline }

/// Line of text with positioned words
type TextLine = {
    Words: (Word * float) list  // (word, x-offset)
    Width: float
    Height: float
    Y: float
}

/// Break a word into smaller segments at character boundaries
let private breakWordAtChars (style: Style) (text: string) (maxWidth: float) (charWidth: float) (letterSpacing: float) : MeasuredSegment list =
    if text.Length = 0 then []
    else
        let height = style.FontSize * (match style.LineHeight with Some lh -> lh | None -> 1.2)
        let segments = ResizeArray<MeasuredSegment>()
        let mutable currentStart = 0
        let mutable currentWidth = 0.0

        for i = 0 to text.Length - 1 do
            let charW = charWidth + (if i > currentStart then letterSpacing else 0.0)
            if currentWidth + charW > maxWidth && i > currentStart then
                // Break here
                let substr = text.Substring(currentStart, i - currentStart)
                let w = float substr.Length * charWidth + float (max 0 (substr.Length - 1)) * letterSpacing
                segments.Add({ Text = substr; Width = w; Height = height; IsNewline = false })
                currentStart <- i
                currentWidth <- charWidth
            else
                currentWidth <- currentWidth + charW

        // Add remaining text
        if currentStart < text.Length then
            let substr = text.Substring(currentStart)
            let w = float substr.Length * charWidth + float (max 0 (substr.Length - 1)) * letterSpacing
            segments.Add({ Text = substr; Width = w; Height = height; IsNewline = false })

        segments |> List.ofSeq

/// Layout segments with word-break and overflow-wrap support
let layoutSegmentsWithBreak (segments: MeasuredSegment list) (maxWidth: float) (align: TextAlign) (whiteSpace: WhiteSpace) (wordSpacing: float option) (defaultHeight: float) (wordBreak: WordBreak) (overflowWrap: OverflowWrap) (style: Style option) : TextLine list =
    let baseSpaceWidth = segments |> List.tryHead |> Option.map (fun s -> if s.Width > 0.0 then s.Width * 0.3 else 5.0) |> Option.defaultValue 5.0
    let spaceWidth = baseSpaceWidth + (wordSpacing |> Option.defaultValue 0.0)

    // Get char metrics for word breaking
    let charWidth = style |> Option.map (fun s -> s.FontSize * 0.6) |> Option.defaultValue 9.6
    let letterSpacing = style |> Option.bind (fun s -> s.LetterSpacing) |> Option.defaultValue 0.0
    let fontSize = style |> Option.map (fun s -> s.FontSize) |> Option.defaultValue 16.0

    // Should we break long words?
    let shouldBreakWords =
        wordBreak = BreakAll ||
        wordBreak = BreakWord ||
        overflowWrap = OverflowWrapBreakWord ||
        overflowWrap = OverflowWrapAnywhere

    // Get text-align-last from style if available
    let textAlignLast =
        style
        |> Option.bind (fun s -> s.TextAlignLast)
        |> Option.bind (fun v ->
            match v with
            | "left" -> Some Left
            | "center" -> Some Center
            | "right" -> Some Right
            | "justify" -> Some Justify
            | "auto" -> None  // Auto means use text-align
            | _ -> None)

    let finalizeLine (words: MeasuredSegment list) (width: float) (height: float) (y: float) (align: TextAlign) (isLastLine: bool) =
        let words = List.rev words
        let filteredWords = words |> List.filter (fun w -> w.Text.Length > 0)
        let wordCount = filteredWords.Length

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
                // Don't justify single-word lines
                if wordCount <= 1 then
                    (0.0, 0.0)
                else
                    // Distribute extra space between word gaps
                    let extraSpace = maxWidth - width
                    let gaps = float (wordCount - 1)
                    (0.0, extraSpace / gaps)

        // Position words with justify spacing
        let mutable x = xOffset
        let wordsWithPos =
            filteredWords
            |> List.mapi (fun i w ->
                let pos = x
                // Add extra space for justify (but not after the last word)
                let extraSpace = if i < wordCount - 1 then justifyExtraSpace else 0.0
                x <- x + w.Width + spaceWidth + extraSpace
                ({ Text = w.Text; Width = w.Width; Height = w.Height }, pos))

        { Words = wordsWithPos; Width = width; Height = (if height > 0.0 then height else defaultHeight); Y = y }

    match whiteSpace with
    | Nowrap | Pre ->
        // Handle newlines but no soft wrapping
        let rec buildLines remaining currentLine currentWidth yOffset lines =
            match remaining with
            | [] ->
                if currentLine |> List.exists (fun s -> s.Text.Length > 0) then
                    let height = currentLine |> List.map (fun s -> s.Height) |> (fun hs -> if hs.IsEmpty then defaultHeight else List.max hs)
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
                    let height = currentLine |> List.map (fun s -> s.Height) |> (fun hs -> if hs.IsEmpty then defaultHeight else List.max hs)
                    let line = finalizeLine currentLine currentWidth height yOffset align (not hasMoreContent)
                    buildLines rest [] 0.0 (yOffset + height) (line :: lines)
                else
                    // Add to current line (no wrapping)
                    let newWidth = if currentLine.IsEmpty then seg.Width else currentWidth + spaceWidth + seg.Width
                    buildLines rest (seg :: currentLine) newWidth yOffset lines

        buildLines segments [] 0.0 0.0 []

    | Normal | PreWrap | PreLine ->
        // Multi-line with wrapping (and newline handling for PreWrap/PreLine)
        let rec buildLines remaining currentLine currentWidth yOffset lines =
            match remaining with
            | [] ->
                if currentLine |> List.exists (fun s -> s.Text.Length > 0) then
                    let height = currentLine |> List.map (fun s -> s.Height) |> (fun hs -> if hs.IsEmpty then defaultHeight else List.max hs)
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
                    let height = currentLine |> List.map (fun s -> s.Height) |> (fun hs -> if hs.IsEmpty then defaultHeight else List.max hs)
                    let line = finalizeLine currentLine currentWidth height yOffset align (not hasMoreContent)
                    buildLines rest [] 0.0 (yOffset + height) (line :: lines)
                elif seg.Text.Length = 0 then
                    // Skip empty segments
                    buildLines rest currentLine currentWidth yOffset lines
                elif currentLine.IsEmpty then
                    // First word on line
                    if shouldBreakWords && seg.Width > maxWidth && seg.Text.Length > 1 then
                        // Word too long - break it at character boundaries
                        match style with
                        | Some s ->
                            let brokenParts = breakWordAtChars s seg.Text maxWidth charWidth letterSpacing
                            buildLines (brokenParts @ rest) currentLine currentWidth yOffset lines
                        | None ->
                            // No style info, just add the segment
                            buildLines rest [seg] seg.Width yOffset lines
                    else
                        buildLines rest [seg] seg.Width yOffset lines
                elif currentWidth + spaceWidth + seg.Width <= maxWidth then
                    // Word fits on current line
                    buildLines rest (seg :: currentLine) (currentWidth + spaceWidth + seg.Width) yOffset lines
                else
                    // Word doesn't fit
                    if shouldBreakWords && seg.Width > maxWidth then
                        // Long word - flush current line first, then break the word
                        let height = currentLine |> List.map (fun s -> s.Height) |> (fun hs -> if hs.IsEmpty then defaultHeight else List.max hs)
                        let line = finalizeLine currentLine currentWidth height yOffset align false  // Not last line
                        match style with
                        | Some s ->
                            let brokenParts = breakWordAtChars s seg.Text maxWidth charWidth letterSpacing
                            buildLines (brokenParts @ rest) [] 0.0 (yOffset + height) (line :: lines)
                        | None ->
                            buildLines (seg :: rest) [] 0.0 (yOffset + height) (line :: lines)
                    else
                        // Normal word - flush current line and start new one with this word
                        let height = currentLine |> List.map (fun s -> s.Height) |> (fun hs -> if hs.IsEmpty then defaultHeight else List.max hs)
                        let line = finalizeLine currentLine currentWidth height yOffset align false  // Not last line
                        buildLines (seg :: rest) [] 0.0 (yOffset + height) (line :: lines)

        buildLines segments [] 0.0 0.0 []

/// Layout segments into lines with wrapping and newline handling (default word-break)
let layoutSegments (segments: MeasuredSegment list) (maxWidth: float) (align: TextAlign) (whiteSpace: WhiteSpace) (wordSpacing: float option) (defaultHeight: float) : TextLine list =
    layoutSegmentsWithBreak segments maxWidth align whiteSpace wordSpacing defaultHeight WordBreakNormal OverflowWrapNormal None

/// Layout words into lines with wrapping (legacy interface)
let layoutWords (words: Word list) (maxWidth: float) (align: TextAlign) (whiteSpace: WhiteSpace) (wordSpacing: float option) : TextLine list =
    // Convert Words to MeasuredSegments
    let segments = words |> List.map (fun w -> { Text = w.Text; Width = w.Width; Height = w.Height; IsNewline = false })
    let defaultHeight = words |> List.tryHead |> Option.map (fun w -> w.Height) |> Option.defaultValue 16.0
    layoutSegments segments maxWidth align whiteSpace wordSpacing defaultHeight

/// Parse white-space property
let parseWhiteSpace (value: string option) : WhiteSpace =
    match value with
    | Some "nowrap" -> Nowrap
    | Some "pre" -> Pre
    | Some "pre-wrap" -> PreWrap
    | Some "pre-line" -> PreLine
    | _ -> Normal

/// Parse text-align property
let parseTextAlign (value: string option) : TextAlign =
    match value with
    | Some "center" -> Center
    | Some "right" -> Right
    | Some "justify" -> Justify
    | _ -> Left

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
