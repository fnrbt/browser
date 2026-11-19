/// Sweep rows for the runtime's collections: hash tables (Dictionary, HashSet, the identity table
/// behind PhysicalHash) and balanced trees (Set, Map). Each row exercises what a program can see:
/// enumeration order after removals, replacement, growth past the initial table, the exceptions,
/// and big tables that survive collections.
///
/// Every bench is `int -> int64` and is run two ways by experiments/fcs-renderer/sweep.sh
/// (group `collections`): .NET is the oracle.
///
/// Self-contained: opens nothing but System and System.Collections.Generic.
module Browser.FSharpCollectionsBench

open System
open System.Collections.Generic

let private mix (acc: int64) (x: int64) = acc * 31L + x

/// Dictionary enumeration order: insertion order, a removed slot reused by the next addition.
let dictionaryOrderBench (iterations: int) : int64 =
    let mutable sum = 0L
    for round in 1 .. iterations do
        let d = Dictionary<int, int>()
        for i in 0 .. 40 do d.[i * 7] <- i
        d.Remove 14 |> ignore
        d.Remove 70 |> ignore
        d.Remove 999 |> ignore
        d.[1000 + round] <- 1
        d.[2000 + round] <- 2
        d.[3000 + round] <- 3
        d.[0] <- 77
        for KeyValue(k, v) in d do sum <- mix sum (int64 k * 3L + int64 v)
        sum <- mix sum (int64 d.Count)
    sum

/// HashSet enumeration order, with the same slot reuse.
let hashSetOrderBench (iterations: int) : int64 =
    let mutable sum = 0L
    for round in 1 .. iterations do
        let s = HashSet<string>()
        for i in 0 .. 30 do s.Add("k" + string i) |> ignore
        if s.Add "k3" then sum <- sum + 1000000L
        s.Remove "k3" |> ignore
        s.Remove "k29" |> ignore
        s.Add("n" + string round) |> ignore
        for x in s do sum <- mix sum (int64 x.Length + int64 x.[x.Length - 1])
        if s.Contains "k3" then sum <- sum + 7L
        if s.Contains "k4" then sum <- sum + 11L
        sum <- mix sum (int64 s.Count)
    sum

let dictionaryKeysValuesBench (iterations: int) : int64 =
    let mutable sum = 0L
    for round in 1 .. iterations do
        let d = Dictionary<string, int64>()
        d.Add("a", 1L)
        d.Add("b", int64 round <<< 40)
        d.Add("c", -3L)
        d.Remove "b" |> ignore
        d.Add("d", 9L)
        for k in d.Keys do sum <- mix sum (int64 k.[0])
        for v in d.Values do sum <- mix sum v
        d.Clear()
        sum <- mix sum (int64 d.Count)
        d.Add("z", 5L)
        for KeyValue(_, v) in d do sum <- mix sum v
    sum

let dictionaryExceptionsBench (iterations: int) : int64 =
    let mutable sum = 0L
    for _ in 1 .. iterations do
        let d = Dictionary<int, string>()
        d.Add(1, "one")
        try
            d.Add(1, "again")
        with :? ArgumentException as ex -> sum <- sum + int64 ex.Message.Length
        try
            sum <- sum + int64 d.[2].Length
        with :? KeyNotFoundException as ex -> sum <- sum + int64 ex.Message.Length
        d.[1] <- "uno"
        sum <- sum + int64 d.[1].Length
    sum

/// Keys that are multiples of a power of two, and negative keys: a table that took the low bits of
/// the hash would chain all of these.
let dictionaryPatternedKeysBench (iterations: int) : int64 =
    let d = Dictionary<int, int>()
    let n = 20000
    for i in 0 .. n - 1 do d.[i * 4096] <- i
    for i in 0 .. n - 1 do d.[-i - 1] <- i
    let mutable sum = int64 d.Count
    for round in 1 .. iterations do
        let i = round % n
        sum <- sum + int64 d.[i * 4096] + int64 d.[-i - 1]
        if d.ContainsKey(i * 4096 + 1) then sum <- sum + 1000000L
    sum

