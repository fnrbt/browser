/// The decoders of the Encoding Standard (https://encoding.spec.whatwg.org/): every encoding's
/// labels (EncodingIndexes.labelName), UTF-8, UTF-16BE/LE, the single-byte encodings,
/// gb18030 / GBK, Big5, EUC-JP, ISO-2022-JP, Shift_JIS, EUC-KR, replacement and
/// x-user-defined, decoding from the indexes in EncodingIndexes.fs (generated from the
/// standard's index files by tools/encoding-indexes/gen.py). A decoder can stream: what a
/// chunk ends in the middle of waits for the next one. FileReader.readAsText and TextDecoder
/// decode through it.
module Browser.DomBindings.Encodings

open Browser
open Browser.DomBindings.Types

/// A decoder's state between chunks (TextDecoder's, or a one-shot decode's): the encoding's
/// canonical name, whether an error ends decoding (fatal) or gives U+FFFD, the bytes of an
/// unfinished sequence, and ISO-2022-JP's state and output flag.
[<SharedJsObject>]
type DecoderState = {
    Name: string
    Fatal: bool
    IgnoreBOM: bool
    mutable Pending: byte[]
    mutable BomSeen: bool
    mutable IsoState: int
    mutable IsoOutput: bool
}

let newDecoder (name: string) (fatal: bool) (ignoreBOM: bool) : DecoderState =
    { Name = name; Fatal = fatal; IgnoreBOM = ignoreBOM; Pending = [||]; BomSeen = false
      IsoState = 0; IsoOutput = false }

let private asciiLower (text: string) =
    let sb = System.Text.StringBuilder(text.Length)
    for c in text do
        sb.Append(if c >= 'A' && c <= 'Z' then char (int c + 32) else c) |> ignore
    sb.ToString()

/// Get an encoding (Encoding §4.2): the canonical name a label names, "" for none.
let nameOfLabel (label: string) : string =
    EncodingIndexes.labelName (asciiLower (label.Trim([| ' '; '\t'; '\n'; '\012'; '\r' |])))

let private append (sb: System.Text.StringBuilder) (cp: int) =
    if cp < 0x10000 then sb.Append(char cp) |> ignore
    else
        let v = cp - 0x10000
        sb.Append(char (0xD800 + (v >>> 10))) |> ignore
        sb.Append(char (0xDC00 + (v &&& 0x3FF))) |> ignore

let private at (table: string) (pointer: int) =
    if pointer >= 0 && pointer < table.Length then int table.[pointer] else 0

/// index Big5 code point: the low 16 bits from big5, plane 2 for a pointer in big5Astral.
let private big5CodePoint (pointer: int) =
    let low = at EncodingIndexes.big5 pointer
    if low = 0 then 0
    else
        let astral = EncodingIndexes.big5Astral
        let mutable lo = 0
        let mutable hi = astral.Length - 1
        let mutable found = false
        while not found && lo <= hi do
            let mid = (lo + hi) / 2
            let p = int astral.[mid]
            if p = pointer then found <- true
            elif p < pointer then lo <- mid + 1
            else hi <- mid - 1
        if found then 0x20000 + low else low

/// index gb18030 ranges code point (Encoding §5): 0 for none.
let private gb18030RangesCodePoint (pointer: int) =
    if (pointer > 39419 && pointer < 189000) || pointer > 1237575 then 0
    elif pointer >= 189000 then 0x10000 + pointer - 189000
    elif pointer = 7457 then 0xE7C7
    else
        let ranges = EncodingIndexes.gb18030Ranges
        let mutable k = 0
        while k + 2 < ranges.Length && ranges.[k + 2] <= pointer do k <- k + 2
        ranges.[k + 1] + pointer - ranges.[k]

