/// The URL Standard (https://url.spec.whatwg.org/): URL records, the basic URL parser with its
/// state overrides, the URL serializer and origin, hosts (domains through UTS #46 ToASCII, IPv4,
/// IPv6, opaque hosts), percent-encoding and application/x-www-form-urlencoded.
///
/// Plain F#, no BCL text services: the VM's URL binding (engine/dom/URL.fs) and the .NET page
/// (app/src/BrowserDomBridge.fs) share it. Not done: NFC normalization of mapped domains, and
/// the CheckBidi / CheckJoiners rules of UTS #46.
module Browser.WhatwgUrl

open System.Text

type Host =
    | Domain of string
    | IPv4 of int64
    /// Eight 16-bit pieces.
    | IPv6 of int[]
    | Opaque of string
    | EmptyHost

/// A URL record. `OpaquePath` is Some for a URL with an opaque path (then `Path` is unused).
type UrlRecord = {
    mutable Scheme: string
    mutable Username: string
    mutable Password: string
    mutable Host: Host option
    mutable Port: int option
    mutable Path: string list
    mutable OpaquePath: string option
    mutable Query: string option
    mutable Fragment: string option
}

let copy (url: UrlRecord) : UrlRecord = { url with Scheme = url.Scheme }

/// The parser states a setter starts in (URL Standard "state override").
type State =
    | SchemeStart | Scheme | NoScheme | SpecialRelativeOrAuthority | PathOrAuthority | Relative
    | RelativeSlash | SpecialAuthoritySlashes | SpecialAuthorityIgnoreSlashes | Authority
    | HostState | Hostname | Port | File | FileSlash | FileHost | PathStart | Path | OpaquePath
    | QueryState | Fragment

// ---- code points and UTF-8 ------------------------------------------------------------------

let private eof = -1

/// The code points of a JavaScript string; a lone surrogate becomes U+FFFD.
let codePoints (s: string) : int[] =
    let out = ResizeArray<int>(s.Length)
    let mutable i = 0
    while i < s.Length do
        let c = int s.[i]
        if c >= 0xD800 && c <= 0xDBFF && i + 1 < s.Length && int s.[i + 1] >= 0xDC00 && int s.[i + 1] <= 0xDFFF then
            out.Add(0x10000 + ((c - 0xD800) <<< 10) + (int s.[i + 1] - 0xDC00))
            i <- i + 2
        else
            out.Add(if c >= 0xD800 && c <= 0xDFFF then 0xFFFD else c)
            i <- i + 1
    out.ToArray()

let appendCodePoint (sb: StringBuilder) (cp: int) =
    if cp < 0x10000 then sb.Append(char cp) |> ignore
    else
        let v = cp - 0x10000
        sb.Append(char (0xD800 + (v >>> 10))) |> ignore
        sb.Append(char (0xDC00 + (v &&& 0x3FF))) |> ignore

let ofCodePoints (cps: int[]) (start: int) (count: int) =
    let sb = StringBuilder()
    for i in start .. start + count - 1 do appendCodePoint sb cps.[i]
    sb.ToString()

/// A JavaScript string with every lone surrogate replaced by U+FFFD (WebIDL USVString).
let toScalarValues (s: string) =
    let mutable lone = false
    let mutable i = 0
    while not lone && i < s.Length do
        let c = int s.[i]
        if c >= 0xD800 && c <= 0xDBFF then
            if i + 1 < s.Length && int s.[i + 1] >= 0xDC00 && int s.[i + 1] <= 0xDFFF then i <- i + 2
            else lone <- true
        elif c >= 0xDC00 && c <= 0xDFFF then lone <- true
        else i <- i + 1
    if lone then (let cps = codePoints s in ofCodePoints cps 0 cps.Length) else s

let private utf8Bytes (cp: int) (add: int -> unit) =
    if cp < 0x80 then add cp
    elif cp < 0x800 then
        add (0xC0 ||| (cp >>> 6)); add (0x80 ||| (cp &&& 0x3F))
    elif cp < 0x10000 then
        add (0xE0 ||| (cp >>> 12)); add (0x80 ||| ((cp >>> 6) &&& 0x3F)); add (0x80 ||| (cp &&& 0x3F))
    else
        add (0xF0 ||| (cp >>> 18)); add (0x80 ||| ((cp >>> 12) &&& 0x3F))
        add (0x80 ||| ((cp >>> 6) &&& 0x3F)); add (0x80 ||| (cp &&& 0x3F))

let private utf8Encode (s: string) : int[] =
    let out = ResizeArray<int>(s.Length)
    for cp in codePoints s do utf8Bytes cp (fun b -> out.Add b)
    out.ToArray()

/// UTF-8 decode without BOM (Encoding Standard), with replacement.
let private utf8Decode (bytes: int[]) : string =
    let sb = StringBuilder()
    let n = bytes.Length
    let mutable i = 0
    while i < n do
        let b = bytes.[i]
        if b < 0x80 then
            sb.Append(char b) |> ignore
            i <- i + 1
        else
            let need, lower, upper, init =
                if b >= 0xC2 && b <= 0xDF then 1, 0x80, 0xBF, b &&& 0x1F
                elif b >= 0xE0 && b <= 0xEF then
                    2, (if b = 0xE0 then 0xA0 else 0x80), (if b = 0xED then 0x9F else 0xBF), b &&& 0x0F
                elif b >= 0xF0 && b <= 0xF4 then
                    3, (if b = 0xF0 then 0x90 else 0x80), (if b = 0xF4 then 0x8F else 0xBF), b &&& 0x07
                else 0, 0, 0, 0
            if need = 0 then
                appendCodePoint sb 0xFFFD
                i <- i + 1
            else
                let mutable cp = init
                let mutable j = 1
                let mutable ok = true
                while ok && j <= need do
                    if i + j < n then
                        let c = bytes.[i + j]
                        let lo = if j = 1 then lower else 0x80
                        let hi = if j = 1 then upper else 0xBF
                        if c >= lo && c <= hi then
                            cp <- (cp <<< 6) ||| (c &&& 0x3F)
                            j <- j + 1
                        else ok <- false
                    else ok <- false
                if ok then
                    appendCodePoint sb cp
                    i <- i + need + 1
                else
                    appendCodePoint sb 0xFFFD
                    i <- i + j
    sb.ToString()

// ---- percent-encoding -------------------------------------------------------------------------

let isC0Control c = c >= 0 && c <= 0x1F
let inC0ControlSet c = c < 0x20 || c > 0x7E
let inFragmentSet c = inC0ControlSet c || c = 0x20 || c = 0x22 || c = 0x3C || c = 0x3E || c = 0x60
let inQuerySet c = inC0ControlSet c || c = 0x20 || c = 0x22 || c = 0x23 || c = 0x3C || c = 0x3E
let inSpecialQuerySet c = inQuerySet c || c = 0x27
let inPathSet c = inQuerySet c || c = 0x3F || c = 0x5E || c = 0x60 || c = 0x7B || c = 0x7D
let inUserinfoSet c =
    inPathSet c || c = 0x2F || c = 0x3A || c = 0x3B || c = 0x3D || c = 0x40 || (c >= 0x5B && c <= 0x5D) || c = 0x7C
let inComponentSet c = inUserinfoSet c || (c >= 0x24 && c <= 0x26) || c = 0x2B || c = 0x2C
let inFormSet c = inComponentSet c || c = 0x21 || (c >= 0x27 && c <= 0x29) || c = 0x7E

