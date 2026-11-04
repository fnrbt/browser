/// Sweep rows for .NET's character and string functions over all of Unicode: every BMP code
/// point through the Char predicates and case mappings, and strings of them through
/// String.ToUpper / ToLower / Trim and the ordinal ignore-case comparisons, plus surrogate pairs
/// (astral letters with case mappings, lone surrogates). The typed front-end used to answer the
/// Char predicates for ASCII only; Cyrillic capitals and NBSP measured differently in the VM.
///
/// Every bench is `int -> int64` and is run two ways by experiments/fcs-renderer/sweep.sh
/// (group `unicode`): .NET is the oracle.
///
/// Self-contained: opens nothing but System.
module Browser.FSharpUnicodeBench

open System

let private mix (acc: int64) (x: int64) = acc * 31L + x

let private mixText (acc: int64) (text: string) =
    let mutable sum = mix acc (int64 text.Length)
    for c in text do sum <- mix sum (int64 c)
    sum

/// Char.IsUpper, IsLower, IsLetter, IsDigit, IsLetterOrDigit, IsNumber, IsWhiteSpace,
/// IsPunctuation, IsSeparator, IsSymbol, IsControl, IsHighSurrogate, IsLowSurrogate: one bit each,
/// for every BMP code point.
let charClassBench (iterations: int) : int64 =
    let mutable sum = 0L
    for _ in 1 .. iterations do
        for cp in 0 .. 0xFFFF do
            let c = char cp
            let mutable bits = 0L
            if Char.IsUpper c then bits <- bits ||| 1L
            if Char.IsLower c then bits <- bits ||| 2L
            if Char.IsLetter c then bits <- bits ||| 4L
            if Char.IsDigit c then bits <- bits ||| 8L
            if Char.IsLetterOrDigit c then bits <- bits ||| 16L
            if Char.IsNumber c then bits <- bits ||| 32L
            if Char.IsWhiteSpace c then bits <- bits ||| 64L
            if Char.IsPunctuation c then bits <- bits ||| 128L
            if Char.IsSeparator c then bits <- bits ||| 256L
            if Char.IsSymbol c then bits <- bits ||| 512L
            if Char.IsControl c then bits <- bits ||| 1024L
            if Char.IsHighSurrogate c then bits <- bits ||| 2048L
            if Char.IsLowSurrogate c then bits <- bits ||| 4096L
            sum <- mix sum (bits + int64 cp * 8192L)
    sum

/// Char.ToUpper, ToLower, ToUpperInvariant, ToLowerInvariant of every BMP code point.
let charCaseBench (iterations: int) : int64 =
    let mutable sum = 0L
    for _ in 1 .. iterations do
        for cp in 0 .. 0xFFFF do
            let c = char cp
            sum <- mix sum (int64 (Char.ToUpper c))
            sum <- mix sum (int64 (Char.ToLower c))
            sum <- mix sum (int64 (Char.ToUpperInvariant c))
            sum <- mix sum (int64 (Char.ToLowerInvariant c))
    sum

/// A surrogate pair for an astral scalar.
let private pair (scalar: int) =
    let v = scalar - 0x10000
    String([| char (0xD800 + (v >>> 10)); char (0xDC00 + (v &&& 0x3FF)) |])

/// Astral scalars with case mappings (Deseret, Osage, Old Hungarian, Warang Citi, Medefaidrin,
/// Adlam, the Unicode 17 letters at U+16EA0) and some without (mathematical letters, emoji).
let private astralSamples =
    [ yield! [ 0x10400 .. 0x1044F ]
      yield! [ 0x104B0 .. 0x104FB ]
      yield! [ 0x10C80 .. 0x10CF2 ]
      yield! [ 0x118A0 .. 0x118DF ]
      yield! [ 0x16E40 .. 0x16E7F ]
      yield! [ 0x16EA0 .. 0x16ED3 ]
      yield! [ 0x1E900 .. 0x1E943 ]
      yield! [ 0x1D400 .. 0x1D433 ]
      yield! [ 0x1F600 .. 0x1F60F ] ]

