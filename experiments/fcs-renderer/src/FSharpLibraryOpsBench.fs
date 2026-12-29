/// Library operations, run and compared with .NET (sweep group `libops`).
///
/// These rows replace the "the real call lowers to builtin X" assertions of the check suites
/// that inspected the LEGACY front-end's lowered IR (--check-fsharp-member-calls,
/// -collection-dispatch, -scalar-operators, -union-constructors, -float-ops, -map-ops,
/// -signedness, -unicode-ucd): the operations those suites named, now checked by what they
/// compute. The `shadow*` rows are the suites' shadowing fixtures as behaviour - user code that
/// redefines a library name gets its own definition - which the typed front-end gets right by
/// symbol identity rather than by name gates.
/// Self-contained: opens System, System.Text and System.Collections.Generic.
module Browser.FSharpLibraryOpsBench

open System
open System.Text
open System.Collections.Generic

let private mixString (acc: int64) (s: string) =
    let mutable h = acc * 31L + int64 s.Length
    for c in s do
        h <- h * 131L + int64 (int c)
    h % 1000000007L

let private words = [| "Alpha"; "beta"; "  Gamma  "; "delta-epsilon"; ""; "ZETA"; "eta,theta,,iota"; "x" |]

// ---------------------------------------------------------------------------
// Strings (member-calls)
// ---------------------------------------------------------------------------

let stringOpsBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let s = words.[i % words.Length]
        let t = words.[(i + 3) % words.Length]
        acc <- mixString acc (s.Trim())
        acc <- mixString acc (s.TrimStart())
        acc <- mixString acc (s.TrimEnd())
        acc <- mixString acc (s.ToLowerInvariant())
        acc <- mixString acc (s.ToUpperInvariant())
        acc <- acc + (if s.StartsWith "Al" then 3L else 5L) + (if s.EndsWith "a" then 7L else 11L)
        acc <- acc + (if s.Contains "ta" then 13L else 17L)
        acc <- acc + int64 (s.IndexOf "a") + int64 (s.IndexOf 'e') * 3L
        if s.Length > 2 then
            acc <- mixString acc (s.Substring 1)
            acc <- mixString acc (s.Substring(1, s.Length - 2))
        acc <- mixString acc (s.Replace("a", "AA"))
        acc <- mixString acc (s.Replace('e', 'E'))
        let parts = s.Split([| ','; '-' |])
        acc <- acc + int64 parts.Length * 19L
        for p in parts do acc <- mixString acc p
        let nonEmpty = s.Split([| ',' |], StringSplitOptions.RemoveEmptyEntries)
        acc <- acc + int64 nonEmpty.Length * 23L
        acc <- mixString acc (String.Join("|", parts))
        acc <- mixString acc (String.concat "+" (List.ofArray nonEmpty))
        acc <- acc + (if String.Equals(s, t) then 29L else 31L)
        acc <- acc + (if String.IsNullOrEmpty s then 37L else 41L)
        acc <- acc + (if String.IsNullOrWhiteSpace s then 43L else 47L)
        acc <- mixString acc (String(Array.rev (s.ToCharArray())))
        acc <- mixString acc (String.filter Char.IsLetter s)
        let sb = StringBuilder()
        sb.Append(s).Append('#').Append(t) |> ignore
        acc <- mixString acc (sb.ToString())
        acc <- acc + (if s < t then 53L else 59L) + int64 (compare s t)
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Parsing, conversion, ToString (member-calls)
// ---------------------------------------------------------------------------

let private numberTexts = [| "0"; "17"; "-42"; "2147483647"; "abc"; "  9"; "1e3"; "007" |]
let private hexTexts = [| "0"; "ff"; "7FFFFFFF"; "10"; "a5" |]

let parseConvertBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let text = numberTexts.[i % numberTexts.Length]
        let mutable parsed = 0
        if Int32.TryParse(text, &parsed) then acc <- acc + int64 parsed * 3L + 1L else acc <- acc + 5L
        let mutable parsed64 = 0UL
        if UInt64.TryParse(text, &parsed64) then acc <- acc + int64 (parsed64 % 1000UL) else acc <- acc + 7L
        let hex = hexTexts.[i % hexTexts.Length]
        let sample = if i % 2 = 0 then "a" else "10"
        let culture = Globalization.CultureInfo.InvariantCulture
        match Int32.TryParse(sample, Globalization.NumberStyles.Integer, culture) with
        | true, n -> acc <- acc + int64 n
        | _ -> acc <- acc - 1L
        if Int32.TryParse(sample, Globalization.NumberStyles.HexNumber, culture, &parsed) then
            acc <- acc + 17L * int64 parsed
        let style = if i % 3 = 0 then Globalization.NumberStyles.Integer else Globalization.NumberStyles.HexNumber
        if Int32.TryParse(sample, style, culture, &parsed) then acc <- acc + 31L * int64 parsed
        else acc <- acc + int64 parsed
        acc <- acc + int64 (Convert.ToInt32(hex, 16)) % 100000L + Convert.ToInt64(hex, 16) % 1000L
        acc <- acc + int64 (Convert.ToUInt32(hex, 16) % 977u)
        acc <- acc + int64 (Int32.Parse(string (i % 1000)))
        acc <- mixString acc ((i * 7 - 50).ToString())
        acc <- mixString acc (string (int64 i * 1000003L))
        acc <- mixString acc (string (i % 5 = 0))
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Char (member-calls)
// ---------------------------------------------------------------------------

let charOpsBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let c = char (32 + i % 95)
        acc <- acc + int64 (int (Char.ToUpper c)) + int64 (int (Char.ToLower c)) * 3L
        acc <- acc + int64 (int (Char.ToUpperInvariant c)) * 5L + int64 (int (Char.ToLowerInvariant c)) * 7L
        acc <- acc + (if Char.IsDigit c then 11L else 0L) + (if Char.IsLetter c then 13L else 0L)
        acc <- acc + (if Char.IsWhiteSpace c then 17L else 0L) + (if Char.IsUpper c then 19L else 0L)
        acc <- acc + (if Char.IsLetterOrDigit c then 23L else 0L)
        acc <- mixString acc (Char.ConvertFromUtf32(65 + i % 26))
        acc <- mixString acc (string c)
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// List, Array, Seq modules (collection-dispatch)
// ---------------------------------------------------------------------------

type private TreeNode = { Label: int; Children: TreeNode list }

let rec private flatten (node: TreeNode) : int list =
    node.Label :: (node.Children |> List.collect flatten)

let listOpsBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let n = 1 + i % 9
        let xs = List.init n (fun k -> (k * 7 + i) % 13 - 4)
        acc <- acc + int64 (List.sum xs) + int64 (List.min xs) * 3L + int64 (List.max xs) * 5L
        acc <- acc + int64 (List.sumBy (fun x -> x * x) xs)
        acc <- acc + int64 (Array.sum (List.toArray xs)) * 7L
        for (k, x) in List.indexed xs do acc <- acc + int64 (k * x)
        acc <- acc + int64 (List.length (List.truncate 3 xs)) * 11L
        let evens, odds = List.partition (fun x -> x % 2 = 0) xs
        acc <- acc + int64 (List.length evens) * 13L + int64 (List.length odds) * 17L
        acc <- acc + (match List.tryItem 2 xs with Some x -> int64 x * 19L | None -> 23L)
        acc <- acc + int64 (List.length (List.concat [ xs; xs; [ i ] ]))
        acc <- acc + int64 (List.head (List.singleton i)) + int64 (List.length (List.empty<int>))
        acc <- acc + int64 (List.fold (fun s x -> s * 3 + x) 0 (List.rev (List.sort xs)) % 100000)
        let tree = { Label = i; Children = [ { Label = 1; Children = [] }; { Label = 2; Children = [ { Label = 3; Children = [] } ] } ] }
        acc <- acc + int64 (List.sum (flatten tree))
        acc <- acc + int64 (List.length (List.distinct xs)) * 29L
        acc <- acc + (if List.exists (fun x -> x > 5) xs then 31L else 37L) + (if List.forall (fun x -> x > -5) xs then 41L else 43L)
        i <- i + 1
    acc

let arrayOpsBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let n = 1 + i % 8
        let a = Array.init n (fun k -> (k * 5 + i) % 11 - 3)
        acc <- acc + int64 (Array.sum a) + int64 (Array.min a) * 3L + int64 (Array.max a) * 5L
        acc <- acc + int64 (List.sum (Array.toList a)) * 7L + int64 (List.length (Seq.toList (Array.toSeq a)))
        acc <- acc + int64 (Array.truncate 2 a).Length * 11L
        acc <- acc + int64 (Array.concat [ a; a ]).Length + int64 (Array.append a [| 9 |]).Length * 13L
        let z = Array.zeroCreate<int> n
        let c = Array.create n 4
        let copy = Array.copy a
        copy.[0] <- 100
        acc <- acc + int64 (Array.sum z) + int64 (Array.sum c) * 17L + int64 a.[0] + int64 copy.[0]
        if n > 2 then acc <- acc + int64 (Array.sum (Array.sub a 1 2)) * 19L
        let target = Array.zeroCreate<int> (n + 2)
        Array.blit a 0 target 1 n
        Array.Copy(a, 0, target, 2, n - 1)
        acc <- acc + int64 (Array.fold (fun s x -> s * 3 + x) 0 target % 100000)
        let grid = Array2D.create 2 3 i
        grid.[1, 2] <- 7
        acc <- acc + int64 grid.[0, 1] + int64 grid.[1, 2] * 23L + int64 (Array2D.length2 grid)
        acc <- acc + int64 (Array.empty<int>).Length
        acc <- acc + int64 (Array.sort a).[0] * 29L + int64 (Array.map (fun x -> x * 2) a |> Array.sum)
        acc <- acc + int64 (Array.filter (fun x -> x > 0) a).Length * 31L
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Set, Map, dict (collection-dispatch, map-ops)
// ---------------------------------------------------------------------------

let setMapOpsBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let xs = [ for k in 0 .. i % 7 -> (k * 3 + i) % 10 ]
        let s = set xs
        let s2 = Set.add 42 (Set.union s (set [ 1; 2; 3 ]))
        acc <- acc + int64 (Set.count s2) + (if Set.contains 2 s then 3L else 5L)
        acc <- acc + (if Set.exists (fun x -> x > 8) s then 7L else 11L) + (if Set.forall (fun x -> x >= 0) s then 13L else 17L)
        acc <- acc + int64 ((Set.toList s2 |> List.fold (fun a x -> a * 3 + x) 0) % 100000)
        let m = Map.ofList [ for k in xs -> k, k * k ]
        let m2 = Map.add 99 1 (Map.remove (i % 10) m)
        acc <- acc + (match Map.tryFind 4 m with Some v -> int64 v | None -> 19L)
        acc <- acc + (if Map.containsKey 99 m2 then 23L else 29L) + int64 (Map.count m2)
        acc <- acc + (if Map.isEmpty m then 31L else 37L)
        let m3 = Map.change 99 (function Some v -> Some (v + 5) | None -> Some 0) m2
        acc <- acc + int64 (Map.find 99 m3)
        acc <- acc + int64 (Map.fold (fun a k v -> a * 7 + k + v) 0 (Map.map (fun _ v -> v + 1) m) % 100000)
        let d = dict [ ("a", i); ("b", i * 2) ]
        acc <- acc + int64 d.["b"] + int64 d.Count
        let dd = Dictionary<string, int>()
        dd.["x"] <- i
        dd.["x"] <- i + 1
        acc <- acc + int64 dd.["x"] + (if dd.ContainsKey "y" then 41L else 43L)
        let hs = HashSet<int>(xs)
        acc <- acc + int64 hs.Count + (if hs.Contains 3 then 47L else 53L)
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Option, Choice, Result (collection-dispatch, union-constructors)
// ---------------------------------------------------------------------------