let private hexDigit (n: int) = "0123456789ABCDEF".[n]

let private appendPercentByte (sb: StringBuilder) (b: int) =
    sb.Append('%').Append(hexDigit (b >>> 4)).Append(hexDigit (b &&& 15)) |> ignore

/// UTF-8 percent-encode a code point with an encode set.
let percentEncodeCodePoint (sb: StringBuilder) (inSet: int -> bool) (cp: int) =
    if inSet cp then utf8Bytes cp (appendPercentByte sb) else appendCodePoint sb cp

let percentEncodeString (inSet: int -> bool) (s: string) =
    let sb = StringBuilder()
    for cp in codePoints s do percentEncodeCodePoint sb inSet cp
    sb.ToString()

let private hexValue (c: int) =
    if c >= 0x30 && c <= 0x39 then c - 0x30
    elif c >= 0x41 && c <= 0x46 then c - 0x37
    elif c >= 0x61 && c <= 0x66 then c - 0x57
    else -1

/// Percent-decode a byte sequence.
let private percentDecodeBytes (bytes: int[]) : int[] =
    let out = ResizeArray<int>(bytes.Length)
    let mutable i = 0
    while i < bytes.Length do
        let b = bytes.[i]
        if b = 0x25 && i + 2 < bytes.Length && hexValue bytes.[i + 1] >= 0 && hexValue bytes.[i + 2] >= 0 then
            out.Add(hexValue bytes.[i + 1] * 16 + hexValue bytes.[i + 2])
            i <- i + 3
        else
            out.Add b
            i <- i + 1
    out.ToArray()

/// Percent-decode a string (as UTF-8) and UTF-8 decode the result without BOM.
let percentDecode (s: string) = utf8Decode (percentDecodeBytes (utf8Encode s))

// ---- application/x-www-form-urlencoded -----------------------------------------------------------

let parseUrlencoded (input: string) : (string * string) list =
    let pairs = ResizeArray<string * string>()
    for sequence in input.Split('&') do
        if sequence <> "" then
            let eq = sequence.IndexOf '='
            let name, value = if eq >= 0 then sequence.Substring(0, eq), sequence.Substring(eq + 1) else sequence, ""
            let decode (s: string) = percentDecode (s.Replace("+", " "))
            pairs.Add((decode name, decode value))
    List.ofSeq pairs

let private formEncode (sb: StringBuilder) (s: string) =
    for cp in codePoints s do
        if cp = 0x20 then sb.Append('+') |> ignore else percentEncodeCodePoint sb inFormSet cp

let serializeUrlencoded (pairs: (string * string) list) =
    let sb = StringBuilder()
    let mutable first = true
    for name, value in pairs do
        if not first then sb.Append('&') |> ignore
        first <- false
        formEncode sb name
        sb.Append('=') |> ignore
        formEncode sb value
    sb.ToString()

// ---- schemes ------------------------------------------------------------------------------------

let isSpecialScheme (scheme: string) =
    match scheme with
    | "ftp" | "file" | "http" | "https" | "ws" | "wss" -> true
    | _ -> false

let defaultPort (scheme: string) : int option =
    match scheme with
    | "ftp" -> Some 21
    | "http" | "ws" -> Some 80
    | "https" | "wss" -> Some 443
    | _ -> None

let isSpecial (url: UrlRecord) = isSpecialScheme url.Scheme
let includesCredentials (url: UrlRecord) = url.Username <> "" || url.Password <> ""
let cannotHaveUsernamePasswordPort (url: UrlRecord) =
    match url.Host with
    | None | Some EmptyHost -> true
    | _ -> url.Scheme = "file"

let private isAsciiAlpha c = (c >= 0x41 && c <= 0x5A) || (c >= 0x61 && c <= 0x7A)
let private isAsciiDigit c = c >= 0x30 && c <= 0x39
let private isAsciiHexDigit c = hexValue c >= 0
let private asciiLower c = if c >= 0x41 && c <= 0x5A then c + 0x20 else c

// ---- punycode (RFC 3492) and UTS #46 ToASCII --------------------------------------------------------

let private pBase = 36
let private pTMin = 1
let private pTMax = 26
let private pSkew = 38
let private pDamp = 700
let private pInitialBias = 72
let private pInitialN = 128
let private maxInt = 0x7FFFFFFFL

let private adapt (delta: int64) (numPoints: int) (firstTime: bool) =
    let mutable d = if firstTime then delta / int64 pDamp else delta / 2L
    d <- d + d / int64 numPoints
    let mutable k = 0
    while d > int64 (((pBase - pTMin) * pTMax) / 2) do
        d <- d / int64 (pBase - pTMin)
        k <- k + pBase
    k + int ((int64 (pBase - pTMin + 1) * d) / (d + int64 pSkew))

let private digitValue (c: int) =
    if c >= 0x30 && c <= 0x39 then c - 22
    elif c >= 0x41 && c <= 0x5A then c - 0x41
    elif c >= 0x61 && c <= 0x7A then c - 0x61
    else -1

let private digitChar (d: int) = if d < 26 then 0x61 + d else 0x30 + d - 26

/// Punycode-decodes the part of a label after "xn--"; None on failure.
let punycodeDecode (input: string) : int[] option =
    let output = ResizeArray<int>()
    let mutable basicEnd = -1
    for i in 0 .. input.Length - 1 do
        if input.[i] = '-' then basicEnd <- i
    let mutable failed = false
    if basicEnd > 0 then
        for i in 0 .. basicEnd - 1 do
            let c = int input.[i]
            if c >= 0x80 then failed <- true
            output.Add c
    let mutable n = int64 pInitialN
    let mutable i = 0L
    let mutable bias = pInitialBias
    let mutable pos = if basicEnd > 0 then basicEnd + 1 else 0
    while not failed && pos < input.Length do
        let oldi = i
        let mutable w = 1L
        let mutable k = pBase
        let mutable fin = false
        while not failed && not fin do
            if pos >= input.Length then failed <- true
            else
                let digit = digitValue (int input.[pos])
                pos <- pos + 1
                if digit < 0 then failed <- true
                else
                    i <- i + int64 digit * w
                    if i > maxInt then failed <- true
                    else
                        let t = if k <= bias then pTMin elif k >= bias + pTMax then pTMax else k - bias
                        if digit < t then fin <- true
                        else
                            w <- w * int64 (pBase - t)
                            if w > maxInt then failed <- true
                            k <- k + pBase
        if not failed then
            let count = output.Count + 1
            bias <- adapt (i - oldi) count (oldi = 0L)
            n <- n + i / int64 count
            if n > 0x10FFFFL || (n >= 0xD800L && n <= 0xDFFFL) then failed <- true
            else
                i <- i % int64 count
                output.Insert(int i, int n)
                i <- i + 1L
    if failed then None else Some (output.ToArray())