/// String.ToUpper / ToLower / ToUpperInvariant / ToLowerInvariant over strings of every BMP code
/// point (64 at a time), astral pairs, and lone surrogates.
let stringCaseBench (iterations: int) : int64 =
    let mutable sum = 0L
    for _ in 1 .. iterations do
        let mutable block = 0
        while block < 0x10000 do
            let chars = Array.init 64 (fun k -> char (block + k))
            let s = String(chars)
            sum <- mixText sum (s.ToUpper())
            sum <- mixText sum (s.ToLower())
            sum <- mixText sum (s.ToUpperInvariant())
            sum <- mixText sum (s.ToLowerInvariant())
            block <- block + 64
        for scalar in astralSamples do
            let s = "a" + pair scalar + "Z"
            sum <- mixText sum (s.ToUpper())
            sum <- mixText sum (s.ToLowerInvariant())
            // A pair across the four-unit ASCII steps of the runtime's loops, with ASCII around it.
            let t = "abc" + pair scalar + "defGhijKLMN" + pair scalar
            sum <- mixText sum (t.ToUpperInvariant())
            sum <- mixText sum (t.ToLower())
        // Long ASCII runs with one non-ASCII letter at each position modulo 4.
        for k in 0 .. 7 do
            let t = String.replicate k "a" + "\u00E9Hello World" + String.replicate (7 - k) "Z" + "\u0130\u0131\u017F\u212A"
            sum <- mixText sum (t.ToUpper())
            sum <- mixText sum (t.ToLowerInvariant())
        let lone = String([| char 0xD801; 'x'; char 0xDC00; char 0xDBFF |])
        sum <- mixText sum (lone.ToUpperInvariant())
        sum <- mixText sum (lone.ToLower())
    sum

/// String.Trim / TrimStart / TrimEnd with every BMP code point at both ends.
let stringTrimBench (iterations: int) : int64 =
    let mutable sum = 0L
    for _ in 1 .. iterations do
        for cp in 0 .. 0xFFFF do
            let c = String([| char cp; char cp |])
            let s = c + "x" + c
            sum <- mix sum (int64 (s.Trim().Length))
            sum <- mix sum (int64 (s.TrimStart().Length * 8 + s.TrimEnd().Length))
        // float parsing skips the same white space as .NET's number parsing: U+0009..U+000D, U+0020.
        for ws in [ "\u0009"; "\u000A"; "\u000B"; "\u000C"; "\u000D"; " " ] do
            sum <- mix sum (int64 (float (ws + "2.5" + ws) * 4.0))
    sum

/// The ordinal ignore-case comparisons: every BMP code point against its upper and lower case
/// (and the Kelvin sign, the dotted and dotless i, the long s against their ASCII look-alikes).
let ignoreCaseBench (iterations: int) : int64 =
    let mutable sum = 0L
    for _ in 1 .. iterations do
        for cp in 0 .. 0xFFFF do
            if cp < 0xD800 || cp > 0xDFFF then
                let s = String([| char cp |])
                let u = String([| Char.ToUpperInvariant(char cp) |])
                let l = String([| Char.ToLowerInvariant(char cp) |])
                let mutable bits = 0L
                if String.Equals(s, u, StringComparison.OrdinalIgnoreCase) then bits <- bits ||| 1L
                if String.Equals(s, l, StringComparison.OrdinalIgnoreCase) then bits <- bits ||| 2L
                if ("x" + s + "y").StartsWith("x" + l, StringComparison.OrdinalIgnoreCase) then bits <- bits ||| 4L
                if ("xy" + u).EndsWith(l, StringComparison.OrdinalIgnoreCase) then bits <- bits ||| 8L
                sum <- mix sum (bits + int64 (("ab" + u + "c").Length) * 16L)
        for scalar in astralSamples do
            let s = "x" + pair scalar
            if String.Equals(s, s.ToUpperInvariant(), StringComparison.OrdinalIgnoreCase) then sum <- mix sum 1L
            if String.Equals(s, s.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase) then sum <- mix sum 2L
        for a, b in [ "K", "k"; "K", "K"; "İ", "i"; "ı", "I"; "ſ", "s"; "ß", "SS" ] do
            sum <- mix sum (if String.Equals(a, b, StringComparison.OrdinalIgnoreCase) then 1L else 0L)
            sum <- mix sum (int64 (("--" + a).IndexOf(b, StringComparison.OrdinalIgnoreCase)))
    sum
