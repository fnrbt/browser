/// Sweep rows for F# VALUE SEMANTICS on the compiled engine: structural equality, comparison and
/// hashing; Set / Map / Dictionary keyed on structural types; aggregates wider than the
/// collector's 32-bit root mask; raw integers that look like heap references surviving
/// collections; closures and module-level values capturing raw scalars; mutable fields read
/// after they are written.
///
/// Every bench is `int -> int64` and is run two ways by experiments/fcs-renderer/sweep.sh
/// (group `exact`): .NET is the oracle. The companion file FSharpReprBench.fs covers the integer
/// types one container at a time; this one covers what is built on top of them.
///
/// Self-contained: opens nothing but System and System.Collections.Generic.
module Browser.FSharpExactBench

open System
open System.Collections.Generic

let private mix (acc: int64) (v: int64) : int64 = acc * 31L + v + 1L

let private flag (b: bool) : int64 = if b then 1L else 0L

// ---------------------------------------------------------------------------
// Types
// ---------------------------------------------------------------------------

/// The shape that blocked the text stack: a single-case union over an unsigned integer.
type Tag = Tag of uint32

type Point = { X: int; Y: int }

type Span = { Start: Point; Stop: Point; Label: string; Weight: float; Id: int64 }

type Shape =
    | Dot
    | Circle of center: Point * radius: float
    | Segment of Point * Point
    | Named of string * Shape
    | Tagged of Tag * int64

type Tree<'T> =
    | Leaf
    | Node of Tree<'T> * 'T * Tree<'T>

type Colour =
    | Red = 1
    | Green = 2
    | Blue = -2147483648

let private mkTag (a: char) (b: char) (c: char) (d: char) : Tag =
    Tag((uint32 a <<< 24) ||| (uint32 b <<< 16) ||| (uint32 c <<< 8) ||| uint32 d)

let private point (i: int) : Point = { X = i % 5; Y = i % 3 - 1 }

let private span (i: int) : Span =
    { Start = point i
      Stop = point (i + 2)
      Label = (if i % 2 = 0 then "even" else "odd")
      Weight = float (i % 4) * 0.5
      Id = 0x100000000L * int64 (i % 3) + int64 (i % 7) }

let private shape (i: int) : Shape =
    match i % 6 with
    | 0 -> Dot
    | 1 -> Circle(point i, float (i % 3) + 0.25)
    | 2 -> Segment(point i, point (i + 1))
    | 3 -> Named((if i % 4 = 3 then "three" else "other"), Circle(point (i + 1), 1.5))
    | 4 -> Tagged(mkTag 'k' 'e' 'r' 'n', 0x7FFFFFFFFFFFL + int64 (i % 2))
    | _ -> Tagged(Tag(0x80000000u + uint32 (i % 3)), -1L)

let rec private insert (x: int) (t: Tree<int>) : Tree<int> =
    match t with
    | Leaf -> Node(Leaf, x, Leaf)
    | Node(l, v, r) ->
        if x < v then Node(insert x l, v, r)
        elif x > v then Node(l, v, insert x r)
        else t

let private tree (i: int) : Tree<int> =
    Leaf |> insert (i % 5) |> insert ((i + 2) % 5) |> insert ((i + 4) % 5) |> insert 2

// ---------------------------------------------------------------------------
// Equality
// ---------------------------------------------------------------------------

/// Records compare field by field, however deeply nested: two separately built records with the
/// same contents are equal, and a difference in any field (an int64 high half, a float, a
/// string) is found.
let eqRecordBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let a = span i
        let b = span i
        let c = span (i + 7)
        let d = { a with Id = a.Id + 0x100000000L }
        let e = { a with Weight = a.Weight + 0.5 }
        let f = { a with Label = "e" + "ven" }
        acc <- mix acc (flag (a = b))
        acc <- mix acc (flag (a = c))
        acc <- mix acc (flag (a <> d))
        acc <- mix acc (flag (a = e))
        acc <- mix acc (flag (a = f))
        acc <- mix acc (flag (point i = point (i + 15)))
        acc <- mix acc (flag (point i = point (i + 1)))
        i <- i + 1
    acc

/// Unions compare the case AND its fields: `Tag 1u = Tag 2u` is false.
let eqUnionBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let k = i % 4
        let t1 = mkTag 'G' 'S' 'U' (char (int 'A' + k))
        let t2 = mkTag 'G' 'S' 'U' (char (int 'A' + (i + 1) % 4))
        acc <- mix acc (flag (t1 = t2))
        acc <- mix acc (flag (t1 = mkTag 'G' 'S' 'U' (char (int 'A' + k))))
        acc <- mix acc (flag (Tag 0x80000001u = Tag(0x80000000u + uint32 (i % 3))))
        acc <- mix acc (flag (shape i = shape (i + 6)))
        acc <- mix acc (flag (shape i = shape (i + 12)))
        acc <- mix acc (flag (shape i = shape (i + 1)))
        acc <- mix acc (flag (shape i <> Dot))
        acc <- mix acc (flag (tree i = tree (i + 5)))
        acc <- mix acc (flag (tree i = tree (i + 1)))
        acc <- mix acc (flag (Colour.Blue = enum<Colour> (if i % 2 = 0 then -2147483648 else 1)))
        i <- i + 1
    acc