/// Float keys: nan is one key, 0.0 and -0.0 are one key.
let dictionaryFloatKeysBench (iterations: int) : int64 =
    let mutable sum = 0L
    for round in 1 .. iterations do
        let d = Dictionary<float, int>()
        d.[nan] <- 1
        d.[nan] <- 2
        d.[0.0] <- 3
        d.[-0.0] <- 4
        d.[1.5] <- round
        sum <- mix sum (int64 d.Count)
        sum <- mix sum (int64 d.[nan] + int64 d.[0.0] + int64 d.[1.5])
    sum

/// A table with many entries, big structural keys, and enough allocation to collect while it lives.
let dictionaryBigBench (iterations: int) : int64 =
    let d = Dictionary<int * string, ResizeArray<int>>()
    let n = 50000
    for i in 0 .. n - 1 do
        let list = ResizeArray<int>()
        list.Add i
        d.[(i % 100, "key" + string i)] <- list
    let mutable sum = int64 d.Count
    for round in 1 .. iterations do
        let i = round * 37 % n
        let found, list = d.TryGetValue((i % 100, "key" + string i))
        if found then sum <- sum + int64 list.[0]
        if d.Remove((i % 100, "key" + string i)) then d.[(i % 100, "key" + string i)] <- list
    for KeyValue(k, v) in d do sum <- mix sum (int64 (fst k) + int64 v.[0])
    sum

type private Holder = { Id: int; Data: int[] }

/// The identity table across collections: an object keeps its hash, two objects differ.
let physicalHashBench (iterations: int) : int64 =
    let held = ResizeArray<Holder>()
    for i in 0 .. 2000 do held.Add { Id = i; Data = Array.create 4 i }
    let first = ResizeArray<int>()
    for h in held do first.Add(LanguagePrimitives.PhysicalHash h)
    let mutable sum = 0L
    let mutable garbage = 0
    for round in 1 .. iterations do
        let junk = Array.init 2000 (fun i -> { Id = i; Data = [| i |] })
        garbage <- garbage + junk.[round % 2000].Id
        let i = round % held.Count
        if LanguagePrimitives.PhysicalHash held.[i] <> first.[i] then sum <- sum + 1000000L
        if LanguagePrimitives.PhysicalHash held.[i] = LanguagePrimitives.PhysicalHash held.[(i + 1) % held.Count] then sum <- sum + 1000000L
        sum <- sum + 1L
    sum + int64 (garbage % 3 * 0)

/// The identity table drops what died: every round hashes a thousand objects that are garbage at
/// once. A table that held every object it was asked about would grow by all of them (a small heap
/// runs out of room); the objects that stay keep their hash through the collections.
let physicalHashTransientBench (iterations: int) : int64 =
    let held = ResizeArray<Holder>()
    for i in 0 .. 99 do held.Add { Id = i; Data = Array.create 2 i }
    let first = ResizeArray<int>()
    for h in held do first.Add(LanguagePrimitives.PhysicalHash h)
    let mutable sum = 0L
    for round in 1 .. iterations do
        for k in 0 .. 999 do
            let transient = { Id = k; Data = [| round; k |] }
            sum <- sum + int64 (LanguagePrimitives.PhysicalHash transient >>> 31)
        let i = round % held.Count
        if LanguagePrimitives.PhysicalHash held.[i] <> first.[i] then sum <- sum + 1000000L
        sum <- sum + 1L
    sum

/// A class instance as a key: reference identity, through collections.
type private Node(id: int) =
    member _.Id = id

let dictionaryClassKeysBench (iterations: int) : int64 =
    let nodes = Array.init 3000 (fun i -> Node i)
    let d = Dictionary<Node, int>()
    for n in nodes do d.[n] <- n.Id * 2
    let mutable sum = 0L
    for round in 1 .. iterations do
        let junk = Array.init 3000 (fun i -> [ i; round ])
        sum <- sum + int64 (List.length junk.[round % 3000])
        let n = nodes.[round % 3000]
        sum <- sum + int64 d.[n]
        if d.ContainsKey(Node 0) then sum <- sum + 1000000L
    sum