/// Punycode-encodes a label's code points (without the "xn--" prefix).
let punycodeEncode (input: int[]) : string option =
    let sb = StringBuilder()
    let mutable basic = 0
    for c in input do
        if c < 0x80 then
            sb.Append(char c) |> ignore
            basic <- basic + 1
    let mutable h = basic
    if basic > 0 then sb.Append('-') |> ignore
    let mutable n = int64 pInitialN
    let mutable delta = 0L
    let mutable bias = pInitialBias
    let mutable failed = false
    while not failed && h < input.Length do
        let mutable m = 0x7FFFFFFFL
        for c in input do
            if int64 c >= n && int64 c < m then m <- int64 c
        delta <- delta + (m - n) * int64 (h + 1)
        if delta > maxInt then failed <- true
        n <- m
        for c in input do
            if not failed then
                if int64 c < n then
                    delta <- delta + 1L
                    if delta > maxInt then failed <- true
                if int64 c = n then
                    let mutable q = delta
                    let mutable k = pBase
                    let mutable fin = false
                    while not fin do
                        let t = if k <= bias then pTMin elif k >= bias + pTMax then pTMax else k - bias
                        if q < int64 t then fin <- true
                        else
                            let d = t + int ((q - int64 t) % int64 (pBase - t))
                            sb.Append(char (digitChar d)) |> ignore
                            q <- (q - int64 t) / int64 (pBase - t)
                            k <- k + pBase
                    sb.Append(char (digitChar (int q))) |> ignore
                    bias <- adapt delta (h + 1) (h = basic)
                    delta <- 0L
                    h <- h + 1
        delta <- delta + 1L
        n <- n + 1L
    if failed then None else Some (sb.ToString())

// The UTS #46 mapping table (engine/UrlIdnaTable.fs), parsed on first use.
let mutable private tableStarts: int[] = [||]
let mutable private tableEnds: int[] = [||]
let mutable private tableKinds: char[] = [||]
let mutable private tableData: int[][] = [||]

let private parseHex (s: string) =
    let mutable v = 0
    let mutable neg = false
    for ch in s do
        if ch = '-' then neg <- true else v <- v * 16 + hexValue (int ch)
    if neg then -v else v

let private ensureTable () =
    if tableStarts.Length = 0 then
        let rows = Browser.UrlIdnaTable.rows.Split(';')
        let starts = Array.zeroCreate rows.Length
        let ends = Array.zeroCreate rows.Length
        let kinds = Array.zeroCreate rows.Length
        let data: int[][] = Array.zeroCreate rows.Length
        for r in 0 .. rows.Length - 1 do
            let fields = rows.[r].Split(',')
            starts.[r] <- parseHex fields.[0]
            ends.[r] <- parseHex fields.[1]
            kinds.[r] <- fields.[2].[0]
            data.[r] <-
                if fields.Length > 3 then fields.[3].Split(' ') |> Array.map parseHex
                else [||]
        tableEnds <- ends
        tableKinds <- kinds
        tableData <- data
        tableStarts <- starts

// NFC and bidi classes (the other tables of engine/UrlIdnaTable.fs), parsed on first use.
let mutable private cccStarts: int[] = [||]
let mutable private cccEnds: int[] = [||]
let mutable private cccValues: int[] = [||]
let mutable private decompositionMap: System.Collections.Generic.Dictionary<int, int[]> = null
let mutable private compositeMap: System.Collections.Generic.Dictionary<int64, int> = null
let mutable private bidiStarts: int[] = [||]
let mutable private bidiEnds: int[] = [||]
let mutable private bidiValues: string[] = [||]
let mutable private markStarts: int[] = [||]
let mutable private markEnds: int[] = [||]
let mutable private joinStarts: int[] = [||]
let mutable private joinEnds: int[] = [||]
let mutable private joinValues: string[] = [||]

let private ensureUnicodeTables () =
    if isNull decompositionMap then
        let triples (text: string) =
            let rows = text.Split(';')
            let a = Array.zeroCreate rows.Length
            let b = Array.zeroCreate rows.Length
            let c: string[] = Array.zeroCreate rows.Length
            for r in 0 .. rows.Length - 1 do
                let f = rows.[r].Split(',')
                a.[r] <- parseHex f.[0]
                b.[r] <- parseHex f.[1]
                c.[r] <- f.[2]
            a, b, c
        let s, e, v = triples Browser.UrlIdnaTable.combiningClasses
        cccStarts <- s
        cccEnds <- e
        cccValues <- v |> Array.map parseHex
        let s, e, v = triples Browser.UrlIdnaTable.bidiClasses
        bidiStarts <- s
        bidiEnds <- e
        bidiValues <- v
        let s, e, _ = triples Browser.UrlIdnaTable.marks
        markStarts <- s
        markEnds <- e
        let s, e, v = triples Browser.UrlIdnaTable.joiningTypes
        joinStarts <- s
        joinEnds <- e
        joinValues <- v
        let composites = System.Collections.Generic.Dictionary<int64, int>()
        for row in Browser.UrlIdnaTable.composites.Split(';') do
            let f = row.Split(',')
            composites.[(int64 (parseHex f.[0]) <<< 21) ||| int64 (parseHex f.[1])] <- parseHex f.[2]
        compositeMap <- composites
        let decompositions = System.Collections.Generic.Dictionary<int, int[]>()
        for row in Browser.UrlIdnaTable.decompositions.Split(';') do
            let f = row.Split(',')
            decompositions.[parseHex f.[0]] <- f.[1].Split(' ') |> Array.map parseHex
        decompositionMap <- decompositions

let private rangeIndex (starts: int[]) (ends: int[]) (cp: int) =
    let mutable lo = 0
    let mutable hi = starts.Length - 1
    let mutable found = -1
    while found < 0 && lo <= hi do
        let mid = (lo + hi) / 2
        if cp < starts.[mid] then hi <- mid - 1
        elif cp > ends.[mid] then lo <- mid + 1
        else found <- mid
    found

let private combiningClass (cp: int) =
    if cp < 0x300 then 0
    else
        let i = rangeIndex cccStarts cccEnds cp
        if i < 0 then 0 else cccValues.[i]

let private bidiClass (cp: int) =
    let i = rangeIndex bidiStarts bidiEnds cp
    if i < 0 then "L" else bidiValues.[i]

let private hangulS = 0xAC00
let private hangulL = 0x1100
let private hangulV = 0x1161
let private hangulT = 0x11A7
let private hangulTCount = 28
let private hangulNCount = 588
let private hangulSCount = 11172

let rec private decompose (cp: int) (add: int -> unit) =
    if cp >= hangulS && cp < hangulS + hangulSCount then
        let index = cp - hangulS
        add (hangulL + index / hangulNCount)
        add (hangulV + (index % hangulNCount) / hangulTCount)
        if index % hangulTCount <> 0 then add (hangulT + index % hangulTCount)
    else
        match decompositionMap.TryGetValue cp with
        | true, parts -> for p in parts do decompose p add
        | _ -> add cp

let private composePair (a: int) (b: int) =
    if a >= hangulL && a < hangulL + 19 && b >= hangulV && b < hangulV + 21 then
        hangulS + ((a - hangulL) * 21 + (b - hangulV)) * hangulTCount
    elif a >= hangulS && a < hangulS + hangulSCount && (a - hangulS) % hangulTCount = 0 && b > hangulT && b < hangulT + hangulTCount then
        a + (b - hangulT)
    else
        match compositeMap.TryGetValue(((int64 a) <<< 21) ||| int64 b) with
        | true, c -> c
        | _ -> -1