/// Tuples, lists, arrays (`=` on arrays is structural in F#), options, strings, and mixtures.
let eqCollectionsBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let n = i % 4
        let xs = [ point i; point (i + 1); point (i + 2) ]
        let ys = [ point i; point (i + 1); point (i + 2) ]
        let zs = [ point i; point (i + 1) ]
        acc <- mix acc (flag (xs = ys))
        acc <- mix acc (flag (xs = zs))
        acc <- mix acc (flag (xs = [ point i; point (i + 1); point (i + 3) ]))
        let arrA = [| int64 n; 0x100000000L; -1L |]
        let arrB = [| int64 n; 0x100000000L; -1L |]
        let arrC = [| int64 n; 0x200000000L; -1L |]
        acc <- mix acc (flag (arrA = arrB))
        acc <- mix acc (flag (arrA = arrC))
        acc <- mix acc (flag ([| "a"; "bc" |] = [| "a"; "b" + "c" |]))
        acc <- mix acc (flag ((n, "x", point i) = (n, "x", point (i + 15))))
        acc <- mix acc (flag ((n, "x", point i) = (n, "y", point i)))
        acc <- mix acc (flag (Some(point i) = Some(point (i + 15))))
        acc <- mix acc (flag (Some(point i) = None))
        acc <- mix acc (flag ((None: Point option) = None))
        acc <- mix acc (flag ([ Some 1u; None; Some 0xFFFFFFFFu ] = [ Some 1u; None; Some(0xFFFFFFFEu + 1u) ]))
        acc <- mix acc (flag ((Ok(point i): Result<Point, string>) = Ok(point (i + 15))))
        acc <- mix acc (flag ((Ok(point i): Result<Point, string>) = Error "no"))
        acc <- mix acc (flag (("ab" + string n) = ("a" + "b" + string n)))
        i <- i + 1
    acc

/// Equality-keyed list operations over structural types.
let eqListOpsBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let shapes = [ shape i; shape (i + 1); shape (i + 6); shape (i + 2); shape (i + 7) ]
        acc <- mix acc (flag (List.contains (shape (i + 12)) shapes))
        acc <- mix acc (flag (List.contains (shape (i + 3)) shapes))
        acc <- mix acc (int64 (List.length (List.distinct shapes)))
        let tags = [ mkTag 'l' 'i' 'g' 'a'; mkTag 'k' 'e' 'r' 'n'; mkTag 'l' 'i' 'g' 'a' ]
        acc <- mix acc (flag (List.contains (mkTag 'k' 'e' 'r' 'n') tags))
        acc <- mix acc (flag (List.contains (mkTag 'k' 'e' 'r' 'm') tags))
        acc <- mix acc (int64 (List.length (List.distinct tags)))
        acc <- mix acc (match List.tryFindIndex (fun t -> t = mkTag 'k' 'e' 'r' 'n') tags with Some n -> int64 n | None -> -1L)
        let counts = List.countBy (fun (p: Point) -> p) [ point i; point (i + 15); point (i + 1); point (i + 30) ]
        acc <- List.fold (fun a (p: Point, n: int) -> mix a (int64 p.X * 100L + int64 p.Y * 10L + int64 n)) acc counts
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Comparison
// ---------------------------------------------------------------------------

let private sign (n: int) : int64 = if n < 0 then -1L elif n > 0 then 1L else 0L

/// `compare`, `<`, `max` / `min` over structural types follow F#'s order: fields in declaration
/// order, union cases by index and then by fields, None below Some, a list prefix below the
/// longer list, arrays by length first, strings ordinal.
let compareStructuralBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let a = span i
        let b = span (i + 1)
        acc <- mix acc (sign (compare a b))
        acc <- mix acc (sign (compare a (span i)))
        acc <- mix acc (flag (a < b))
        acc <- mix acc (flag (a >= b))
        acc <- mix acc (sign (compare (shape i) (shape (i + 1))))
        acc <- mix acc (sign (compare (shape i) (shape (i + 6))))
        acc <- mix acc (sign (compare (Tag 0x80000000u) (Tag(uint32 (i % 3)))))
        acc <- mix acc (sign (compare (i % 3, "b", 2.5) ((i + 1) % 3, "a", 1.5)))
        acc <- mix acc (sign (compare (1, "b" + string (i % 2), 2.5) (1, "b1", float (i % 4))))
        acc <- mix acc (sign (compare [ 1; 2; i % 3 ] [ 1; 2 ]))
        acc <- mix acc (sign (compare [ 1; i % 3 ] [ 1; 2; 0 ]))
        acc <- mix acc (sign (compare [| 5; 6 |] [| i % 7; 0; 0 |]))
        acc <- mix acc (sign (compare [| 5; i % 7 |] [| 5; 3 |]))
        acc <- mix acc (sign (compare (Some(i % 2)) None))
        acc <- mix acc (sign (compare (Some(i % 2)) (Some 1)))
        acc <- mix acc (sign (compare "abc" ("ab" + string (char (int 'a' + i % 5)))))
        acc <- mix acc (sign (compare "Zebra" "apple"))
        acc <- mix acc (sign (compare "ab" "abc"))
        acc <- mix acc (flag ("abd" > "abc"))
        acc <- mix acc (sign (compare Colour.Blue Colour.Red))
        acc <- mix acc (sign (compare (tree i) (tree (i + 1))))
        let hi = max (point i) (point (i + 1))
        let lo = min (point i) (point (i + 1))
        acc <- mix acc (int64 hi.X * 10L + int64 hi.Y + int64 lo.X * 1000L + int64 lo.Y * 100L)
        i <- i + 1
    acc