let private chooseCase (i: int) : Choice<int, string> = if i % 2 = 0 then Choice1Of2 i else Choice2Of2 (string i)

let optionOpsBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let o = if i % 3 = 0 then None else Some i
        acc <- acc + int64 (Option.defaultValue -1 (Option.map (fun x -> x * 2) o))
        acc <- acc + int64 (Option.defaultWith (fun () -> 7) (Option.bind (fun x -> if x % 2 = 0 then Some x else None) o))
        acc <- acc + (if Option.isSome o then 3L else 5L) + (if Option.isNone o then 11L else 13L)
        acc <- acc + int64 (Option.defaultValue 0 (Option.orElse (Some 9) o))
        acc <- acc + int64 (Option.defaultValue 0 (Option.orElseWith (fun () -> Some 8) o))
        acc <- acc + int64 (Option.defaultValue 0 (Option.flatten (Some o)))
        acc <- acc + int64 (List.length (Option.toList o))
        if o.IsSome then acc <- acc + int64 (Option.get o)
        acc <- acc + (match chooseCase i with Choice1Of2 x -> int64 x | Choice2Of2 s -> int64 s.Length * 100L)
        let r : Result<int, string> = if i % 4 = 0 then Error "no" else Ok i
        acc <- acc + (match r with Ok x -> int64 x | Error e -> int64 e.Length * 17L)
        let v = if i % 2 = 0 then ValueSome i else ValueNone
        acc <- acc + (match v with ValueSome x -> int64 x * 19L | ValueNone -> 23L)
        let key = [| "amp"; "lt"; "gt"; "quot" |].[i % 4]
        let decoded = match key with "amp" -> Some "&" | "lt" -> Some "<" | "gt" -> Some ">" | _ -> None
        acc <- acc + (match decoded with Some s -> int64 (int s.[0]) | None -> 29L)
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Scalar operators and core functions (scalar-operators, signedness)
// ---------------------------------------------------------------------------

let scalarOpsBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let a = i * 37 - 500
        let b = (i % 13) + 1
        let ua = uint32 i * 2654435761u
        acc <- acc + (if a < b then 3L else 5L) + (if a = b then 7L else 11L) + (if a <> b then 13L else 17L)
        acc <- acc + int64 (a &&& 0xFF) + int64 (b <<< 3) + int64 (-a) + int64 (a >>> 2) + int64 (ua >>> 3)
        acc <- acc + int64 (a / b) + int64 (a % b) + int64 (ua / uint32 b) + int64 (ua % uint32 b)
        acc <- acc + int64 (abs a) + int64 (min a b) * 3L + int64 (max a b) * 5L
        acc <- acc + int64 (id b) + int64 (fst (a, b)) + int64 (snd (a, b))
        ignore (a + b)
        acc <- acc + int64 (hash b) + int64 (byte a) + int64 (int (char (65 + b)))
        acc <- acc + (if isNull (null: string) then 19L else 23L)
        acc <- acc + int64 (int (float a / 3.0)) + int64 (int64 a * 1000000007L % 1000003L)
        acc <- acc + int64 (b |> (fun x -> x + 1)) + int64 ((fun x -> x * 2) <| b)
        acc <- acc + int64 ((a, b) ||> (fun x y -> x - y)) + int64 ((fun x y -> x * y) <|| (a, b))
        acc <- acc + int64 (Unchecked.defaultof<int>) + int64 Unchecked.defaultof<int64>
        let boxed = box a
        acc <- acc + int64 (unbox<int> boxed)
        acc <- acc + int64 (Seq.sum (Seq.cast<int> [ a; b ]))
        acc <- acc + int64 (List.sum (List.ofSeq (seq { 1 .. b })))
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Float math (float-ops, scalar-operators)
// ---------------------------------------------------------------------------