/// Unicode Normalization Form C.
let nfc (input: int[]) : int[] =
    ensureUnicodeTables ()
    if input |> Array.forall (fun c -> c < 0x300) then input
    else
        let d = ResizeArray<int>()
        for cp in input do decompose cp (fun c -> d.Add c)
        // Canonical ordering: a stable sort of each run of non-starters by combining class.
        let mutable i = 1
        while i < d.Count do
            let cc = combiningClass d.[i]
            if cc <> 0 && i > 0 && combiningClass d.[i - 1] > cc then
                let t = d.[i]
                d.[i] <- d.[i - 1]
                d.[i - 1] <- t
                i <- max 1 (i - 1)
            else i <- i + 1
        if d.Count = 0 then [||]
        else
            let result = ResizeArray<int>()
            let mutable starterPos = 0
            let mutable starter = d.[0]
            let mutable lastClass = combiningClass starter
            if lastClass <> 0 then lastClass <- 256
            result.Add starter
            for k in 1 .. d.Count - 1 do
                let ch = d.[k]
                let chClass = combiningClass ch
                let composite = composePair starter ch
                if composite >= 0 && (lastClass < chClass || lastClass = 0) then
                    result.[starterPos] <- composite
                    starter <- composite
                else
                    if chClass = 0 then
                        starterPos <- result.Count
                        starter <- ch
                    lastClass <- chClass
                    result.Add ch
            result.ToArray()

/// RFC 5893 bidi rule for one label of a bidi domain name.
let private bidiLabelOk (label: int[]) =
    if label.Length = 0 then true
    else
        let classes = label |> Array.map bidiClass
        let first = classes.[0]
        let mutable last = classes.Length - 1
        while last > 0 && classes.[last] = "NSM" do last <- last - 1
        let endClass = classes.[last]
        if first = "R" || first = "AL" then
            let allowed c =
                match c with
                | "R" | "AL" | "AN" | "EN" | "ES" | "CS" | "ET" | "ON" | "BN" | "NSM" -> true
                | _ -> false
            Array.forall allowed classes
            && (endClass = "R" || endClass = "AL" || endClass = "EN" || endClass = "AN")
            && not (Array.exists (fun c -> c = "EN") classes && Array.exists (fun c -> c = "AN") classes)
        elif first = "L" then
            let allowed c =
                match c with
                | "L" | "EN" | "ES" | "CS" | "ET" | "ON" | "BN" | "NSM" -> true
                | _ -> false
            Array.forall allowed classes && (endClass = "L" || endClass = "EN")
        else false

/// UTS #46 validity criterion 5: a label must not begin with a combining mark.
let private beginsWithMark (label: int[]) =
    label.Length > 0 && label.[0] >= 0x300 && rangeIndex markStarts markEnds label.[0] >= 0

let private joiningType (cp: int) =
    let i = rangeIndex joinStarts joinEnds cp
    if i < 0 then "U" else joinValues.[i]

/// CheckJoiners (RFC 5892 appendix A.1 and A.2): ZERO WIDTH JOINER only after a virama; ZERO
/// WIDTH NON-JOINER after a virama or between a left- (or dual-) joining and a right- (or dual-)
/// joining code point, with only transparent ones between.
let private joinersOk (label: int[]) =
    let mutable ok = true
    for i in 0 .. label.Length - 1 do
        let c = label.[i]
        if c = 0x200C || c = 0x200D then
            let afterVirama = i > 0 && combiningClass label.[i - 1] = 9
            if not afterVirama then
                if c = 0x200D then ok <- false
                else
                    let mutable j = i - 1
                    while j >= 0 && joiningType label.[j] = "T" do j <- j - 1
                    let mutable k = i + 1
                    while k < label.Length && joiningType label.[k] = "T" do k <- k + 1
                    let before = j >= 0 && (let t = joiningType label.[j] in t = "L" || t = "D")
                    let after = k < label.Length && (let t = joiningType label.[k] in t = "R" || t = "D")
                    if not (before && after) then ok <- false
    ok

let private lookupRow (cp: int) =
    let mutable lo = 0
    let mutable hi = tableStarts.Length - 1
    let mutable found = -1
    while found < 0 && lo <= hi do
        let mid = (lo + hi) / 2
        if cp < tableStarts.[mid] then hi <- mid - 1
        elif cp > tableEnds.[mid] then lo <- mid + 1
        else found <- mid
    found

/// The UTS #46 status of a code point: 'v' valid, 'x' disallowed, 'i' ignored, 'm' mapped.
let private statusOf (cp: int) =
    let row = lookupRow cp
    if row < 0 then 'x'
    else
        match tableKinds.[row] with
        | 'd' -> 'm'
        | k -> k

let private mapCodePoint (cp: int) (add: int -> unit) (error: unit -> unit) =
    let row = lookupRow cp
    if row < 0 then (error (); add cp)
    else
        match tableKinds.[row] with
        | 'v' -> add cp
        | 'i' -> ()
        | 'd' -> add (cp + tableData.[row].[0])
        | 'm' -> for c in tableData.[row] do add c
        | _ -> error (); add cp

let private isAsciiString (cps: int[]) = cps |> Array.forall (fun c -> c < 0x80)

let private startsWithXn (label: string) =
    label.Length >= 4 && (label.[0] = 'x' || label.[0] = 'X') && (label.[1] = 'n' || label.[1] = 'N')
    && label.[2] = '-' && label.[3] = '-'

/// UTS #46 ToASCII with CheckHyphens false, Transitional_Processing false, UseSTD3ASCIIRules and
/// VerifyDnsLength false; None when an error was recorded.
let private uts46ToAscii (domain: string) : string option =
    ensureTable ()
    let mappedRaw = ResizeArray<int>()
    let mutable error = false
    for cp in codePoints domain do mapCodePoint cp (fun c -> mappedRaw.Add c) (fun () -> error <- true)
    let mapped = nfc (mappedRaw.ToArray())
    // Labels.
    let labels = ResizeArray<int[]>()
    let current = ResizeArray<int>()
    for c in mapped do
        if c = 0x2E then
            labels.Add(current.ToArray())
            current.Clear()
        else current.Add c
    labels.Add(current.ToArray())
    // The labels as Unicode, for CheckBidi.
    let unicodeLabels = ResizeArray<int[]>()
    let out = StringBuilder()
    for li in 0 .. labels.Count - 1 do
        if li > 0 then out.Append('.') |> ignore
        let label = labels.[li]
        let text = ofCodePoints label 0 label.Length
        if startsWithXn text then
            if not (isAsciiString label) then error <- true
            match punycodeDecode (text.Substring 4) with
            | None -> error <- true
            | Some decoded ->
                if decoded.Length = 0 || isAsciiString decoded then error <- true
                for c in decoded do
                    if statusOf c <> 'v' || c = 0x2E then error <- true
                if nfc decoded <> decoded || not (joinersOk decoded) || beginsWithMark decoded then error <- true
                unicodeLabels.Add decoded
            out.Append(text.ToLowerInvariant()) |> ignore
        else
            unicodeLabels.Add label
            for c in label do
                if statusOf c <> 'v' then error <- true
            if not (joinersOk label) || beginsWithMark label then error <- true
            if isAsciiString label then out.Append(text) |> ignore
            else
                match punycodeEncode label with
                | Some encoded -> out.Append("xn--").Append(encoded) |> ignore
                | None -> error <- true
    // CheckBidi: in a bidi domain name (some label has an R, AL or AN code point), every label
    // satisfies the bidi rule.
    let isBidiDomain =
        unicodeLabels |> Seq.exists (fun l -> l |> Array.exists (fun c -> c >= 0x80 && (let b = bidiClass c in b = "R" || b = "AL" || b = "AN")))
    if isBidiDomain && not (unicodeLabels |> Seq.forall bidiLabelOk) then error <- true
    if error then None else Some (out.ToString())

let private isForbiddenHostCodePoint c =
    c = 0x00 || c = 0x09 || c = 0x0A || c = 0x0D || c = 0x20 || c = 0x23 || c = 0x2F || c = 0x3A
    || c = 0x3C || c = 0x3E || c = 0x3F || c = 0x40 || c = 0x5B || c = 0x5C || c = 0x5D || c = 0x5E || c = 0x7C