/// Sorting by the structural order (and by a key): stable, and unsigned / signed / string keys
/// each in their own order.
let sortStructuralBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let points = [ point (i + 3); point i; point (i + 4); point (i + 1); point (i + 2) ]
        acc <- List.fold (fun a (p: Point) -> mix a (int64 p.X * 10L + int64 p.Y)) acc (List.sort points)
        acc <- List.fold (fun a (p: Point) -> mix a (int64 p.X * 10L + int64 p.Y)) acc (List.sortBy (fun p -> p.Y, -p.X) points)
        let words = [ "pear"; "Apple"; "apple"; "fig" + string (i % 3); "fig1"; "" ]
        acc <- List.fold (fun a (w: string) -> mix a (int64 w.Length + (if w.Length > 0 then int64 w.[0] else 0L))) acc (List.sort words)
        let pairs = [ (2u, "b"); (0xFFFFFFFFu, "a"); (2u, "a"); (uint32 (i % 4), "c") ]
        acc <- List.fold (fun a (n: uint32, s: string) -> mix a (int64 n + int64 s.[0])) acc (List.sortDescending pairs)
        let shapes = [ shape (i + 4); shape i; shape (i + 3); shape (i + 1); shape (i + 2); shape (i + 5) ]
        acc <-
            List.fold
                (fun a (s: Shape) ->
                    mix a (match s with
                           | Dot -> 1L
                           | Circle(p, r) -> 2L + int64 p.X + int64 (r * 4.0)
                           | Segment(p, q) -> 3L + int64 p.X * 7L + int64 q.Y
                           | Named(n, _) -> 4L + int64 n.Length
                           | Tagged(_, n) -> 5L + n))
                acc
                (List.sort shapes)
        acc <- mix acc (int64 (List.max [ point i; point (i + 1); point (i + 2) ]).X)
        acc <- mix acc (int64 (List.min [ (i % 3, "b"); (i % 2, "c"); (1, "a") ] |> fst))
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Set / Map / Dictionary keyed on structural types
// ---------------------------------------------------------------------------

/// A Set is ordered by its elements' structural order and holds each element once.
let setStructuralBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let tags = Set.ofList [ mkTag 'l' 'i' 'g' 'a'; mkTag 'k' 'e' 'r' 'n'; mkTag 'l' 'i' 'g' 'a'; Tag(0x80000000u + uint32 (i % 2)) ]
        acc <- mix acc (int64 (Set.count tags))
        acc <- mix acc (flag (Set.contains (mkTag 'k' 'e' 'r' 'n') tags))
        acc <- mix acc (flag (Set.contains (mkTag 'k' 'e' 'r' 'm') tags))
        acc <- mix acc (flag (Set.contains (Tag 0x80000001u) tags))
        acc <- List.fold (fun a (Tag t) -> mix a (int64 t)) acc (Set.toList tags)
        let points = set [ point (i + 3); point i; point (i + 4); point (i + 1); point (i + 15) ]
        acc <- mix acc (int64 (Set.count points))
        for p in points do
            acc <- mix acc (int64 p.X * 10L + int64 p.Y)
        let more = Set.add (point (i + 2)) (Set.add (point i) points)
        acc <- mix acc (int64 (Set.count more))
        let fewer = Set.remove (point (i + 1)) more
        acc <- mix acc (int64 (Set.count fewer))
        acc <- mix acc (int64 (Set.minElement more).X * 10L + int64 (Set.maxElement more).Y)
        let other = Set.ofList [ point (i + 1); point (i + 2); { X = 9; Y = 9 } ]
        acc <- mix acc (int64 (Set.count (Set.union more other)))
        acc <- mix acc (int64 (Set.count (Set.difference more other)))
        acc <- mix acc (int64 (Set.count (Set.intersect more other)))
        acc <- mix acc (flag (Set.ofList [ 3; 1; 2 ] = Set.ofList [ 2; 3; 1; 1 ]))
        let ascending = Set.ofList [ i; i+1; i+2; i+3 ]
        acc <- mix acc (flag (ascending = Set.ofList [ i+3; i+2; i+1; i ]))
        acc <- mix acc (flag (ascending = Set.add (i+4) (Set.remove i ascending)))
        acc <- mix acc (flag (Set.isSubset (Set.ofList [ "b"; "a" ]) (Set.ofList [ "c"; "a"; "b" ])))
        let names = Set.ofList [ "pear"; "Apple"; "fig"; "apple"; "fig" ]
        for n in names do
            acc <- mix acc (int64 n.Length * 100L + int64 n.[0])
        i <- i + 1
    acc