let setBigBench (iterations: int) : int64 =
    let mutable s = Set.empty
    let n = 30000
    for i in 0 .. n - 1 do s <- Set.add (i * 7919 % 100003) s
    let mutable sum = int64 (Set.count s)
    for round in 1 .. iterations do
        let x = round * 31 % 100003
        if Set.contains x s then sum <- sum + 1L
        let t = Set.remove x (Set.add x s)
        if Set.count t = Set.count s then sum <- sum + 3L
    sum <- mix sum (int64 (Set.minElement s))
    sum <- mix sum (int64 (Set.maxElement s))
    for x in s do sum <- mix sum (int64 x)
    sum

let setOpsBench (iterations: int) : int64 =
    let mutable sum = 0L
    for round in 1 .. iterations do
        let a = set [ for i in 0 .. 60 -> (i * 13 + round) % 97 ]
        let b = Set.ofList [ for i in 0 .. 40 -> (i * 17) % 89 ]
        for x in Set.union a b do sum <- mix sum (int64 x)
        for x in Set.intersect a b do sum <- mix sum (int64 x)
        for x in Set.difference a b do sum <- mix sum (int64 x)
        for x in Set.filter (fun x -> x % 2 = 0) a do sum <- mix sum (int64 x)
        for x in Set.map (fun x -> x / 3) a do sum <- mix sum (int64 x)
        sum <- mix sum (Set.fold (fun acc x -> acc + int64 x) 0L a)
        if Set.isSubset (Set.intersect a b) a then sum <- sum + 1L
        if a = Set.ofList (Set.toList a |> List.rev) then sum <- sum + 1L
        if compare a b < 0 then sum <- sum + 1L
        sum <- mix sum (int64 (hash a = hash (Set.ofArray (Set.toArray a)) |> fun b -> if b then 5 else 6))
        sum <- mix sum (int64 (Seq.sum a))
        sum <- mix sum (int64 (Seq.length (a :> seq<int>)))
    sum

let private seqTotal (xs: seq<int>) = Seq.sum xs

let setAsSeqBench (iterations: int) : int64 =
    let mutable sum = 0L
    for round in 1 .. iterations do
        let a = Set.ofList [ round; 2; 3; round + 5 ]
        let viaLet: seq<int> = upcast a
        sum <- mix sum (int64 (seqTotal a))
        sum <- mix sum (int64 (Seq.length viaLet))
        let d = Dictionary<int, int>()
        d.[round] <- 1
        let h = HashSet<int>(a)
        sum <- mix sum (int64 (seqTotal h))
        sum <- mix sum (int64 (Seq.length d))
    sum

let mapBigBench (iterations: int) : int64 =
    let mutable m = Map.empty
    let n = 30000
    for i in 0 .. n - 1 do m <- Map.add ("k" + string (i * 7919 % 100003)) i m
    let mutable sum = int64 (Map.count m)
    for round in 1 .. iterations do
        let key = "k" + string (round * 31 % 100003)
        match Map.tryFind key m with
        | Some v -> sum <- sum + int64 v
        | None -> sum <- sum + 1L
        let t = Map.remove key m
        if t.Count = m.Count then sum <- sum + 3L
    for KeyValue(k, v) in m do sum <- mix sum (int64 k.Length + int64 v)
    sum

let mapOpsBench (iterations: int) : int64 =
    let mutable sum = 0L
    for round in 1 .. iterations do
        let m = Map.ofList [ for i in 0 .. 50 -> (i * 11 + round) % 67, i ]
        for KeyValue(k, v) in Map.filter (fun k _ -> k % 3 = 0) m do sum <- mix sum (int64 k + int64 v)
        for KeyValue(k, v) in Map.map (fun k v -> k + v) m do sum <- mix sum (int64 k * 5L + int64 v)
        sum <- mix sum (Map.fold (fun acc k v -> acc * 3L + int64 k - int64 v) 0L m)
        for (k, v) in Map.toList m do sum <- mix sum (int64 k - int64 v)
        for (k, v) in Map.toArray m do sum <- mix sum (int64 k + int64 v)
        let changed = Map.change 5 (fun o -> match o with Some v -> Some(v + 1) | None -> Some 100) m
        sum <- mix sum (int64 changed.[5])
        let gone = Map.change 5 (fun _ -> None) changed
        if gone.ContainsKey 5 then sum <- sum + 1L
        if Map.exists (fun k v -> k = v) m then sum <- sum + 1L
        if Map.forall (fun k _ -> k >= 0) m then sum <- sum + 1L
        if m = Map.ofList (Map.toList m |> List.rev) then sum <- sum + 1L
        if compare m gone > 0 then sum <- sum + 1L
        try
            sum <- sum + int64 (Map.find 1000 m)
        with :? KeyNotFoundException -> sum <- sum + 9L
    sum