let private isForbiddenDomainCodePoint c =
    isForbiddenHostCodePoint c || isC0Control c || c = 0x25 || c = 0x7F

/// URL Standard "domain to ASCII" with beStrict false.
let domainToAscii (domain: string) : string option =
    let cps = codePoints domain
    // An ASCII domain is only lowercased (no label is checked, not even an "xn--" one: WPT
    // "Domain is ASCII, but a label is invalid IDNA").
    let fast = isAsciiString cps
    let result =
        if fast then
            let sb = StringBuilder()
            for c in cps do appendCodePoint sb (asciiLower c)
            Some (sb.ToString())
        else uts46ToAscii domain
    match result with
    | Some r when r <> "" && not (codePoints r |> Array.exists isForbiddenDomainCodePoint) -> Some r
    | _ -> None

// ---- hosts ---------------------------------------------------------------------------------------

/// IPv4 number parser: the value, or -1 on failure (values past 2^40 are kept as 2^40).
let private parseIPv4Number (input: string) : int64 =
    if input = "" then -1L
    else
        let mutable s = input
        let mutable radix = 10L
        if s.Length >= 2 && s.[0] = '0' && (s.[1] = 'x' || s.[1] = 'X') then
            s <- s.Substring 2
            radix <- 16L
        elif s.Length >= 2 && s.[0] = '0' then
            s <- s.Substring 1
            radix <- 8L
        if s = "" then 0L
        else
            let mutable value = 0L
            let mutable ok = true
            for ch in s do
                let d =
                    if radix = 16L then int64 (hexValue (int ch))
                    elif ch >= '0' && ch <= '9' then int64 (int ch - 0x30)
                    else -1L
                if d < 0L || d >= radix then ok <- false
                elif value < 0x10000000000L then value <- value * radix + d
            if ok then min value 0x10000000000L else -1L

let private endsInANumber (input: string) =
    let parts = input.Split('.')
    let count = if parts.[parts.Length - 1] = "" then parts.Length - 1 else parts.Length
    if count = 0 then false
    else
        let last = parts.[count - 1]
        let mutable digits = last <> ""
        for ch in last do
            if ch < '0' || ch > '9' then digits <- false
        digits || parseIPv4Number last >= 0L

let private parseIPv4 (input: string) : Host option =
    let all = input.Split('.')
    let parts = if all.[all.Length - 1] = "" && all.Length > 1 then Array.sub all 0 (all.Length - 1) else all
    if parts.Length > 4 then None
    else
        let numbers = parts |> Array.map parseIPv4Number
        if numbers |> Array.exists (fun n -> n < 0L) then None
        elif numbers |> Array.take (numbers.Length - 1) |> Array.exists (fun n -> n > 255L) then None
        else
            let last = numbers.[numbers.Length - 1]
            let mutable limit = 1L
            for _ in 1 .. 5 - numbers.Length do limit <- limit * 256L
            if last >= limit then None
            else
                let mutable ipv4 = last
                for counter in 0 .. numbers.Length - 2 do
                    let mutable factor = 1L
                    for _ in 1 .. 3 - counter do factor <- factor * 256L
                    ipv4 <- ipv4 + numbers.[counter] * factor
                Some (IPv4 ipv4)

let private parseIPv6 (input: int[]) : Host option =
    let address = Array.zeroCreate<int> 8
    let mutable pieceIndex = 0
    let mutable compress = -1
    let mutable pointer = 0
    let n = input.Length
    let at i = if i < n then input.[i] else eof
    let mutable failed = false
    if at pointer = 0x3A then
        if at (pointer + 1) <> 0x3A then failed <- true
        else
            pointer <- pointer + 2
            pieceIndex <- pieceIndex + 1
            compress <- pieceIndex
    let mutable stop = false
    while not failed && not stop && at pointer <> eof do
        if pieceIndex = 8 then failed <- true
        elif at pointer = 0x3A then
            if compress >= 0 then failed <- true
            else
                pointer <- pointer + 1
                pieceIndex <- pieceIndex + 1
                compress <- pieceIndex
        else
            let mutable value = 0
            let mutable length = 0
            while length < 4 && isAsciiHexDigit (at pointer) do
                value <- value * 16 + hexValue (at pointer)
                pointer <- pointer + 1
                length <- length + 1
            if at pointer = 0x2E then
                if length = 0 then failed <- true
                else
                    pointer <- pointer - length
                    if pieceIndex > 6 then failed <- true
                    else
                        let mutable numbersSeen = 0
                        while not failed && at pointer <> eof do
                            let mutable ipv4Piece = -1
                            if numbersSeen > 0 then
                                if at pointer = 0x2E && numbersSeen < 4 then pointer <- pointer + 1
                                else failed <- true
                            if not failed && not (isAsciiDigit (at pointer)) then failed <- true
                            while not failed && isAsciiDigit (at pointer) do
                                let number = at pointer - 0x30
                                if ipv4Piece = -1 then ipv4Piece <- number
                                elif ipv4Piece = 0 then failed <- true
                                else ipv4Piece <- ipv4Piece * 10 + number
                                if ipv4Piece > 255 then failed <- true
                                pointer <- pointer + 1
                            if not failed then
                                address.[pieceIndex] <- address.[pieceIndex] * 0x100 + ipv4Piece
                                numbersSeen <- numbersSeen + 1
                                if numbersSeen = 2 || numbersSeen = 4 then pieceIndex <- pieceIndex + 1
                        if not failed && numbersSeen <> 4 then failed <- true
                        stop <- true
            else
                if at pointer = 0x3A then
                    pointer <- pointer + 1
                    if at pointer = eof then failed <- true
                elif at pointer <> eof then failed <- true
                if not failed then
                    address.[pieceIndex] <- value
                    pieceIndex <- pieceIndex + 1
    if failed then None
    else
        if compress >= 0 then
            let mutable swaps = pieceIndex - compress
            pieceIndex <- 7
            while pieceIndex <> 0 && swaps > 0 do
                let t = address.[pieceIndex]
                address.[pieceIndex] <- address.[compress + swaps - 1]
                address.[compress + swaps - 1] <- t
                pieceIndex <- pieceIndex - 1
                swaps <- swaps - 1
            Some (IPv6 address)
        elif pieceIndex <> 8 then None
        else Some (IPv6 address)

let private parseOpaqueHost (input: int[]) : Host option =
    if input |> Array.exists isForbiddenHostCodePoint then None
    else
        let sb = StringBuilder()
        for c in input do percentEncodeCodePoint sb inC0ControlSet c
        // The empty string is the empty host.
        if sb.Length = 0 then Some EmptyHost else Some (Opaque (sb.ToString()))

/// The host parser.
let parseHost (input: int[]) (isOpaque: bool) : Host option =
    if input.Length > 0 && input.[0] = 0x5B then
        if input.[input.Length - 1] <> 0x5D then None
        else parseIPv6 (Array.sub input 1 (input.Length - 2))
    elif isOpaque then parseOpaqueHost input
    else
        let domain = percentDecode (ofCodePoints input 0 input.Length)
        match domainToAscii domain with
        | None -> None
        | Some ascii ->
            if endsInANumber ascii then parseIPv4 ascii else Some (Domain ascii)