/// A Map finds a key by structural equality, keeps one entry per key and iterates in key order.
let mapStructuralBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let features =
            Map.ofList
                [ (mkTag 'l' 'i' 'g' 'a', 1); (mkTag 'k' 'e' 'r' 'n', 2); (mkTag 'c' 'a' 'l' 't', 3)
                  (mkTag 'l' 'i' 'g' 'a', 40 + i % 3) ]
        acc <- mix acc (int64 (Map.count features))
        acc <- mix acc (match Map.tryFind (mkTag 'l' 'i' 'g' 'a') features with Some n -> int64 n | None -> -1L)
        acc <- mix acc (match Map.tryFind (mkTag 'l' 'i' 'g' 'b') features with Some n -> int64 n | None -> -1L)
        acc <- mix acc (flag (Map.containsKey (mkTag 'c' 'a' 'l' 't') features))
        acc <- Map.fold (fun a (Tag t) n -> mix a (int64 t + int64 n)) acc features
        let byPoint = Map.ofList [ (point (i + 3), "d"); (point i, "a"); (point (i + 4), "e"); (point (i + 1), "b") ]
        let byPoint = Map.add (point i) "replaced" (Map.add (point (i + 2)) "c" byPoint)
        acc <- mix acc (int64 (Map.count byPoint))
        for KeyValue(p, s) in byPoint do
            acc <- mix acc (int64 p.X * 100L + int64 p.Y * 10L + int64 s.Length)
        let rebuilt = Map.ofList [ (point (i + 4), "e"); (point (i + 3), "d"); (point (i + 2), "c"); (point (i + 1), "b"); (point i, "replaced") ]
        acc <- mix acc (flag (byPoint = rebuilt))
        acc <- mix acc (flag (byPoint = Map.add (point i) "replaced" byPoint))
        acc <- mix acc (flag (byPoint = Map.add (point (i + 4)) "changed" byPoint))
        acc <- mix acc (flag (byPoint = Map.empty))
        let smaller = Map.remove (point (i + 1)) byPoint
        acc <- mix acc (int64 (Map.count smaller))
        acc <- mix acc (flag (Map.containsKey (point (i + 1)) smaller))
        let byPair = Map.ofList [ ((2, "b"), 0x100000000L); ((1, "z"), -1L); ((2, "a"), int64 i); ((1, "a"), 7L) ]
        acc <- Map.fold (fun a (n: int, s: string) (v: int64) -> mix a (int64 n * 1000L + int64 s.[0] + v)) acc byPair
        acc <- mix acc (Map.find (2, "b") byPair)
        let byName = Map.ofList [ ("width", 1.5); ("Height", 2.5); ("depth", float (i % 3)) ]
        acc <- Map.fold (fun a (k: string) (v: float) -> mix a (int64 k.[0] + int64 (v * 2.0))) acc byName
        i <- i + 1
    acc

/// Dictionary / HashSet over structural keys: one entry per key, writes replace.
let dictStructuralBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let d = Dictionary<Point, int>()
        d.[point i] <- 1
        d.[point (i + 1)] <- 2
        d.[point (i + 15)] <- 3
        d.[point (i + 1)] <- 4
        acc <- mix acc (int64 d.Count)
        acc <- mix acc (int64 d.[point i])
        acc <- mix acc (int64 d.[point (i + 16)])
        acc <- mix acc (flag (d.ContainsKey(point (i + 2))))
        let byTag = Dictionary<Tag, string>()
        byTag.[mkTag 'k' 'e' 'r' 'n'] <- "kerning"
        byTag.[mkTag 'l' 'i' 'g' 'a'] <- "ligatures"
        byTag.[mkTag 'k' 'e' 'r' 'n'] <- "k"
        let found =
            match byTag.TryGetValue(mkTag 'k' 'e' 'r' 'n') with
            | true, s -> int64 s.Length
            | _ -> -1L
        acc <- mix acc (found + int64 byTag.Count * 100L)
        let missing =
            match byTag.TryGetValue(mkTag 'k' 'e' 'r' 'm') with
            | true, s -> int64 s.Length
            | _ -> -1L
        acc <- mix acc missing
        let byName = Dictionary<string, int64>()
        byName.["a" + string (i % 2)] <- 0x100000000L
        byName.["a0"] <- byName.["a" + string (i % 2)] + 1L
        acc <- mix acc (byName.["a0"] + int64 byName.Count)
        let seen = HashSet<Shape>()
        acc <- mix acc (flag (seen.Add(shape i)))
        acc <- mix acc (flag (seen.Add(shape (i + 6))))
        acc <- mix acc (flag (seen.Add(shape (i + 1))))
        acc <- mix acc (flag (seen.Contains(shape (i + 12))) + int64 seen.Count * 10L)
        i <- i + 1
    acc

/// Structurally equal values hash equal (the hash VALUES of composite types are not .NET's, so
/// only their agreement is observed; the integer types hash exactly as F#'s `hash` does).
let hashStructuralBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        acc <- mix acc (flag (hash (span i) = hash (span i)))
        acc <- mix acc (flag (hash (shape i) = hash (shape (i + 6))))
        acc <- mix acc (flag (hash (mkTag 'k' 'e' 'r' 'n') = hash (mkTag 'k' 'e' 'r' 'n')))
        acc <- mix acc (flag (hash [ point i; point (i + 1) ] = hash [ point (i + 15); point (i + 16) ]))
        acc <- mix acc (flag (hash (i, "s", 2.5) = hash (i, "s", 2.5)))
        acc <- mix acc (int64 (hash (0x123456789ABCL + int64 i)))
        acc <- mix acc (int64 (hash (0xFFFFFFFFu - uint32 i)))
        acc <- mix acc (int64 (hash (int16 (i - 3))))
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Aggregates wider than the collector's 32-bit root mask
// ---------------------------------------------------------------------------