/// Stopwatch: time does not run backwards, and a stopped watch stands still.
let stopwatchBench (iterations: int) : int64 =
    let sw = Diagnostics.Stopwatch.StartNew()
    let mutable sum = 0L
    let mutable last = 0L
    for i in 1 .. iterations do
        let now = sw.ElapsedMilliseconds
        if now >= last then sum <- sum + 1L
        last <- now
    sw.Stop()
    let stopped = sw.ElapsedMilliseconds
    if stopped = sw.ElapsedMilliseconds then sum <- sum + 1L
    if sw.IsRunning then sum <- sum + 1000000L
    sw.Restart()
    if sw.IsRunning then sum <- sum + 1L
    if sw.ElapsedMilliseconds < stopped + 60000L then sum <- sum + 1L
    if Diagnostics.Stopwatch.GetTimestamp() > 0L then sum <- sum + 1L
    sum

/// A record that happens to share its name with the DOM harness's shared record is an ordinary one.
type private DomNode = { Tag: string; mutable Width: int; Children: DomNode list }

let recordNamedDomNodeBench (iterations: int) : int64 =
    let mutable sum = 0L
    for i in 1 .. iterations do
        let leaf = { Tag = "b"; Width = i; Children = [] }
        let parent = { Tag = "div"; Width = 2; Children = [ leaf; leaf ] }
        parent.Width <- parent.Width + 1
        if parent = { parent with Width = 3 } then sum <- sum + 1L
        sum <- sum + int64 parent.Width + int64 (List.sumBy (fun c -> c.Width) parent.Children)
    sum

/// The library surface the rendering engine's layout needs (render-fixes found these refusals one
/// at a time on IncrementalLayout): option operations, String.replicate, the StringBuilder indexer
/// and length, comparer-taking constructors whose comparer is the table's own equality, the
/// Stopwatch frequency, Seq.toList.
type private Box(id: int) =
    member _.Id = id

let renderSurfaceBench (iterations: int) : int64 =
    let mutable sum = 0L
    let boxes = Array.init 20 (fun i -> Box i)
    for i in 1 .. iterations do
        let some = if i % 3 = 0 then None else Some i
        if some |> Option.forall (fun v -> v % 2 = 0) then sum <- sum + 1L
        if some |> Option.exists (fun v -> v > 5) then sum <- sum + 2L
        some |> Option.iter (fun v -> sum <- sum + int64 v)
        sum <- sum + int64 (Option.count some) + (match Option.filter (fun v -> v % 4 = 1) some with Some v -> int64 v * 7L | None -> 3L)
        sum <- sum + int64 (String.replicate (i % 4) "ab").Length
        let sb = System.Text.StringBuilder()
        sb.Append("ab-").Append(i).Append('c') |> ignore
        if sb.Length > 0 && sb.[sb.Length - 1] <> '-' then sum <- sum + int64 sb.[2] + int64 sb.Length
        let byRef = Dictionary<obj, bool>(HashIdentity.Reference)
        byRef.[boxes.[i % 20]] <- true
        byRef.[boxes.[(i + 1) % 20]] <- false
        if byRef.ContainsKey(boxes.[i % 20]) && not (byRef.ContainsKey(Box 0)) then sum <- sum + 5L
        let ordinal = Dictionary<string, int>(StringComparer.Ordinal)
        ordinal.["a" + string (i % 3)] <- i
        sum <- sum + int64 ordinal.Count
        sum <- sum + (Diagnostics.Stopwatch.Frequency / 1000000000L)
        sum <- sum + int64 (Seq.toList (seq { 1 .. i % 5 }) |> List.length)
    sum