let private hex4 (v: int) =
    let digits = "0123456789abcdef"
    let sb = StringBuilder()
    let mutable started = false
    for shift in [ 12; 8; 4; 0 ] do
        let d = (v >>> shift) &&& 15
        if d <> 0 || started || shift = 0 then
            started <- true
            sb.Append(digits.[d]) |> ignore
    sb.ToString()

let serializeHost (host: Host) =
    match host with
    | Domain d -> d
    | Opaque o -> o
    | EmptyHost -> ""
    | IPv4 v ->
        string ((v >>> 24) &&& 255L) + "." + string ((v >>> 16) &&& 255L) + "."
        + string ((v >>> 8) &&& 255L) + "." + string (v &&& 255L)
    | IPv6 address ->
        // The first longest run of two or more zero pieces is compressed.
        let mutable compress = -1
        let mutable best = 1
        let mutable i = 0
        while i < 8 do
            if address.[i] = 0 then
                let mutable j = i
                while j < 8 && address.[j] = 0 do j <- j + 1
                if j - i > best then
                    best <- j - i
                    compress <- i
                i <- j
            else i <- i + 1
        let sb = StringBuilder("[")
        let mutable ignore0 = false
        for p in 0 .. 7 do
            if ignore0 && address.[p] = 0 then ()
            else
                ignore0 <- false
                if compress = p then
                    sb.Append(if p = 0 then "::" else ":") |> ignore
                    ignore0 <- true
                else
                    sb.Append(hex4 address.[p]) |> ignore
                    if p <> 7 then sb.Append(':') |> ignore
        sb.Append(']').ToString()

// ---- the basic URL parser ---------------------------------------------------------------------------

let private isWindowsDriveLetter (s: string) (normalized: bool) =
    s.Length = 2 && isAsciiAlpha (int s.[0]) && (s.[1] = ':' || (not normalized && s.[1] = '|'))

let private startsWithWindowsDriveLetter (cps: int[]) (from: int) =
    let left = cps.Length - from
    left >= 2 && isAsciiAlpha cps.[from] && (cps.[from + 1] = 0x3A || cps.[from + 1] = 0x7C)
    && (left = 2 || (let c = cps.[from + 2] in c = 0x2F || c = 0x5C || c = 0x3F || c = 0x23))

let private shortenPath (url: UrlRecord) =
    match url.Path with
    | [ only ] when url.Scheme = "file" && isWindowsDriveLetter only true -> ()
    | [] -> ()
    | path -> url.Path <- List.take (path.Length - 1) path

let private isSingleDot (s: string) = s = "." || s.ToLowerInvariant() = "%2e"
let private isDoubleDot (s: string) =
    match s.ToLowerInvariant() with
    | ".." | ".%2e" | "%2e." | "%2e%2e" -> true
    | _ -> false

let emptyRecord () : UrlRecord =
    { Scheme = ""; Username = ""; Password = ""; Host = None; Port = None; Path = []
      OpaquePath = None; Query = None; Fragment = None }