/// Forty fields - references, integers, floats and an int64 mixed in declaration order - so
/// that both references and raw scalars sit beyond the 32nd slot as declared.
type Wide =
    { A0: int; S0: string; A1: int; F0: float; A2: int; S1: string; A3: int; L0: int64
      A4: int; S2: string; A5: int; F1: float; A6: int; S3: string; A7: int; L1: int64
      A8: int; S4: string; A9: int; F2: float; A10: int; S5: string; A11: int; U0: uint32
      A12: int; S6: string; A13: int; F3: float; A14: int; S7: string; A15: int; U1: uint32
      A16: int; S8: string; A17: int; P0: Point; A18: int; S9: string; A19: int; P1: Point }

let private wide (i: int) : Wide =
    { A0 = i; S0 = "s0"; A1 = 8; F0 = 0.5; A2 = 16; S1 = "s" + string (i % 3); A3 = 24; L0 = 0x100000020L
      A4 = 32; S2 = "s2"; A5 = 40; F1 = 1.5; A6 = 48; S3 = "sss"; A7 = 56; L1 = -0x100000040L
      A8 = 64; S4 = "s4"; A9 = 72; F2 = 2.5; A10 = 80; S5 = "s5"; A11 = 88; U0 = 0xFFFFFFF8u
      A12 = 96; S6 = "s6"; A13 = 104; F3 = float (i % 5); A14 = 112; S7 = "seven"; A15 = 120; U1 = 0x80000000u
      A16 = 128; S8 = "s8"; A17 = 136; P0 = point i; A18 = 144; S9 = "last" + string (i % 2); A19 = 152; P1 = point (i + 1) }

let private wideSum (w: Wide) : int64 =
    int64 (w.A0 + w.A1 + w.A2 + w.A3 + w.A4 + w.A5 + w.A6 + w.A7 + w.A8 + w.A9)
    + int64 (w.A10 + w.A11 + w.A12 + w.A13 + w.A14 + w.A15 + w.A16 + w.A17 + w.A18 + w.A19)
    + int64 (w.S0.Length + w.S1.Length + w.S2.Length + w.S3.Length + w.S4.Length)
    + int64 (w.S5.Length + w.S6.Length + w.S7.Length + w.S8.Length + w.S9.Length) * 3L
    + int64 ((w.F0 + w.F1 + w.F2 + w.F3) * 2.0)
    + w.L0 + w.L1 + int64 w.U0 + int64 w.U1
    + int64 (w.P0.X * 7 + w.P0.Y + w.P1.X * 11 + w.P1.Y)

/// The wide records are kept alive across enough allocation to be moved by the collector
/// several times, then read back.
let wideRecordBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable kept: Wide list = []
    let mutable i = 0
    while i < iterations do
        let w = wide i
        if i % 16 = 0 then kept <- w :: kept
        // Garbage, so that the survivors are copied.
        let junk = [ string i; string (i + 1); "x" + string i ]
        acc <- mix acc (wideSum w + int64 (List.length junk))
        acc <- mix acc (flag (w = wide i) + flag (w = wide (i + 1)) * 2L)
        i <- i + 1
    for w in kept do
        acc <- mix acc (wideSum w)
    acc

/// More than 31 references next to scalars: no 32-bit mask describes that, so every slot is
/// scanned and the scalars are held in a form the collector leaves alone.
type VeryWide =
    { R0: string; R1: string; R2: string; R3: string; R4: string; R5: string
      R6: string; R7: string; R8: string; R9: string; R10: string; R11: string
      R12: string; R13: string; R14: string; R15: string; R16: string; R17: string
      R18: string; R19: string; R20: string; R21: string; R22: string; R23: string
      R24: string; R25: string; R26: string; R27: string; R28: string; R29: string
      R30: string; R31: string; R32: string; R33: string
      N0: int; N1: uint32; N2: int64; N3: float; N4: Colour; N5: char; mutable N6: int; mutable N7: float }

let private veryWide (i: int) : VeryWide =
    { R0 = "r" + string ((i + 0) % 4); R1 = "r" + string ((i + 1) % 4); R2 = "r" + string ((i + 2) % 4)
      R3 = "r" + string ((i + 3) % 4); R4 = "r" + string ((i + 4) % 4); R5 = "r" + string ((i + 5) % 4)
      R6 = "r" + string ((i + 6) % 4); R7 = "r" + string ((i + 7) % 4); R8 = "r" + string ((i + 8) % 4)
      R9 = "r" + string ((i + 9) % 4); R10 = "r" + string ((i + 10) % 4); R11 = "r" + string ((i + 11) % 4)
      R12 = "r" + string ((i + 12) % 4); R13 = "r" + string ((i + 13) % 4); R14 = "r" + string ((i + 14) % 4)
      R15 = "r" + string ((i + 15) % 4); R16 = "r" + string ((i + 16) % 4); R17 = "r" + string ((i + 17) % 4)
      R18 = "r" + string ((i + 18) % 4); R19 = "r" + string ((i + 19) % 4); R20 = "r" + string ((i + 20) % 4)
      R21 = "r" + string ((i + 21) % 4); R22 = "r" + string ((i + 22) % 4); R23 = "r" + string ((i + 23) % 4)
      R24 = "r" + string ((i + 24) % 4); R25 = "r" + string ((i + 25) % 4); R26 = "r" + string ((i + 26) % 4)
      R27 = "r" + string ((i + 27) % 4); R28 = "r" + string ((i + 28) % 4); R29 = "r" + string ((i + 29) % 4)
      R30 = "r" + string ((i + 30) % 4); R31 = "r" + string ((i + 31) % 4); R32 = "r" + string ((i + 32) % 4)
      R33 = "r" + string ((i + 33) % 4)
      N0 = i * 8 + 8; N1 = 0x80000008u + uint32 i; N2 = 0x100000008L * int64 (i % 3 + 1); N3 = float (i % 5) * 0.25
      N4 = (if i % 2 = 0 then Colour.Blue else Colour.Green); N5 = char (int 'a' + i % 26); N6 = -8; N7 = 0.5 }