/// A key type with its own equality and hash: tables and `=` use them (the user's Equals tests its
/// argument with `:? T`, decided because the lowering only ever passes a T).
[<CustomEquality; NoComparison>]
type private CaseInsensitiveName =
    { Name: string; Weight: int }
    override this.Equals(other: obj) =
        match other with
        | :? CaseInsensitiveName as o -> this.Name.ToLowerInvariant() = o.Name.ToLowerInvariant()
        | _ -> false
    override this.GetHashCode() = System.HashCode.Combine(this.Name.ToLowerInvariant().Length, this.Name.ToLowerInvariant())

/// The string and builder overloads the layout engine uses.
let stringOverloadsBench (iterations: int) : int64 =
    let mutable sum = 0L
    let d = Dictionary<CaseInsensitiveName, int>()
    for i in 1 .. iterations do
        let s = "  ((12px%)) " + string i
        sum <- mix sum (int64 (s.Trim().TrimStart('(').TrimEnd([| '0'; '1'; '5' |])).Length)
        sum <- mix sum (int64 (s.TrimEnd().Length + s.TrimStart().Length))
        sum <- mix sum (int64 ("abc".Insert(1, "XY")).Length + int64 ("abcdef".Remove(2)).Length + int64 ("abcdef".Remove(1, 3)).[1])
        if "Tag".Equals("tAG", StringComparison.OrdinalIgnoreCase) then sum <- sum + 1L
        if "Tag".Equals("Tag") then sum <- sum + 2L
        if ("file.PNG").EndsWith(".png", StringComparison.OrdinalIgnoreCase) then sum <- sum + 3L
        if ("file.PNG").StartsWith("FILE", StringComparison.Ordinal) then sum <- sum + 100L
        sum <- mix sum (int64 ("a-b-c".IndexOf("B", StringComparison.OrdinalIgnoreCase)))
        sum <- mix sum (int64 (Byte.Parse("ff", Globalization.NumberStyles.HexNumber)) + int64 (Byte.Parse("12")))
        sum <- mix sum (int64 (String.map (fun c -> if c = 'a' then 'b' else c) "banana").[1])
        let sb = Text.StringBuilder()
        sb.Append('x', i % 4).Append("|") |> ignore
        sum <- mix sum (int64 sb.Length)
        d.[{ Name = (if i % 2 = 0 then "Key" else "KEY"); Weight = i }] <- i
        if { Name = "a"; Weight = 1 } = { Name = "A"; Weight = 2 } then sum <- sum + 5L
        try
            sum <- sum + int64 ("abc".Remove(5)).Length
        with :? ArgumentOutOfRangeException -> sum <- sum + 7L
        let sorted = SortedSet<int>()
        for x in [ i % 7; 3; i % 5; 3 ] do sorted.Add x |> ignore
        if sorted.Remove 3 then sum <- sum + 11L
        for x in sorted do sum <- mix sum (int64 x)
        sum <- mix sum (int64 sorted.Count + (if sorted.Contains 2 then 13L else 0L))
        let part = Text.StringBuilder()
        part.Append("abcdef", 2, 3) |> ignore
        // .NET's text of a double: fixed from 1e-4 to below 1e17, the exponent form ("1E-07",
        // "1.5E+20") outside, -0 kept; the same through string, ToString() and ToString(invariant).
        for x in [ float i * 1.5; 1e20 * float i * 1.5; -0.25 / float i; 1e-7; 1e-6 * float i; 0.00012; 1e15 * float i
                   123456789012345.0; 1e16; 1e17; 123456789012345678.0; 0.0001; 1e-5 * float i
                   -0.0; 0.0; nan; infinity; -infinity; 5e-324; 1.7976931348623157e308 ] do
            let text = x.ToString(Globalization.CultureInfo.InvariantCulture) + "|" + string x + "|" + x.ToString()
            for c in text do sum <- mix sum (int64 c)
        sum <- mix sum (int64 (part.ToString()).[0] + int64 ("x-LIGHT-dark(".IndexOf("light-", 1, StringComparison.OrdinalIgnoreCase)))
    sum + int64 d.Count * 1000L