let private q (x: float) = int64 (Math.Round(x * 1000.0))

let floatOpsBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let x = float (i % 200) / 7.0 - 10.0
        let y = float (i % 13) + 0.5
        acc <- acc + q (-x) + q (x + y) + q (x * y) + q (x / y) + q (x % y)
        // Rounding to even at the halves (F# round and Math.Round both do).
        acc <- acc + int64 (round (float (i % 9) - 4.5)) * 3L + int64 (Math.Round(float (i % 7) + 0.5)) * 5L
        acc <- acc + q (abs x) + q (floor x) + q (ceil x) + q (round x) + q (truncate x)
        acc <- acc + q (sqrt y) + q (sin x) + q (cos x) + q (atan2 x y) + q (y ** 1.5) + q (Math.Pow(y, 2.0)) + q (pown y 3)
        acc <- acc + q (asin (x / 20.0)) + q (acos (x / 20.0)) + q (atan x) + q (exp (x / 10.0)) + q (log y)
        acc <- acc + q (Math.Log2 y) + q (Math.Cbrt x) + q (Math.Round(x, 2)) + q (Math.Max(x, y)) + q (Math.Min(x, y))
        acc <- acc + (if Double.IsNaN (x / 0.0 - x / 0.0) then 3L else 5L) + (if Double.IsInfinity (y / 0.0) then 7L else 11L)
        acc <- acc + int64 (int x) + int64 (int64 (x * 100.0)) + q (float (i % 17))
        acc <- acc + (if x = y then 13L else 17L) + (if x < y then 19L else 23L) + int64 (compare x y)
        let mutable parsed = 0.0
        if Double.TryParse("3.25", &parsed) then acc <- acc + q parsed
        acc <- acc + q (Double.Parse "-0.5")
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Shadowing: user definitions that reuse library names (union-constructors, scalar-operators,
// collection-dispatch, member-calls). F# resolves each to the user's definition.
// ---------------------------------------------------------------------------

type private MyOption =
    | Some of int
    | None

type private MyResult =
    | Ok of string
    | Error of int

module private List =
    let map (f: int -> int) (xs: int list) = [ for x in xs -> f x + 1000 ]
    let length (_xs: int list) = -1

module private Local =
    let (+) (a: int) (b: int) = a * b
    let (<) (a: int) (b: int) = a > b
    let id (x: int) = x + 7
    let fst (a: int, _b: int) = -a

let private sprintf (format: string) = format.Length

let shadowBench (iterations: int) =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let o = if i % 2 = 0 then Some i else None
        acc <- acc + (match o with Some x -> int64 x * 3L | None -> 5L)
        let r = if i % 3 = 0 then Ok "abc" else Error i
        acc <- acc + (match r with Ok s -> int64 s.Length | Error n -> int64 n * 7L)
        acc <- acc + int64 (List.length [ 1; 2; 3 ]) + int64 (Seq.sum (List.map (fun x -> x * 2) [ i; 1 ]))
        acc <- acc + int64 (Local.(+) i 3) + (if Local.(<) i 5 then 11L else 13L)
        acc <- acc + int64 (Local.id i) + int64 (Local.fst (i, 2))
        acc <- acc + int64 (sprintf "hello")
        let realSome : int option = Option.Some i
        acc <- acc + (match realSome with Option.Some x -> int64 x | Option.None -> 0L)
        i <- i + 1
    acc

/// System.Net.WebUtility.HtmlDecode: every named entity of .NET's table (and near misses), numeric
/// references at the edges of the parse and of Unicode, and generated mixes of the fragments.
let htmlDecodeBench (iterations: int) =
    let names =
      ""
      + "AElig Aacute Acirc Agrave Alpha Aring Atilde Auml Beta Ccedil Chi Dagger Delta ETH Eacute Ecirc "
      + "Egrave Epsilon Eta Euml Gamma Iacute Icirc Igrave Iota Iuml Kappa Lambda Mu Ntilde Nu OElig Oacute "
      + "Ocirc Ograve Omega Omicron Oslash Otilde Ouml Phi Pi Prime Psi Rho Scaron Sigma THORN Tau Theta "
      + "Uacute Ucirc Ugrave Upsilon Uuml Xi Yacute Yuml Zeta aacute acirc acute aelig agrave alefsym alpha "
      + "amp and ang apos aring asymp atilde auml bdquo beta brvbar bull cap ccedil cedil cent chi circ clubs "
      + "cong copy crarr cup curren dArr dagger darr deg delta diams divide eacute ecirc egrave empty emsp "
      + "ensp epsilon equiv eta eth euml euro exist fnof forall frac12 frac14 frac34 frasl gamma ge gt hArr "
      + "harr hearts hellip iacute icirc iexcl igrave image infin int iota iquest isin iuml kappa lArr lambda "
      + "lang laquo larr lceil ldquo le lfloor lowast loz lrm lsaquo lsquo lt macr mdash micro middot minus "
      + "mu nabla nbsp ndash ne ni not notin nsub ntilde nu oacute ocirc oelig ograve oline omega omicron "
      + "oplus or ordf ordm oslash otilde otimes ouml para part permil perp phi pi piv plusmn pound prime "
      + "prod prop psi quot rArr radic rang raquo rarr rceil rdquo real reg rfloor rho rlm rsaquo rsquo sbquo "
      + "scaron sdot sect shy sigma sigmaf sim spades sub sube sum sup sup1 sup2 sup3 supe szlig tau there4 "
      + "theta thetasym thinsp thorn tilde times trade uArr uacute uarr ucirc ugrave uml upsih upsilon uuml "
      + "weierp xi yacute yen yuml zeta zwj zwnj "
    let score (text: string) =
        let mutable s = int64 text.Length
        for c in text do
            s <- s * 131L + int64 (int c)
        s
    let fixedCases =
        [ "plain"; ""; "&"; "&;"; "&&;"; "&amp"; "&amp;amp;"; "a&lt;b&gt;c"; "&AMP;"; "&Amp;"; "&ampx;"; "&#;"; "&#x;"; "&#X41;"
          "&#65;"; "&#065;"; "&#0;"; "&# 65;"; "&#65 ;"; "&#+65;"; "&#-0;"; "&#-1;"; "&#- 1;"; "&#x 41;"; "&#x+41;"
          "&#55295;"; "&#55296;"; "&#57343;"; "&#57344;"; "&#65535;"; "&#65536;"; "&#x10FFFF;"; "&#x110000;"
          "&#x1F600;"; "&#128512;"; "&#4294967295;"; "&#4294967296;"; "&#xFFFFFFFF;"; "&#x100000000;"
          "&#00000000000000000065;"; "&#x0000000000000041;"; "&#65\u0000;"; "&#65\u0000\u0000;"; "&#6\u00005;"
          "&#\t65\n;"; "&#x41\u0000;"; "&#xg;"; "&#12a;"; "&\u0000lt;"; "&l\u0000t;"; "&ltlt;"; "&thetasym;"
          "&thetasymx;"; "&\u00e9;"; "&\u0100lt;"; "&a & b;"; "x&#38;y"; "&#38;lt;"; "& amp;"; "&amp ;"
          "Tom &amp; Jerry &copy; 2026 &mdash; &euro;5 &nbsp;&hellip;"; "&#x2014;&#8212;&mdash;" ]
    let fragments =
        [| "&"; ";"; "#"; "x"; "amp"; "lt"; "copy"; "eacute"; "65"; "x41"; "1F600"; " "; "a"; "\u0000"; "-"; "+"; "&#"; "&amp;"; "zz" |]
    let mutable total = 0L
    for i in 1 .. iterations do
        for name in names.Split(' ') do
            if name <> "" then
                total <- total * 7L + score (System.Net.WebUtility.HtmlDecode("&" + name + ";"))
                total <- total * 7L + score (System.Net.WebUtility.HtmlDecode("<&" + name.ToUpperInvariant() + ";&" + name + "x;>"))
        for text in fixedCases do
            total <- total * 11L + score (System.Net.WebUtility.HtmlDecode text)
        let mutable seed = uint32 i * 2654435761u
        for _ in 1 .. 200 do
            let sb = StringBuilder()
            for _ in 1 .. 8 do
                seed <- seed * 1664525u + 1013904223u
                sb.Append(fragments.[int ((seed >>> 8) % uint32 fragments.Length)]) |> ignore
            total <- total * 13L + score (System.Net.WebUtility.HtmlDecode(sb.ToString()))
        total <- total + int64 i
    total

type private LoopSiblingCtx = { Index: int; Total: int; Tag: string }

/// Closures made in a `for ... in` loop and kept in a Dictionary by key (IncrementalLayout's
/// relayoutChildAt): each must see its own iteration's bindings, and TryGetValue must find it.
let loopClosureDictBench (iterations: int) =
    let mutable total = 0L
    for i in 1 .. iterations do
        let children = [ for k in 0 .. 4 -> (100 + k * 7 + i, (if k % 2 = 0 then "span" else "div")) ]
        let table = Dictionary<int, float -> int -> int64 * int>()
        let mutable preceding : string list = []
        let mutable elementIdx = 0
        for (idx, (nodeId, tag)) in children |> List.indexed do
            let ctx = Option.Some { Index = elementIdx; Total = children.Length; Tag = tag }
            let precedingHere = preceding
            table.[nodeId] <- fun width c ->
                let index = match ctx with Option.Some s -> s.Index | Option.None -> -1
                (int64 width * 3L + int64 index * 1000L + int64 idx * 17L + int64 precedingHere.Length * 5L + int64 c, nodeId)
            preceding <- tag :: preceding
            elementIdx <- elementIdx + 1
        for (nodeId, _) in children do
            match table.TryGetValue nodeId with
            | true, relayout ->
                let (v, id) = relayout 12.5 i
                total <- total * 31L + v + int64 id
            | _ -> total <- total * 31L - 1L
        total <- total + int64 table.Count
    total

// ---------------------------------------------------------------------------
// String joining and building (String.concat / String.Join, String.replicate, String.filter,
// StringBuilder Length and indexer): empty, one and many parts, string and char separators,
// null and empty parts. The typed front-end joins through a builder; it used to append part by
// part, quadratic in the result (stringJoinLargeBench would not finish).
// ---------------------------------------------------------------------------

let private joinParts = [| "alpha"; ""; "b"; "gamma delta"; "e"; "" |]

let stringJoinBench (iterations: int) =
    let mutable acc = 0L
    for i in 1 .. iterations do
        let n = i % (joinParts.Length + 1)
        let arr = Array.sub joinParts 0 n
        let lst = List.ofArray arr
        let ra = ResizeArray<string>()
        for p in arr do ra.Add p
        acc <- mixString acc (String.concat ", " lst)
        acc <- mixString acc (String.concat "" lst)
        acc <- mixString acc (String.concat "|" arr)
        acc <- mixString acc (String.concat "-" (Seq.map (fun (s: string) -> s.ToUpperInvariant()) lst))
        acc <- mixString acc (String.Join(";", arr))
        acc <- mixString acc (String.Join("::", lst))
        acc <- mixString acc (String.Join(",", ra.ToArray()))
        acc <- mixString acc (String.Join('/', arr))
        acc <- mixString acc (String.Join("+", "x", string i, "z"))
        acc <- mixString acc (String.Join("", arr))
        let withNull = [| "a"; null; "c"; (if i % 2 = 0 then null else "d") |]
        acc <- mixString acc (String.Join(",", withNull))
        acc <- mixString acc (String.concat "<>" (List.ofArray withNull))
        acc <- mixString acc (String.replicate n "ab")
        acc <- mixString acc (String.replicate (i % 3) "")
        acc <- mixString acc (String.filter (fun c -> c <> 'a' && c <> ' ') (String.concat " " lst))
        let sb = StringBuilder()
        for p in arr do
            if sb.Length > 0 then sb.Append(',') |> ignore
            sb.Append(p) |> ignore
            sb.Append('#') |> ignore
        acc <- acc * 7L + int64 sb.Length
        if sb.Length > 0 then
            acc <- acc * 11L + int64 (int sb.[0]) + int64 (int sb.[sb.Length - 1]) + int64 (int sb.[sb.Length / 2])
        let outOfRange =
            try int sb.[sb.Length] with :? IndexOutOfRangeException -> -1
        acc <- acc * 13L + int64 outOfRange
        acc <- mixString acc (sb.ToString())
        acc <- acc % 1000000007L
    acc

/// 200000 parts, about 1.6 MB of text: linear joins take milliseconds, part-by-part
/// appending copies the growing text every time (hundreds of gigabytes). Then a text larger
/// than the nursery.
let stringJoinLargeBench (iterations: int) =
    let mutable acc = 0L
    for i in 1 .. iterations do
        let parts = [ for k in 0 .. 199999 -> string (k * 7 + i) ]
        let joined = String.concat "\n" parts
        acc <- mixString acc joined
        let joinedArr = String.Join(',', Array.ofList parts)
        acc <- acc * 31L + int64 joinedArr.Length + int64 (int joinedArr.[joinedArr.Length / 2])
        let big = String.replicate 100000 "xyz"
        acc <- acc * 31L + int64 big.Length
        let filtered = String.filter (fun c -> c <> ',') joinedArr
        acc <- acc * 31L + int64 filtered.Length
        let sb = StringBuilder()
        let mutable firstPart = true
        for p in parts do
            if not firstPart then sb.Append(' ') |> ignore
            firstPart <- false
            sb.Append(p) |> ignore
        acc <- acc * 31L + int64 sb.Length + int64 (int sb.[sb.Length - 1])
        // `sb.Length` after every append walks the parts (no copy): kept to a few thousand.
        let small = StringBuilder()
        for p in List.truncate 3000 parts do
            if small.Length > 0 then small.Append(' ') |> ignore
            small.Append(p) |> ignore
        acc <- acc * 31L + int64 small.Length
        // A text larger than the nursery (12M code units, 24 MB): allocated in old space.
        let chunk = String.replicate 12000 "a" + "b"
        let longJoined = String.concat "\n" [ for k in 0 .. 1000 -> chunk + string (k + i) ]
        acc <- mixString acc longJoined
        acc <- acc % 1000000007L
    acc

// ---------------------------------------------------------------------------
// A ResizeArray / builder that grows past the nursery: its backing array (5M elements, 20 MB)
// is relocated into old space by method_arr_push (AllocBytes, then gc_old_alloc). A root kept
// in a register across gc_old_alloc came back clobbered: these did not finish (String.replicate
// 6M) before the root registers were reloaded after it.
// ---------------------------------------------------------------------------
let resizeArrayLargeBench (iterations: int) =
    let mutable acc = 0L
    for i in 1 .. iterations do
        let ra = ResizeArray<int>()
        for k in 0 .. 4999999 do ra.Add(k * 3 + i)
        acc <- acc * 31L + int64 ra.Count + int64 ra.[ra.Count / 2] + int64 ra.[ra.Count - 1]
        let big = String.replicate 6000000 "a"
        acc <- acc * 31L + int64 big.Length + int64 (int big.[big.Length - 1])
        let sb = StringBuilder()
        for k in 0 .. 999999 do sb.Append(char (97 + k % 26)) |> ignore
        let text = sb.ToString()
        acc <- acc * 31L + int64 text.Length + int64 (int text.[text.Length / 3])
        acc <- acc % 1000000007L
    acc