let private veryWideSum (w: VeryWide) : int64 =
    int64 (w.R0.Length + w.R1.Length + w.R2.Length + w.R3.Length + w.R4.Length + w.R5.Length
           + w.R6.Length + w.R7.Length + w.R8.Length + w.R9.Length + w.R10.Length + w.R11.Length
           + w.R12.Length + w.R13.Length + w.R14.Length + w.R15.Length + w.R16.Length + w.R17.Length
           + w.R18.Length + w.R19.Length + w.R20.Length + w.R21.Length + w.R22.Length + w.R23.Length
           + w.R24.Length + w.R25.Length + w.R26.Length + w.R27.Length + w.R28.Length + w.R29.Length
           + w.R30.Length + w.R31.Length + w.R32.Length + w.R33.Length)
    + int64 w.N0 + int64 w.N1 + w.N2 + int64 (w.N3 * 4.0) + int64 w.N4 + int64 w.N5 + int64 w.N6 + int64 (w.N7 * 2.0)

let veryWideRecordBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable kept: VeryWide list = []
    let mutable i = 0
    while i < iterations do
        let w = veryWide i
        w.N6 <- w.N6 + i * 16
        w.N7 <- w.N7 + float (i % 3)
        if i % 16 = 0 then kept <- w :: kept
        let junk = [ string i; "y" + string i ]
        acc <- mix acc (veryWideSum w + int64 (List.length junk))
        acc <- mix acc (flag (w = veryWide i) + flag ({ w with N6 = -8; N7 = 0.5 } = veryWide i) * 2L)
        i <- i + 1
    for w in kept do
        acc <- mix acc (veryWideSum w)
    acc

// ---------------------------------------------------------------------------
// Raw integers that look like heap references, across collections
// ---------------------------------------------------------------------------

type Slots = { mutable Next: Slots option; Low: int; Text: string; High: int64; Bits: uint32; Mark: Colour }

type Holder(seed: int, name: string) =
    let mutable count = seed
    let mutable total = int64 seed * 0x100000000L
    member _.Count = count
    member _.Total = total
    member _.Name = name
    member _.Bump(by: int) =
        count <- count + by
        total <- total + int64 by

/// Every integer here is a multiple of 8 - the form a heap reference has - and is held, through
/// many collections, in a record field, a union payload, a class field, a tuple, a list cell, an
/// array, a closure and a resize array. None of them may come back changed.
let gcIntegerSlotsBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable chain: Slots option = None
    let mutable tuples: (int * string * int64 * uint32) list = []
    let holders = ResizeArray<Holder>()
    let numbers = ResizeArray<int>()
    let wideNumbers = ResizeArray<int64>()
    let closures = ResizeArray<int -> int64>()
    let mutable i = 0
    while i < iterations do
        let n = (i % 2048) * 8 + 8
        chain <- Some { Next = chain; Low = n; Text = string n; High = int64 n * 0x100000000L + int64 n; Bits = uint32 n + 0x80000000u; Mark = Colour.Green }
        tuples <- (n, "t", int64 n <<< 33, uint32 n) :: tuples
        if i % 8 = 0 then
            holders.Add(Holder(n, "h" + string i))
            numbers.Add n
            wideNumbers.Add(int64 n * 0x1000000L)
            let captured = n
            let capturedWide = int64 n <<< 31
            closures.Add(fun k -> int64 (captured + k) + capturedWide)
        // Garbage between the keepers.
        let scratch = Array.init 6 (fun k -> string (n + k))
        acc <- acc + int64 scratch.[i % 6].Length
        i <- i + 1
    let mutable cur = chain
    let mutable walking = true
    while walking do
        match cur with
        | Some s ->
            acc <- mix acc (int64 s.Low + s.High + int64 s.Bits + int64 s.Text.Length + int64 s.Mark)
            cur <- s.Next
        | None -> walking <- false
    for (a, s, b, c) in tuples do
        acc <- mix acc (int64 a + b + int64 c + int64 s.Length)
    for h in holders do
        h.Bump 8
        acc <- mix acc (int64 h.Count + h.Total + int64 h.Name.Length)
    for n in numbers do
        acc <- mix acc (int64 n)
    for n in wideNumbers do
        acc <- mix acc n
    let mutable k = 0
    while k < closures.Count do
        acc <- mix acc (closures.[k] (k * 8))
        k <- k + 1
    acc

// ---------------------------------------------------------------------------
// Closures and module-level values
// ---------------------------------------------------------------------------