/// Large F# arrays allocated late in a nursery (docs/HEAP-LAYOUTS.md, finding F2): the array
/// allocators bumped the allocation pointer by up to 256 KB with no limit check, four times the
/// nursery reserve, so an array that started just below the limit was written past the end of
/// the nursery. Small allocations of a varying size put the allocation pointer at a different
/// place before each array; a ring of the last arrays stays live across collections.
let arrayLargeLateNurseryBench (iterations: int) : int64 =
    let mutable sum = 0L
    let ints = Array.create 4 ([||] : int[])
    let refs = Array.create 4 ([||] : string[])
    let bytes = Array.create 4 ([||] : byte[])
    for round in 1 .. iterations do
        let mutable junk = []
        for i in 0 .. (round * 37) % 500 do junk <- string i :: junk
        let n = 60000 + round % 3000
        let a : int[] = Array.zeroCreate n
        a.[0] <- round
        a.[n - 1] <- round * 3
        let s : string[] = Array.zeroCreate n
        s.[n - 1] <- string round
        let b : byte[] = Array.zeroCreate (n + 2000)
        b.[b.Length - 1] <- byte round
        let k = round % 4
        ints.[k] <- a
        refs.[k] <- s
        bytes.[k] <- b
        for j in 0 .. 3 do
            let x = ints.[j]
            if x.Length > 0 then sum <- mix sum (int64 x.[0] + int64 x.[x.Length - 1] + int64 x.Length)
            let y = refs.[j]
            if y.Length > 0 then sum <- mix sum (int64 y.[y.Length - 1].Length + int64 y.Length)
            let z = bytes.[j]
            if z.Length > 0 then sum <- mix sum (int64 z.[z.Length - 1] + int64 z.Length)
        sum <- mix sum (int64 (List.length junk))
    sum

// F# arrays are storage blocks with a 32-bit length (docs/HEAP-LAYOUTS.md, step 2): a slots
// block for elements the collector traces, a bytes block for raw scalars and bytes. They used to
// be records with a 16-bit length and stopped at 65,534 elements.

let private arrayBoundarySizes = [ 0; 1; 65533; 65534; 65535; 1000000 ]

/// Allocation, the first and last element written and read, the length, and the exception of an
/// index past either end, for every element kind at the boundary sizes.
let arrayBoundaryBench (iterations: int) : int64 =
    let mutable sum = 0L
    for round in 1 .. iterations do
        for n in arrayBoundarySizes do
            let ints : int[] = Array.zeroCreate n
            let strings : string[] = Array.zeroCreate n
            let bytes : byte[] = Array.zeroCreate n
            let chars : char[] = Array.zeroCreate n
            let longs : int64[] = Array.zeroCreate n
            let floats : float[] = Array.zeroCreate n
            let bools : bool[] = Array.zeroCreate n
            sum <- mix sum (int64 (ints.Length + strings.Length + bytes.Length + chars.Length + longs.Length + floats.Length + bools.Length))
            if n > 0 then
                ints.[0] <- round + 7
                ints.[n - 1] <- n + round
                strings.[0] <- "first"
                strings.[n - 1] <- string (n + round)
                bytes.[0] <- byte (round + 1)
                bytes.[n - 1] <- byte (n % 251)
                chars.[0] <- 'a'
                chars.[n - 1] <- char (65 + n % 26)
                longs.[0] <- (int64 round <<< 40) + 5L
                longs.[n - 1] <- -(int64 n <<< 33)
                floats.[0] <- 1.5 * float round
                floats.[n - 1] <- float n / 3.0
                bools.[n - 1] <- true
                sum <- mix sum (int64 ints.[0] + int64 ints.[n - 1] + int64 ints.[n / 2])
                sum <- mix sum (int64 strings.[0].Length + int64 strings.[n - 1].Length + int64 strings.[n - 1].[0])
                sum <- mix sum (int64 bytes.[0] + int64 bytes.[n - 1] + int64 bytes.[n / 2])
                sum <- mix sum (int64 chars.[0] + int64 chars.[n - 1])
                sum <- mix sum (longs.[0] + longs.[n - 1])
                sum <- mix sum (int64 (floats.[0] * 1000.0) + int64 (floats.[n - 1] * 1000.0))
                sum <- mix sum ((if bools.[n - 1] then 3L else 5L) + (if bools.[0] && n > 1 then 7L else 11L))
            try sum <- mix sum (int64 ints.[n]) with :? IndexOutOfRangeException -> sum <- mix sum 13L
            try strings.[n] <- "past" with :? IndexOutOfRangeException -> sum <- mix sum 17L
            try sum <- mix sum (int64 bytes.[n]) with :? IndexOutOfRangeException -> sum <- mix sum 19L
            try bytes.[-1] <- 1uy with :? IndexOutOfRangeException -> sum <- mix sum 23L
            try longs.[n] <- 1L with :? IndexOutOfRangeException -> sum <- mix sum 29L
            try sum <- mix sum (int64 chars.[-1]) with :? IndexOutOfRangeException -> sum <- mix sum 31L
            try floats.[n] <- 1.0 with :? IndexOutOfRangeException -> sum <- mix sum 37L
        // Arrays built by the library past the old limit.
        let squares = Array.init 70000 (fun i -> i * round)
        let doubled = Array.map (fun x -> int64 x * 2L) squares
        let joined = Array.append squares (Array.create 40000 round)
        let words = Array.init 100000 (fun i -> if i % 1000 = 0 then string i else "")
        let text = String(Array.init 100000 (fun i -> char (97 + (i + round) % 26)))
        let copy = Array.copy joined
        copy.[copy.Length - 1] <- -1
        let slice = Array.sub joined 65000 1000
        sum <- mix sum (Array.fold (fun acc x -> acc + int64 x) 0L squares)
        sum <- mix sum (doubled.[69999] + int64 doubled.Length)
        sum <- mix sum (int64 joined.Length + int64 joined.[109999] + int64 joined.[69999])
        sum <- mix sum (int64 (Array.sumBy (fun (w: string) -> w.Length) words))
        sum <- mix sum (int64 text.Length + int64 text.[99999] + int64 (text.IndexOf "xyz"))
        sum <- mix sum (int64 copy.[copy.Length - 1] + int64 joined.[joined.Length - 1] + int64 (Array.sum slice))
    sum