/// The basic URL parser. With a state override it changes `url` in place (and the result says
/// only whether it failed); without, it returns a new record or None on failure.
let basicParse (input: string) (baseUrl: UrlRecord option) (target: UrlRecord option) (stateOverride: State option)
    : UrlRecord option =
    let url = match target with Some u -> u | None -> emptyRecord ()
    let raw = codePoints input
    // Leading and trailing C0 control or space (only without a given url), then tab and newline.
    let mutable lo = 0
    let mutable hi = raw.Length
    if target.IsNone then
        while lo < hi && raw.[lo] <= 0x20 do lo <- lo + 1
        while hi > lo && raw.[hi - 1] <= 0x20 do hi <- hi - 1
    let cps = Array.sub raw lo (hi - lo) |> Array.filter (fun c -> c <> 0x09 && c <> 0x0A && c <> 0x0D)
    let n = cps.Length
    let overridden = stateOverride.IsSome
    let mutable state = match stateOverride with Some s -> s | None -> SchemeStart
    let buffer = StringBuilder()
    let mutable atSignSeen = false
    let mutable insideBrackets = false
    let mutable passwordTokenSeen = false
    let mutable pointer = 0
    let mutable failed = false
    let mutable finished = false
    let bufferText () = buffer.ToString()
    let remainingStartsWith (c: int) = pointer + 1 < n && cps.[pointer + 1] = c
    let fail () =
        failed <- true
        finished <- true
    let stop () = finished <- true
    while not finished do
        let c = if pointer < n then cps.[pointer] else eof
        let special () = isSpecial url
        match state with
        | SchemeStart ->
            if isAsciiAlpha c then
                appendCodePoint buffer (asciiLower c)
                state <- Scheme
            elif not overridden then
                state <- NoScheme
                pointer <- pointer - 1
            else fail ()
        | Scheme ->
            if isAsciiAlpha c || isAsciiDigit c || c = 0x2B || c = 0x2D || c = 0x2E then
                appendCodePoint buffer (asciiLower c)
            elif c = 0x3A then
                let candidate = bufferText ()
                let refuse =
                    overridden
                    && (isSpecial url <> isSpecialScheme candidate
                        || ((includesCredentials url || url.Port.IsSome) && candidate = "file")
                        || (url.Scheme = "file" && url.Host = Some EmptyHost))
                if refuse then stop ()
                else
                    url.Scheme <- candidate
                    if overridden then
                        if url.Port.IsSome && url.Port = defaultPort url.Scheme then url.Port <- None
                        stop ()
                    else
                        buffer.Clear() |> ignore
                        if url.Scheme = "file" then state <- File
                        elif special () && baseUrl.IsSome && baseUrl.Value.Scheme = url.Scheme then
                            state <- SpecialRelativeOrAuthority
                        elif special () then state <- SpecialAuthoritySlashes
                        elif remainingStartsWith 0x2F then
                            state <- PathOrAuthority
                            pointer <- pointer + 1
                        else
                            url.OpaquePath <- Some ""
                            state <- OpaquePath
            elif not overridden then
                buffer.Clear() |> ignore
                state <- NoScheme
                pointer <- -1
            else fail ()
        | NoScheme ->
            match baseUrl with
            | None -> fail ()
            | Some b when b.OpaquePath.IsSome && c <> 0x23 -> fail ()
            | Some b when b.OpaquePath.IsSome ->
                url.Scheme <- b.Scheme
                url.Path <- b.Path
                url.OpaquePath <- b.OpaquePath
                url.Query <- b.Query
                url.Fragment <- Some ""
                state <- Fragment
            | Some b when b.Scheme <> "file" ->
                state <- Relative
                pointer <- pointer - 1
            | Some _ ->
                state <- File
                pointer <- pointer - 1
        | SpecialRelativeOrAuthority ->
            if c = 0x2F && remainingStartsWith 0x2F then
                state <- SpecialAuthorityIgnoreSlashes
                pointer <- pointer + 1
            else
                state <- Relative
                pointer <- pointer - 1
        | PathOrAuthority ->
            if c = 0x2F then state <- Authority
            else
                state <- Path
                pointer <- pointer - 1
        | Relative ->
            let b = baseUrl.Value
            url.Scheme <- b.Scheme
            if c = 0x2F then state <- RelativeSlash
            elif special () && c = 0x5C then state <- RelativeSlash
            else
                url.Username <- b.Username
                url.Password <- b.Password
                url.Host <- b.Host
                url.Port <- b.Port
                url.Path <- b.Path
                url.Query <- b.Query
                if c = 0x3F then
                    url.Query <- Some ""
                    state <- QueryState
                elif c = 0x23 then
                    url.Fragment <- Some ""
                    state <- Fragment
                elif c <> eof then
                    url.Query <- None
                    shortenPath url
                    state <- Path
                    pointer <- pointer - 1
        | RelativeSlash ->
            if special () && (c = 0x2F || c = 0x5C) then state <- SpecialAuthorityIgnoreSlashes
            elif c = 0x2F then state <- Authority
            else
                let b = baseUrl.Value
                url.Username <- b.Username
                url.Password <- b.Password
                url.Host <- b.Host
                url.Port <- b.Port
                state <- Path
                pointer <- pointer - 1
        | SpecialAuthoritySlashes ->
            if c = 0x2F && remainingStartsWith 0x2F then
                state <- SpecialAuthorityIgnoreSlashes
                pointer <- pointer + 1
            else
                state <- SpecialAuthorityIgnoreSlashes
                pointer <- pointer - 1
        | SpecialAuthorityIgnoreSlashes ->
            if c <> 0x2F && c <> 0x5C then
                state <- Authority
                pointer <- pointer - 1
        | Authority ->
            if c = 0x40 then
                if atSignSeen then
                    let seen = buffer.ToString()
                    buffer.Clear().Append("%40").Append(seen) |> ignore
                atSignSeen <- true
                let username = StringBuilder(url.Username)
                let password = StringBuilder(url.Password)
                for cp in codePoints (bufferText ()) do
                    if cp = 0x3A && not passwordTokenSeen then passwordTokenSeen <- true
                    elif passwordTokenSeen then percentEncodeCodePoint password inUserinfoSet cp
                    else percentEncodeCodePoint username inUserinfoSet cp
                url.Username <- username.ToString()
                url.Password <- password.ToString()
                buffer.Clear() |> ignore
            elif c = eof || c = 0x2F || c = 0x3F || c = 0x23 || (special () && c = 0x5C) then
                if atSignSeen && buffer.Length = 0 then fail ()
                else
                    pointer <- pointer - ((codePoints (bufferText ())).Length + 1)
                    buffer.Clear() |> ignore
                    state <- HostState
            else appendCodePoint buffer c
        | HostState | Hostname ->
            if overridden && url.Scheme = "file" then
                pointer <- pointer - 1
                state <- FileHost
            elif c = 0x3A && not insideBrackets then
                if buffer.Length = 0 then fail ()
                elif stateOverride = Some Hostname then fail ()
                else
                    match parseHost (codePoints (bufferText ())) (not (special ())) with
                    | None -> fail ()
                    | Some host ->
                        url.Host <- Some host
                        buffer.Clear() |> ignore
                        state <- Port
            elif c = eof || c = 0x2F || c = 0x3F || c = 0x23 || (special () && c = 0x5C) then
                pointer <- pointer - 1
                if special () && buffer.Length = 0 then fail ()
                elif overridden && buffer.Length = 0 && (includesCredentials url || url.Port.IsSome) then fail ()
                else
                    match parseHost (codePoints (bufferText ())) (not (special ())) with
                    | None -> fail ()
                    | Some host ->
                        url.Host <- Some host
                        buffer.Clear() |> ignore
                        state <- PathStart
                        if overridden then stop ()
            else
                if c = 0x5B then insideBrackets <- true
                if c = 0x5D then insideBrackets <- false
                appendCodePoint buffer c
        | Port ->
            if isAsciiDigit c then appendCodePoint buffer c
            elif c = eof || c = 0x2F || c = 0x3F || c = 0x23 || (special () && c = 0x5C) || overridden then
                if buffer.Length > 0 then
                    let mutable port = 0
                    for ch in bufferText () do
                        if port <= 65535 then port <- port * 10 + (int ch - 0x30)
                    if port > 65535 then fail ()
                    else
                        url.Port <- if Some port = defaultPort url.Scheme then None else Some port
                        buffer.Clear() |> ignore
                        if overridden then stop ()
                if not finished then
                    if overridden then fail ()
                    else
                        state <- PathStart
                        pointer <- pointer - 1
            else fail ()
        | File ->
            url.Scheme <- "file"
            url.Host <- Some EmptyHost
            if c = 0x2F || c = 0x5C then state <- FileSlash
            else
                match baseUrl with
                | Some b when b.Scheme = "file" ->
                    url.Host <- b.Host
                    url.Path <- b.Path
                    url.Query <- b.Query
                    if c = 0x3F then
                        url.Query <- Some ""
                        state <- QueryState
                    elif c = 0x23 then
                        url.Fragment <- Some ""
                        state <- Fragment
                    elif c <> eof then
                        url.Query <- None
                        if not (startsWithWindowsDriveLetter cps pointer) then shortenPath url
                        else url.Path <- []
                        state <- Path
                        pointer <- pointer - 1
                | _ ->
                    state <- Path
                    pointer <- pointer - 1
        | FileSlash ->
            if c = 0x2F || c = 0x5C then state <- FileHost
            else
                match baseUrl with
                | Some b when b.Scheme = "file" ->
                    url.Host <- b.Host
                    if not (startsWithWindowsDriveLetter cps pointer) then
                        match b.Path with
                        | first :: _ when isWindowsDriveLetter first true -> url.Path <- url.Path @ [ first ]
                        | _ -> ()
                | _ -> ()
                state <- Path
                pointer <- pointer - 1
        | FileHost ->
            if c = eof || c = 0x2F || c = 0x5C || c = 0x3F || c = 0x23 then
                pointer <- pointer - 1
                if not overridden && isWindowsDriveLetter (bufferText ()) false then state <- Path
                elif buffer.Length = 0 then
                    url.Host <- Some EmptyHost
                    if overridden then stop () else state <- PathStart
                else
                    match parseHost (codePoints (bufferText ())) (not (special ())) with
                    | None -> fail ()
                    | Some host ->
                        url.Host <- Some (if host = Domain "localhost" then EmptyHost else host)
                        if overridden then stop ()
                        else
                            buffer.Clear() |> ignore
                            state <- PathStart
            else appendCodePoint buffer c
        | PathStart ->
            if special () then
                state <- Path
                if c <> 0x2F && c <> 0x5C then pointer <- pointer - 1
            elif not overridden && c = 0x3F then
                url.Query <- Some ""
                state <- QueryState
            elif not overridden && c = 0x23 then
                url.Fragment <- Some ""
                state <- Fragment
            elif c <> eof then
                state <- Path
                if c <> 0x2F then pointer <- pointer - 1
            elif overridden && url.Host.IsNone then
                url.Path <- url.Path @ [ "" ]
        | Path ->
            let slash = c = 0x2F || (special () && c = 0x5C)
            if c = eof || slash || (not overridden && (c = 0x3F || c = 0x23)) then
                let segment = bufferText ()
                if isDoubleDot segment then
                    shortenPath url
                    if not slash then url.Path <- url.Path @ [ "" ]
                elif isSingleDot segment && not slash then
                    url.Path <- url.Path @ [ "" ]
                elif not (isSingleDot segment) then
                    let segment =
                        if url.Scheme = "file" && url.Path.IsEmpty && isWindowsDriveLetter segment false then
                            segment.Substring(0, 1) + ":"
                        else segment
                    url.Path <- url.Path @ [ segment ]
                buffer.Clear() |> ignore
                if c = 0x3F then
                    url.Query <- Some ""
                    state <- QueryState
                if c = 0x23 then
                    url.Fragment <- Some ""
                    state <- Fragment
            else percentEncodeCodePoint buffer inPathSet c
        | OpaquePath ->
            if c = 0x3F then
                url.Query <- Some ""
                state <- QueryState
            elif c = 0x23 then
                url.Fragment <- Some ""
                state <- Fragment
            elif c = 0x20 then
                let next = if pointer + 1 < n then cps.[pointer + 1] else eof
                url.OpaquePath <- Some (url.OpaquePath.Value + (if next = 0x3F || next = 0x23 then "%20" else " "))
            elif c <> eof then
                let sb = StringBuilder(url.OpaquePath.Value)
                percentEncodeCodePoint sb inC0ControlSet c
                url.OpaquePath <- Some (sb.ToString())
        | QueryState ->
            if (not overridden && c = 0x23) || c = eof then
                let inSet = if special () then inSpecialQuerySet else inQuerySet
                let sb = StringBuilder(defaultArg url.Query "")
                for cp in codePoints (bufferText ()) do percentEncodeCodePoint sb inSet cp
                url.Query <- Some (sb.ToString())
                buffer.Clear() |> ignore
                if c = 0x23 then
                    url.Fragment <- Some ""
                    state <- Fragment
            elif c <> eof then appendCodePoint buffer c
        | Fragment ->
            if c <> eof then
                let sb = StringBuilder(defaultArg url.Fragment "")
                percentEncodeCodePoint sb inFragmentSet c
                url.Fragment <- Some (sb.ToString())
        // "If after a run pointer points to the EOF code point", stop; otherwise go on.
        if not finished then
            if pointer >= n then finished <- true
            else pointer <- pointer + 1
    if failed then None else Some url