let private bigConstant : int64 = 0x123456789ABCL
let private negativeConstant : int = -2147483648
let private unsignedConstant : uint32 = 0xFFFFFFF0u
let private ratio : float = 0.375
let mutable private counter64 : int64 = 0x7FFFFFFFL
let mutable private counter32 : int = 2147483640
let mutable private scale : float = 1.5

let private readConstants (k: int) : int64 =
    bigConstant + int64 negativeConstant + int64 unsignedConstant + int64 (ratio * float (k % 8) * 8.0)

let private bumpCounters (by: int) : unit =
    counter64 <- counter64 + int64 by
    counter32 <- counter32 + by
    scale <- scale + 0.25

let private applyTwice (f: int64 -> int64) (x: int64) : int64 = f (f x)

/// Closures capture raw scalars of every width (as a snapshot when the local is immutable, as
/// one shared variable when it is mutable); functions read and write module-level scalars.
let captureBench (iterations: int) : int64 =
    counter64 <- 0x7FFFFFFFL
    counter32 <- 2147483640
    scale <- 1.5
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let wideLocal = 0x100000000L * int64 (i % 5 + 1) + 16L
        let narrowLocal = -(i % 7) * 8 - 8
        let unsignedLocal = 0xFFFFFFF0u + uint32 (i % 8)
        let floatLocal = float (i % 9) * 0.125
        let addAll = fun (x: int64) -> x + wideLocal + int64 narrowLocal + int64 unsignedLocal + int64 (floatLocal * 8.0)
        acc <- mix acc (applyTwice addAll (int64 i))
        let mutable running = wideLocal
        let mutable steps = 0
        let step = fun (x: int64) ->
            running <- running + x
            steps <- steps + 1
            running
        acc <- mix acc (applyTwice step 0x80000000L)
        acc <- mix acc (running + int64 steps)
        let rec sumTo (n: int) (total: int64) : int64 =
            if n = 0 then total + wideLocal else sumTo (n - 1) (total + int64 narrowLocal + int64 unsignedLocal)
        acc <- mix acc (sumTo (i % 4) 0L)
        let fs = [ for k in 0 .. 2 -> fun (x: int64) -> x * int64 (k + 1) + wideLocal ]
        acc <- List.fold (fun a (f: int64 -> int64) -> mix a (f 3L)) acc fs
        bumpCounters (i % 3)
        acc <- mix acc (readConstants i + counter64 + int64 counter32 + int64 (scale * 4.0))
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Mutable fields: a read after a write sees the write
// ---------------------------------------------------------------------------

type Mutable = { mutable Name: string; mutable Ratio: float; mutable Kind: Colour; mutable Big: int64; mutable Initial: char; Fixed: int }

let private rename (m: Mutable) (name: string) : unit = m.Name <- name

/// The record is built, written and read back in one function - where an optimizer that forwards
/// a field read to the constructor's argument would return the OLD value - and through an alias.
let mutableFieldBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let m = { Name = "first"; Ratio = 0.5; Kind = Colour.Red; Big = 1L; Initial = 'a'; Fixed = i }
        m.Name <- "second" + string (i % 2)
        m.Ratio <- m.Ratio + float (i % 3)
        m.Kind <- (if i % 2 = 0 then Colour.Blue else Colour.Green)
        m.Big <- m.Big + 0x100000000L
        m.Initial <- char (int 'b' + i % 3)
        acc <- mix acc (int64 m.Name.Length + int64 (m.Ratio * 2.0) + int64 m.Kind + m.Big + int64 m.Initial + int64 m.Fixed)
        let alias = m
        alias.Name <- "x"
        rename m (m.Name + "yz")
        alias.Big <- alias.Big * 2L
        acc <- mix acc (int64 m.Name.Length + m.Big)
        let cell = ref (0x100000000L + int64 i)
        cell.Value <- cell.Value + 1L
        acc <- mix acc cell.Value
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// obj
// ---------------------------------------------------------------------------

/// A scalar boxed to `obj` and unboxed again keeps every bit.
let boxScalarsBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let boxes: obj list = [ box (0x123456789ABCL + int64 i); box (-2147483648 + i % 2); box (0xFFFFFFF0u + uint32 (i % 8)); box (float i * 0.25) ]
        match boxes with
        | [ a; b; c; d ] ->
            acc <- mix acc (unbox<int64> a + int64 (unbox<int> b) + int64 (unbox<uint32> c) + int64 (unbox<float> d * 4.0))
        | _ -> acc <- -1L
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// Operand evaluation order
// ---------------------------------------------------------------------------

type Reader(data: byte[]) =
    let mutable pos = 0
    member _.U8() : int =
        let b = int data.[pos % data.Length]
        pos <- pos + 1
        b
    member this.U16() : int = (this.U8() <<< 8) ||| this.U8()
    member _.Skip(n: int) = pos <- pos + n