/// Arrays larger than the nursery (16 MB): allocated in old space, written and read across
/// collections.
let arrayLargerThanNurseryBench (iterations: int) : int64 =
    let mutable sum = 0L
    for round in 1 .. iterations do
        let ints : int[] = Array.zeroCreate 6000000
        let strings : string[] = Array.zeroCreate 5000000
        let bytes : byte[] = Array.zeroCreate 20000000
        for i in 0 .. 5999 do
            ints.[i * 1000 + 999] <- i + round
            strings.[i * 833] <- string (i * round)
            bytes.[i * 3333 + 1] <- byte (i + round)
        // Garbage, so that collections run while the arrays are live.
        let mutable junk = []
        for i in 0 .. 200000 do junk <- (i, string i) :: junk
        for i in 0 .. 5999 do
            sum <- mix sum (int64 ints.[i * 1000 + 999] + int64 strings.[i * 833].Length + int64 bytes.[i * 3333 + 1])
        sum <- mix sum (int64 ints.Length + int64 strings.Length + int64 bytes.Length + int64 (List.length junk))
    sum

/// Young strings stored into an old-space slots block (the write barrier marks the cards), then
/// nursery collections: the dirty-card scan of a large block must find and update every one.
let arrayOldToYoungStoresBench (iterations: int) : int64 =
    let mutable sum = 0L
    let big : string[] = Array.zeroCreate 5000000
    for round in 1 .. iterations do
        for k in 0 .. 1999 do
            big.[(k * 2477 + round * 7919) % big.Length] <- string (k + round * 3) + "!"
        let mutable junk = []
        for i in 0 .. 100000 do junk <- string i :: junk
        for k in 0 .. 1999 do
            let s = big.[(k * 2477 + round * 7919) % big.Length]
            sum <- mix sum (int64 s.Length + int64 s.[0])
        sum <- mix sum (int64 (List.length junk))
    let mutable filled = 0L
    for i in 0 .. big.Length - 1 do
        if not (String.IsNullOrEmpty big.[i]) then filled <- filled + 1L
    mix sum filled