/// The URL parser (no blob URL store): the basic URL parser without state override.
let parse (input: string) (baseUrl: UrlRecord option) = basicParse input baseUrl None None

// ---- serializers --------------------------------------------------------------------------------------

let serializePath (url: UrlRecord) =
    match url.OpaquePath with
    | Some p -> p
    | None ->
        let sb = StringBuilder()
        for segment in url.Path do sb.Append('/').Append(segment) |> ignore
        sb.ToString()

let serialize (url: UrlRecord) (excludeFragment: bool) =
    let sb = StringBuilder()
    sb.Append(url.Scheme).Append(':') |> ignore
    match url.Host with
    | Some host ->
        sb.Append("//") |> ignore
        if includesCredentials url then
            sb.Append(url.Username) |> ignore
            if url.Password <> "" then sb.Append(':').Append(url.Password) |> ignore
            sb.Append('@') |> ignore
        sb.Append(serializeHost host) |> ignore
        match url.Port with
        | Some port -> sb.Append(':').Append(string port) |> ignore
        | None -> ()
    | None ->
        if url.OpaquePath.IsNone && url.Path.Length > 1 && url.Path.Head = "" then sb.Append("/.") |> ignore
    sb.Append(serializePath url) |> ignore
    match url.Query with
    | Some q -> sb.Append('?').Append(q) |> ignore
    | None -> ()
    if not excludeFragment then
        match url.Fragment with
        | Some f -> sb.Append('#').Append(f) |> ignore
        | None -> ()
    sb.ToString()

let href (url: UrlRecord) = serialize url false

/// The ASCII serialization of the URL's origin ("null" for an opaque origin).
let rec origin (url: UrlRecord) : string =
    match url.Scheme with
    | "blob" ->
        match parse (serializePath url) None with
        | Some inner when inner.Scheme = "http" || inner.Scheme = "https" -> origin inner
        | _ -> "null"
    | "ftp" | "http" | "https" | "ws" | "wss" ->
        let host = match url.Host with Some h -> serializeHost h | None -> ""
        let port = match url.Port with Some p -> ":" + string p | None -> ""
        url.Scheme + "://" + host + port
    | _ -> "null"

// ---- the URL API's setters (URL Standard §6.1) ---------------------------------------------------------

/// "Potentially strip trailing spaces from an opaque path".
let stripTrailingSpaces (url: UrlRecord) =
    match url.OpaquePath with
    | Some p when url.Fragment.IsNone && url.Query.IsNone -> url.OpaquePath <- Some (p.TrimEnd(' '))
    | _ -> ()

let getProtocol (url: UrlRecord) = url.Scheme + ":"
let setProtocol (url: UrlRecord) (value: string) = basicParse (value + ":") None (Some url) (Some SchemeStart) |> ignore

let setUsername (url: UrlRecord) (value: string) =
    if not (cannotHaveUsernamePasswordPort url) then url.Username <- percentEncodeString inUserinfoSet value

let setPassword (url: UrlRecord) (value: string) =
    if not (cannotHaveUsernamePasswordPort url) then url.Password <- percentEncodeString inUserinfoSet value

let getHost (url: UrlRecord) =
    match url.Host, url.Port with
    | None, _ -> ""
    | Some h, None -> serializeHost h
    | Some h, Some p -> serializeHost h + ":" + string p

let setHost (url: UrlRecord) (value: string) =
    if url.OpaquePath.IsNone then basicParse value None (Some url) (Some HostState) |> ignore

let getHostname (url: UrlRecord) = match url.Host with Some h -> serializeHost h | None -> ""

let setHostname (url: UrlRecord) (value: string) =
    if url.OpaquePath.IsNone then basicParse value None (Some url) (Some Hostname) |> ignore

let getPort (url: UrlRecord) = match url.Port with Some p -> string p | None -> ""

let setPort (url: UrlRecord) (value: string) =
    if not (cannotHaveUsernamePasswordPort url) then
        if value = "" then url.Port <- None
        else basicParse value None (Some url) (Some Port) |> ignore

let getPathname (url: UrlRecord) = serializePath url

let setPathname (url: UrlRecord) (value: string) =
    if url.OpaquePath.IsNone then
        url.Path <- []
        basicParse value None (Some url) (Some PathStart) |> ignore

let getSearch (url: UrlRecord) =
    match url.Query with
    | None | Some "" -> ""
    | Some q -> "?" + q

/// Sets the query; the caller updates the URLSearchParams list from the new query.
let setSearch (url: UrlRecord) (value: string) =
    if value = "" then
        url.Query <- None
        stripTrailingSpaces url
    else
        let input = if value.[0] = '?' then value.Substring 1 else value
        url.Query <- Some ""
        basicParse input None (Some url) (Some QueryState) |> ignore

let getHash (url: UrlRecord) =
    match url.Fragment with
    | None | Some "" -> ""
    | Some f -> "#" + f

let setHash (url: UrlRecord) (value: string) =
    if value = "" then
        url.Fragment <- None
        stripTrailingSpaces url
    else
        let input = if value.[0] = '#' then value.Substring 1 else value
        url.Fragment <- Some ""
        basicParse input None (Some url) (Some Fragment) |> ignore

/// `url` resolved against `baseUrl` and serialized, or None when either does not parse.
let resolve (input: string) (baseUrl: string option) : string option =
    let b =
        match baseUrl with
        | Some b -> (match parse b None with Some r -> Some (Some r) | None -> None)
        | None -> Some None
    match b with
    | None -> None
    | Some b -> parse input b |> Option.map href

/// What resource loading, links, forms and fetch resolve with: `url` parsed against `baseUrl`
/// and serialized. With no base (empty) or a URL that does not parse, `url` comes back as it is
/// (the load then fails as an invalid URL, as before).
let resolveOrKeep (baseUrl: string) (url: string) : string =
    match resolve url (if baseUrl = "" then None else Some baseUrl) with
    | Some resolved -> resolved
    | None -> url

/// Whether `url` parses as an absolute URL.
let isAbsolute (url: string) = (parse url None).IsSome