/// Decode `input` after the state's pending bytes. `flush`: this is the end of the stream (an
/// unfinished sequence is an error); otherwise it waits in the state. None when the decoder is
/// fatal and met an error.
let decodeChunk (state: DecoderState) (input: byte[]) (flush: bool) : string option =
    let bytes = if state.Pending.Length = 0 then input else Array.append state.Pending input
    state.Pending <- [||]
    let n = bytes.Length
    let sb = System.Text.StringBuilder(n)
    let mutable failed = false
    let mutable i = 0
    let error () =
        if state.Fatal then failed <- true else sb.Append('�') |> ignore
    // A sequence that starts at `start` runs past the end: an error at the end of the stream,
    // otherwise its bytes wait for the next chunk.
    let truncated (start: int) =
        if flush then error ()
        else state.Pending <- Array.sub bytes start (n - start)
        i <- n
    let name = state.Name
    if name = "replacement" then
        if n > 0 && not state.BomSeen then
            error ()
            state.BomSeen <- true   // the replacement decoder's error comes once per stream
        i <- n
    elif name = "UTF-8" then
        while not failed && i < n do
            let b = int bytes.[i]
            if b < 0x80 then
                sb.Append(char b) |> ignore
                i <- i + 1
            else
                let need, lower, upper =
                    if b >= 0xC2 && b <= 0xDF then 1, 0x80, 0xBF
                    elif b = 0xE0 then 2, 0xA0, 0xBF
                    elif b = 0xED then 2, 0x80, 0x9F
                    elif b >= 0xE1 && b <= 0xEF then 2, 0x80, 0xBF
                    elif b = 0xF0 then 3, 0x90, 0xBF
                    elif b = 0xF4 then 3, 0x80, 0x8F
                    elif b >= 0xF1 && b <= 0xF3 then 3, 0x80, 0xBF
                    else 0, 0, 0
                if need = 0 then
                    error ()
                    i <- i + 1
                else
                    let mutable cp = b &&& (if need = 1 then 0x1F elif need = 2 then 0x0F else 0x07)
                    let mutable j = 1
                    let mutable bad = false
                    while not bad && j <= need && i + j < n do
                        let c = int bytes.[i + j]
                        let lo = if j = 1 then lower else 0x80
                        let hi = if j = 1 then upper else 0xBF
                        if c < lo || c > hi then bad <- true
                        else
                            cp <- (cp <<< 6) ||| (c &&& 0x3F)
                            j <- j + 1
                    if bad then
                        // The bytes so far are one error; the offending byte starts over.
                        error ()
                        i <- i + j
                    elif j <= need then truncated i
                    else
                        append sb cp
                        i <- i + need + 1
    elif name = "UTF-16LE" || name = "UTF-16BE" then
        let big = name = "UTF-16BE"
        let unitAt (k: int) =
            if big then (int bytes.[k] <<< 8) ||| int bytes.[k + 1] else int bytes.[k] ||| (int bytes.[k + 1] <<< 8)
        while not failed && i < n do
            if i + 1 >= n then truncated i
            else
                let u = unitAt i
                if u >= 0xD800 && u <= 0xDBFF then
                    if i + 3 >= n then truncated i
                    else
                        let next = unitAt (i + 2)
                        if next >= 0xDC00 && next <= 0xDFFF then
                            sb.Append(char u).Append(char next) |> ignore
                            i <- i + 4
                        else
                            error ()
                            i <- i + 2
                elif u >= 0xDC00 && u <= 0xDFFF then
                    error ()
                    i <- i + 2
                else
                    sb.Append(char u) |> ignore
                    i <- i + 2
    elif name = "x-user-defined" then
        for k in 0 .. n - 1 do
            let b = int bytes.[k]
            sb.Append(char (if b < 0x80 then b else 0xF780 + b - 0x80)) |> ignore
        i <- n
    elif name = "gb18030" || name = "GBK" then
        let table = EncodingIndexes.gb18030
        while not failed && i < n do
            let b = int bytes.[i]
            if b < 0x80 then
                sb.Append(char b) |> ignore
                i <- i + 1
            elif b = 0x80 then
                sb.Append('€') |> ignore
                i <- i + 1
            elif b = 0xFF then
                error ()
                i <- i + 1
            elif i + 1 >= n then truncated i
            else
                let b2 = int bytes.[i + 1]
                if b2 >= 0x30 && b2 <= 0x39 then
                    if i + 2 >= n then truncated i
                    else
                        let b3 = int bytes.[i + 2]
                        if b3 < 0x81 || b3 > 0xFE then
                            error ()
                            i <- i + 1
                        elif i + 3 >= n then truncated i
                        else
                            let b4 = int bytes.[i + 3]
                            if b4 < 0x30 || b4 > 0x39 then
                                error ()
                                i <- i + 1
                            else
                                let pointer = (((b - 0x81) * 10 + b2 - 0x30) * 126 + b3 - 0x81) * 10 + b4 - 0x30
                                let cp = gb18030RangesCodePoint pointer
                                if cp = 0 then error () else append sb cp
                                i <- i + 4
                else
                    let offset = if b2 < 0x7F then 0x40 else 0x41
                    let pointer =
                        if (b2 >= 0x40 && b2 <= 0x7E) || (b2 >= 0x80 && b2 <= 0xFE) then (b - 0x81) * 190 + b2 - offset else -1
                    let cp = at table pointer
                    if cp <> 0 then
                        append sb cp
                        i <- i + 2
                    else
                        error ()
                        i <- i + (if b2 < 0x80 then 1 else 2)
    elif name = "Big5" then
        while not failed && i < n do
            let b = int bytes.[i]
            if b < 0x80 then
                sb.Append(char b) |> ignore
                i <- i + 1
            elif b = 0x80 || b = 0xFF then
                error ()
                i <- i + 1
            elif i + 1 >= n then truncated i
            else
                let b2 = int bytes.[i + 1]
                let offset = if b2 < 0x7F then 0x40 else 0x62
                let pointer =
                    if (b2 >= 0x40 && b2 <= 0x7E) || (b2 >= 0xA1 && b2 <= 0xFE) then (b - 0x81) * 157 + b2 - offset else -1
                // Four pointers decode to two code points each.
                let pair =
                    if pointer = 1133 then "\u00CA\u0304"
                    elif pointer = 1135 then "\u00CA\u030C"
                    elif pointer = 1164 then "\u00EA\u0304"
                    elif pointer = 1166 then "\u00EA\u030C"
                    else ""
                if pair <> "" then
                    sb.Append(pair) |> ignore
                    i <- i + 2
                else
                    let cp = if pointer >= 0 then big5CodePoint pointer else 0
                    if cp <> 0 then
                        append sb cp
                        i <- i + 2
                    else
                        error ()
                        i <- i + (if b2 < 0x80 then 1 else 2)
    elif name = "EUC-KR" then
        let table = EncodingIndexes.eucKr
        while not failed && i < n do
            let b = int bytes.[i]
            if b < 0x80 then
                sb.Append(char b) |> ignore
                i <- i + 1
            elif b = 0x80 || b = 0xFF then
                error ()
                i <- i + 1
            elif i + 1 >= n then truncated i
            else
                let b2 = int bytes.[i + 1]
                let pointer = if b2 >= 0x41 && b2 <= 0xFE then (b - 0x81) * 190 + b2 - 0x41 else -1
                let cp = at table pointer
                if cp <> 0 then
                    append sb cp
                    i <- i + 2
                else
                    error ()
                    i <- i + (if b2 < 0x80 then 1 else 2)
    elif name = "Shift_JIS" then
        let table = EncodingIndexes.jis0208
        while not failed && i < n do
            let b = int bytes.[i]
            if b <= 0x80 then
                sb.Append(char b) |> ignore
                i <- i + 1
            elif b >= 0xA1 && b <= 0xDF then
                sb.Append(char (0xFF61 - 0xA1 + b)) |> ignore
                i <- i + 1
            elif (b >= 0x81 && b <= 0x9F) || (b >= 0xE0 && b <= 0xFC) then
                if i + 1 >= n then truncated i
                else
                    let b2 = int bytes.[i + 1]
                    let offset = if b2 < 0x7F then 0x40 else 0x41
                    let leadOffset = if b < 0xA0 then 0x81 else 0xC1
                    let pointer =
                        if (b2 >= 0x40 && b2 <= 0x7E) || (b2 >= 0x80 && b2 <= 0xFC) then (b - leadOffset) * 188 + b2 - offset else -1
                    if pointer >= 8836 && pointer <= 10715 then
                        sb.Append(char (0xE000 - 8836 + pointer)) |> ignore
                        i <- i + 2
                    else
                        let cp = at table pointer
                        if cp <> 0 then
                            append sb cp
                            i <- i + 2
                        else
                            error ()
                            i <- i + (if b2 < 0x80 then 1 else 2)
            else
                error ()
                i <- i + 1
    elif name = "EUC-JP" then
        while not failed && i < n do
            let b = int bytes.[i]
            if b < 0x80 then
                sb.Append(char b) |> ignore
                i <- i + 1
            elif b = 0x8E then
                if i + 1 >= n then truncated i
                else
                    let b2 = int bytes.[i + 1]
                    if b2 >= 0xA1 && b2 <= 0xDF then
                        sb.Append(char (0xFF61 - 0xA1 + b2)) |> ignore
                        i <- i + 2
                    else
                        error ()
                        i <- i + (if b2 < 0x80 then 1 else 2)
            elif b = 0x8F then
                if i + 1 >= n then truncated i
                else
                    let b2 = int bytes.[i + 1]
                    if b2 >= 0xA1 && b2 <= 0xFE then
                        if i + 2 >= n then truncated i
                        else
                            let b3 = int bytes.[i + 2]
                            if b3 >= 0xA1 && b3 <= 0xFE then
                                let cp = at EncodingIndexes.jis0212 ((b2 - 0xA1) * 94 + b3 - 0xA1)
                                if cp <> 0 then append sb cp else error ()
                                i <- i + 3
                            else
                                error ()
                                i <- i + (if b3 < 0x80 then 2 else 3)
                    else
                        error ()
                        i <- i + (if b2 < 0x80 then 1 else 2)
            elif b >= 0xA1 && b <= 0xFE then
                if i + 1 >= n then truncated i
                else
                    let b2 = int bytes.[i + 1]
                    if b2 >= 0xA1 && b2 <= 0xFE then
                        let cp = at EncodingIndexes.jis0208 ((b - 0xA1) * 94 + b2 - 0xA1)
                        if cp <> 0 then append sb cp else error ()
                        i <- i + 2
                    else
                        error ()
                        i <- i + (if b2 < 0x80 then 1 else 2)
            else
                error ()
                i <- i + 1
    elif name = "ISO-2022-JP" then
        // Modes (Encoding §12.2.1): 0 ASCII, 1 Roman, 2 katakana, 3 JIS X 0208 (lead / trail
        // byte pairs). An escape sequence or pair a chunk ends in waits for the next one.
        while not failed && i < n do
            let b = int bytes.[i]
            if b = 0x1B then
                if i + 1 >= n then truncated i
                else
                    let b2 = int bytes.[i + 1]
                    if b2 <> 0x24 && b2 <> 0x28 then
                        state.IsoOutput <- false
                        error ()
                        i <- i + 1
                    elif i + 2 >= n then truncated i
                    else
                        let b3 = int bytes.[i + 2]
                        let next =
                            if b2 = 0x28 && b3 = 0x42 then 0
                            elif b2 = 0x28 && b3 = 0x4A then 1
                            elif b2 = 0x28 && b3 = 0x49 then 2
                            elif b2 = 0x24 && (b3 = 0x40 || b3 = 0x42) then 3
                            else -1
                        if next >= 0 then
                            i <- i + 3
                            state.IsoState <- next
                            let wasOutput = state.IsoOutput
                            state.IsoOutput <- true
                            // Two escape sequences with nothing between them are an error.
                            if wasOutput then error ()
                        else
                            state.IsoOutput <- false
                            error ()
                            i <- i + 1
            elif state.IsoState = 3 then
                state.IsoOutput <- false
                if b >= 0x21 && b <= 0x7E then
                    if i + 1 >= n then truncated i
                    else
                        let b2 = int bytes.[i + 1]
                        if b2 = 0x1B then
                            error ()
                            i <- i + 1
                        elif b2 >= 0x21 && b2 <= 0x7E then
                            let cp = at EncodingIndexes.jis0208 ((b - 0x21) * 94 + b2 - 0x21)
                            if cp <> 0 then append sb cp else error ()
                            i <- i + 2
                        else
                            error ()
                            i <- i + 2
                else
                    error ()
                    i <- i + 1
            elif state.IsoState = 2 then
                state.IsoOutput <- false
                if b >= 0x21 && b <= 0x5F then sb.Append(char (0xFF61 - 0x21 + b)) |> ignore else error ()
                i <- i + 1
            else
                state.IsoOutput <- false
                if b = 0x0E || b = 0x0F || b >= 0x80 then error ()
                elif state.IsoState = 1 && b = 0x5C then sb.Append('\u00A5') |> ignore
                elif state.IsoState = 1 && b = 0x7E then sb.Append('\u203E') |> ignore
                else sb.Append(char b) |> ignore
                i <- i + 1
    else
        // A single-byte encoding.
        let table = EncodingIndexes.singleByte name
        for k in 0 .. n - 1 do
            let b = int bytes.[k]
            if b < 0x80 then sb.Append(char b) |> ignore
            else
                let cp = if table.Length = 128 then int table.[b - 0x80] else 0
                if cp <> 0 then sb.Append(char cp) |> ignore else error ()
        i <- n
    if flush then
        state.IsoState <- 0
        state.IsoOutput <- false
    if failed then
        state.Pending <- [||]
        None
    else Some (sb.ToString())

/// Decode (Encoding §6 "decode", what FileReader.readAsText does): a byte order mark picks
/// UTF-8, UTF-16BE or UTF-16LE and is not part of the text; otherwise `name` (a canonical
/// name) decodes. Errors become U+FFFD.
let decode (name: string) (bytes: byte[]) : string =
    let n = bytes.Length
    let encoding, start =
        if n >= 3 && int bytes.[0] = 0xEF && int bytes.[1] = 0xBB && int bytes.[2] = 0xBF then "UTF-8", 3
        elif n >= 2 && int bytes.[0] = 0xFE && int bytes.[1] = 0xFF then "UTF-16BE", 2
        elif n >= 2 && int bytes.[0] = 0xFF && int bytes.[1] = 0xFE then "UTF-16LE", 2
        else name, 0
    let input = if start = 0 then bytes else Array.sub bytes start (n - start)
    match decodeChunk (newDecoder encoding false true) input true with
    | Some text -> text
    | None -> ""