/// Operands, arguments and fields are evaluated left to right - also when a later operand is a
/// conditional, a block, or a small method the optimizer inlines, and an earlier one is a call
/// with an effect. (A big-endian reader that assembles `(U16 <<< 8) ||| U8` reads three bytes in
/// order.)
let operandOrderBench (iterations: int) : int64 =
    let data = [| 0x12uy; 0x34uy; 0x56uy; 0x78uy; 0x9Auy; 0xBCuy; 0xDEuy; 0xF1uy; 0x23uy; 0x45uy; 0x67uy |]
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let r = Reader(data)
        r.Skip(i % 5)
        let a = (r.U16() <<< 8) ||| r.U8()
        let b = r.U8() - (if i % 2 = 0 then r.U8() else r.U16())
        let c = r.U8() * 1000 + (let x = r.U8() in x * 10 + r.U8())
        let (t0, t1, t2) = (r.U8(), (match i % 3 with
                                     | 0 -> r.U8()
                                     | 1 -> r.U16()
                                     | _ -> 0), r.U8())
        let xs = [ r.U8(); (if i % 2 = 0 then r.U8() else -1); r.U8() ]
        let p = { X = r.U8(); Y = (if i % 4 = 0 then r.U16() else r.U8()) }
        let mutable n = i
        let d = n + (n <- n * 2 + 1
                     n) + n
        acc <- mix acc (int64 a + int64 b * 3L + int64 c * 5L + int64 t0 * 7L + int64 t1 * 11L + int64 t2 * 13L)
        acc <- List.fold (fun s (x: int) -> mix s (int64 x)) acc xs
        acc <- mix acc (int64 p.X * 17L + int64 p.Y + int64 d)
        i <- i + 1
    acc

// ---------------------------------------------------------------------------
// sprintf / failwithf, and exception values
// ---------------------------------------------------------------------------

let private textSum (acc: int64) (s: string) : int64 =
    let mutable a = mix acc (int64 s.Length)
    for c in s do
        a <- mix a (int64 c)
    a

/// Several conversions per format, widths and flags, every integer width, hexadecimal, and
/// floats in fixed and general notation (ties, values that are not exactly representable,
/// negative zero).
let printfBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let n = i - 3
        let big = 0x100000000L * int64 (i % 5) - 7L
        let u = 0xFFFFFFF0u + uint32 (i % 16)
        let name = if i % 2 = 0 then "even" else "odd"
        acc <- textSum acc (sprintf "%d:%s:%c:%b" n name (char (int 'a' + i % 26)) (i % 3 = 0))
        acc <- textSum acc (sprintf "[%5d|%-5d|%05d|%3s|%-4s]" n n n name name)
        acc <- textSum acc (sprintf "%d %u %d %u" big u (int16 (i - 40000)) (0xFFFFFFFFFFFFFFF0UL + uint64 (i % 16)))
        acc <- textSum acc (sprintf "%x %X %04X %08x %x" (i * 37) (i * 37) (i % 4096) n (int64 n))
        acc <- textSum acc (sprintf "100%% of %s is %d%%" name (i % 101))
        let f = float (i % 17) * 0.125 - 1.0
        let g = float i / 7.0
        acc <- textSum acc (sprintf "%.2f %.1f %.0f %f %.3f" f f f g (-g))
        acc <- textSum acc (sprintf "%.1f %.1f %.2f %.2f %.0f %.0f" 0.25 0.35 1.005 2.675 0.5 1.5)
        acc <- textSum acc (sprintf "%.3f %.2f %.1f %6.2f|%-8.1f|" 0.0005 (-0.001) 1e-9 g f)
        acc <- textSum acc (sprintf "%g %g %g %g %g" f g (0.1 + 0.2) 100.0 (float (i % 9) * 1234.5))
        acc <- textSum acc (sprintf "%g %g %g %g" 0.001 123456.7 99999.94 (-0.0625))
        acc <- textSum acc (sprintf "%A %A %A %O" n name 'q' name)
        i <- i + 1
    acc

exception ParseFailure of position: int * reason: string

let private checkedDivide (a: int) (b: int) : int =
    if b = 0 then failwithf "cannot divide %d by zero (step %x)" a (a * 16)
    elif b < 0 then invalidArg "b" (sprintf "negative divisor %d" b)
    else a / b

/// The message of a formatted failure is the formatted text; an error raised by a runtime
/// helper (a malformed number) arrives as an exception with a type and a message; an exception
/// declared in F# carries its fields.
let exceptionValuesBench (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let quotient =
            try
                int64 (checkedDivide (i + 100) (i % 4 - 1))
            with ex ->
                textSum 0L ex.Message
        acc <- mix acc quotient
        let parsed =
            try
                int64 (Int32.Parse(if i % 3 = 0 then "x" + string i else string (i * 7)))
            with
            | :? FormatException as ex -> if ex.Message.Length > 0 then -1L else -2L
            | _ -> -3L
        acc <- mix acc parsed
        let declared =
            try
                if i % 5 = 0 then raise (ParseFailure(i, "five")) else int64 i
            with
            | ParseFailure(position, reason) -> int64 position * 100L + int64 reason.Length
        acc <- mix acc declared
        let mutable evaluations = 0
        let invalidOperation =
            try
                invalidOp (evaluations <- evaluations + 1; "operation " + string i)
            with
            | :? InvalidOperationException as ex ->
                if evaluations = 1 then textSum 0L ex.Message else -10L
            | _ -> -20L
        acc <- mix acc invalidOperation
        let value = if i % 2 = 0 then null else box i
        let guarded =
            try
                let initialized = LanguagePrimitives.IntrinsicFunctions.CheckThis value
                if obj.ReferenceEquals(value, initialized) then 17L else -99L
            with
            | :? InvalidOperationException as ex -> textSum 0L ex.Message
            | _ -> -98L
        acc <- mix acc guarded
        i <- i + 1
    acc
