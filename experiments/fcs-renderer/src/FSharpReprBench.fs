/// INTEGER REPRESENTATION CELLS. GENERATED (see the note at the end of the file) - one function
/// per (integer type x container): every F# integer type, with boundary values, stored in and
/// read back from every place the compiled engine can put a value.
///
/// Why this exists: the typed front-end kept only 29 bits of a signed int in a record / union /
/// class field, 32 bits of an int64 in a list cell, closure capture or module-level value, and
/// nothing in the sweep noticed, because no row used a value with a high bit set. Each `cell*`
/// function below is `int -> int64` and is checked against .NET by
/// experiments/fcs-renderer/repr-table.sh (one table entry per function); the `repr*Bench`
/// functions at the end sum a container's cells over all eight types and are sweep rows
/// (group `repr` in sweep-rows.tsv).
///
/// Self-contained: opens nothing but System and System.Collections.Generic.
module Browser.FSharpReprBench

open System
open System.Collections.Generic

let private mix (acc: int64) (v: int64) : int64 = acc * 31L + v + 1L

/// The harness finds this module by this type (reflection needs a type to start from).
type ReprModuleMarker = class end

type GBox<'T> = { Item: 'T; Count: int }
type GPair<'A, 'B> = { First: 'A; Second: 'B }
type GUn<'T> =
    | GSome of 'T * int
    | GNone

let private gbox (x: 'T) (n: int) : GBox<'T> = { Item = x; Count = n }
let private gunbox (b: GBox<'T>) : 'T = b.Item
let private gpair (a: 'A) (b: 'B) : GPair<'A, 'B> = { First = a; Second = b }
let private gun (x: 'T) (n: int) : GUn<'T> = if n % 4 = 3 then GNone else GSome(x, n)
let private gid (x: 'T) : 'T = x
let private gfirst (p: 'A * 'B) : 'A = fst p


// ---------------------------------------------------------------------------
// sbyte
// ---------------------------------------------------------------------------

let private pickI8 (k: int) : sbyte =
    if k = 0 then -128y
    elif k = 1 then 127y
    elif k = 2 then -1y
    elif k = 3 then 0y
    elif k = 4 then 100y
    elif k = 5 then -100y
    else 1y

let private top0I8 : sbyte = -128y
let private top1I8 : sbyte = 127y
let private top2I8 : sbyte = -1y
let private top3I8 : sbyte = 0y
let private top4I8 : sbyte = 100y
let private top5I8 : sbyte = -100y
let private top6I8 : sbyte = 1y
let mutable private topMutI8 : sbyte = -128y
let private topArrI8 : sbyte[] = [| -128y; 127y; -1y; 0y; 100y; -100y; 1y |]
let private topListI8 : sbyte list = [ -128y; 127y; -1y; 0y; 100y; -100y; 1y ]
let private topComputedI8 : sbyte = pickI8 2


type RecAI8 = { A: int; V: sbyte; Z: string }
type RecMI8 = { mutable M: sbyte; Tail: int }
let private mkRecAI8 (i: int) (v: sbyte) : RecAI8 = { A = i; V = v; Z = "z" }
let private mkRecMI8 (i: int) (v: sbyte) : RecMI8 = { M = v; Tail = i }
let private readRecAI8 (r: RecAI8) : int64 = int64 r.V * 3L + int64 r.A + int64 r.Z.Length

let cellRecordI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let r = mkRecAI8 i v
        let m = mkRecMI8 i v
        acc <- mix acc (readRecAI8 r)
        acc <- mix acc (int64 m.M)
        m.M <- w
        acc <- mix acc (int64 m.M + int64 m.Tail)
        let r2 = { r with A = i + 1 }
        acc <- mix acc (int64 r2.V + int64 r2.A)
        i <- i + 1
    acc


type UnI8 =
    | UnAI8 of sbyte
    | UnBI8 of int * sbyte * string
    | UnCI8
    | UnDI8 of first: sbyte * second: sbyte
let private mkUnI8 (i: int) (v: sbyte) (w: sbyte) : UnI8 =
    if i % 4 = 0 then UnAI8 v
    elif i % 4 = 1 then UnBI8(i, v, "u")
    elif i % 4 = 2 then UnCI8
    else UnDI8(v, w)
let private readUnI8 (u: UnI8) : int64 =
    match u with
    | UnAI8 x -> int64 x
    | UnBI8(n, x, s) -> int64 x * 5L + int64 n + int64 s.Length
    | UnCI8 -> 17L
    | UnDI8(a, b) -> int64 a * 7L + int64 b

let cellUnionI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (readUnI8 (mkUnI8 i v w))
        acc <- mix acc (readUnI8 (mkUnI8 (i + 1) w v))
        i <- i + 1
    acc


type ClsI8(seed: sbyte, label: string) =
    let mutable cur = seed
    member _.Seed = seed
    member _.Cur
        with get () = cur
        and set (x: sbyte) = cur <- x
    member _.Label = label
    member _.Swap(x: sbyte) : sbyte =
        let old = cur
        cur <- x
        old

let cellClassI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let c = ClsI8(v, "c")
        acc <- mix acc (int64 c.Seed)
        acc <- mix acc (int64 (c.Swap w))
        acc <- mix acc (int64 c.Cur)
        c.Cur <- v
        acc <- mix acc (int64 c.Cur + int64 c.Label.Length)
        i <- i + 1
    acc


let private mkTupI8 (i: int) (v: sbyte) (w: sbyte) : int * sbyte * string * sbyte = (i, v, "t", w)
let private readTupI8 (t: int * sbyte * string * sbyte) : int64 =
    let (n, a, s, b) = t
    int64 a * 3L + int64 b + int64 n + int64 s.Length
let private swapPairI8 (p: sbyte * sbyte) : sbyte * sbyte = (snd p, fst p)

let cellTupleI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (readTupI8 (mkTupI8 i v w))
        let (a, b) = swapPairI8 (v, w)
        acc <- mix acc (int64 a * 3L + int64 b)
        i <- i + 1
    acc


let private mkListI8 (v: sbyte) (w: sbyte) : sbyte list = [ v; w; v ]
let rec private sumListI8 (xs: sbyte list) (acc: int64) : int64 =
    match xs with
    | [] -> acc
    | x :: rest -> sumListI8 rest (mix acc (int64 x))

let cellListI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let xs = mkListI8 v w
        acc <- sumListI8 xs acc
        acc <- sumListI8 (List.rev xs) acc
        acc <- sumListI8 (List.map (fun x -> x) xs) acc
        acc <- mix acc (int64 (List.head xs))
        acc <- sumListI8 (xs @ [ w ]) acc
        acc <- List.fold (fun a x -> mix a (int64 x)) acc xs
        acc <- sumListI8 (List.filter (fun x -> x = w) xs) acc
        for x in xs do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkArrI8 (v: sbyte) (w: sbyte) : sbyte[] =
    let a = Array.zeroCreate<sbyte> 4
    a.[0] <- v
    a.[1] <- w
    a.[3] <- v
    a

let cellArrayI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let a = mkArrI8 v w
        let mutable j = 0
        while j < a.Length do
            acc <- mix acc (int64 a.[j])
            j <- j + 1
        let b = [| w; v |]
        acc <- mix acc (int64 b.[0] * 3L + int64 b.[1])
        let c = Array.map (fun x -> x) a
        acc <- mix acc (int64 c.[1])
        let d = Array.create 3 v
        acc <- mix acc (int64 d.[2])
        let e = Array.init 3 (fun k -> if k = 1 then v else w)
        acc <- mix acc (int64 e.[1] * 3L + int64 e.[2])
        for x in a do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkOptI8 (i: int) (v: sbyte) : sbyte option = if i % 5 = 4 then None else Some v
let private readOptI8 (o: sbyte option) : int64 =
    match o with
    | Some x -> int64 x
    | None -> 23L

let cellOptionI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (readOptI8 (mkOptI8 i v))
        let o2 = Option.map (fun x -> x) (mkOptI8 i w)
        acc <- mix acc (readOptI8 o2)
        acc <- mix acc (int64 (defaultArg (mkOptI8 i v) w))
        acc <- mix acc (if (mkOptI8 i v).IsSome then 1L else 0L)
        i <- i + 1
    acc


let private mkVOptI8 (i: int) (v: sbyte) : sbyte voption = if i % 5 = 4 then ValueNone else ValueSome v
let private readVOptI8 (o: sbyte voption) : int64 =
    match o with
    | ValueSome x -> int64 x
    | ValueNone -> 23L

let cellVOptionI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (readVOptI8 (mkVOptI8 i v))
        acc <- mix acc (readVOptI8 (mkVOptI8 (i + 1) w))
        i <- i + 1
    acc


let private mkResI8 (i: int) (v: sbyte) (w: sbyte) : Result<sbyte, sbyte> = if i % 3 = 0 then Error w else Ok v
let private readResI8 (r: Result<sbyte, sbyte>) : int64 =
    match r with
    | Ok x -> int64 x
    | Error y -> int64 y * 3L

let cellResultI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (readResI8 (mkResI8 i v w))
        acc <- mix acc (readResI8 (mkResI8 (i + 1) w v))
        i <- i + 1
    acc


let private applyFnI8 (f: int -> sbyte) (n: int) : sbyte = f n
let private makeChooserI8 (v: sbyte) (w: sbyte) : int -> sbyte = fun n -> if n % 2 = 0 then v else w

let cellClosureI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let f = makeChooserI8 v w
        acc <- mix acc (int64 (applyFnI8 f i))
        acc <- mix acc (int64 (applyFnI8 f (i + 1)))
        let g = fun (n: int) -> if n % 3 = 0 then v else w
        acc <- mix acc (int64 (applyFnI8 g i))
        acc <- mix acc (int64 (applyFnI8 g (i + 1)))
        i <- i + 1
    acc


let private runTwiceI8 (f: unit -> unit) : unit =
    f ()
    f ()
    f ()

let cellRefCellI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let mutable m = v
        let step = fun () -> m <- (if m = v then w else v)
        runTwiceI8 step
        acc <- mix acc (int64 m)
        m <- w
        runTwiceI8 step
        acc <- mix acc (int64 m)
        i <- i + 1
    acc


let cellTopLevelI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let k = i % 7
        let t =
            if k = 0 then top0I8
            elif k = 1 then top1I8
            elif k = 2 then top2I8
            elif k = 3 then top3I8
            elif k = 4 then top4I8
            elif k = 5 then top5I8
            else top6I8
        acc <- mix acc (int64 t)
        topMutI8 <- t
        acc <- mix acc (int64 topMutI8)
        acc <- mix acc (int64 topArrI8.[k])
        acc <- mix acc (int64 (List.item k topListI8))
        acc <- mix acc (int64 topComputedI8)
        i <- i + 1
    acc


let rec private passI8 (n: int) (x: sbyte) (pad: string) (y: sbyte) : sbyte =
    if n <= 0 then (if pad.Length > 0 then x else y) else passI8 (n - 1) y pad x
let private manyI8 (a: sbyte) (b: sbyte) (c: sbyte) (d: sbyte) (e: sbyte) (f: sbyte) (g: sbyte) (h: sbyte) (k: int) : sbyte =
    if k % 8 = 0 then a elif k % 8 = 1 then b elif k % 8 = 2 then c elif k % 8 = 3 then d
    elif k % 8 = 4 then e elif k % 8 = 5 then f elif k % 8 = 6 then g else h

let cellFunArgI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (int64 (passI8 (i % 3) v "p" w))
        acc <- mix acc (int64 (manyI8 v w w v v v w w i))
        acc <- mix acc (int64 (manyI8 w v v w w w v v (i + 5)))
        i <- i + 1
    acc


let cellMapKeyI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let m = Map.ofList [ (v, i); (w, i + 1) ]
        acc <- mix acc (match Map.tryFind v m with Some n -> int64 n | None -> -1L)
        acc <- mix acc (if Map.containsKey w m then 1L else 0L)
        let x = pickI8 ((i + 5) % 7)
        acc <- mix acc (if Map.containsKey x m then 1L else 0L)
        let m2 = Map.add x 99 m
        acc <- mix acc (int64 (Map.find x m2))
        acc <- mix acc (int64 (Map.count m2))
        i <- i + 1
    acc


let cellMapValI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let m = Map.ofList [ (i, v); (i + 1, w) ]
        acc <- mix acc (int64 (Map.find i m))
        acc <- mix acc (match Map.tryFind (i + 1) m with Some x -> int64 x | None -> -1L)
        let m2 = Map.add (i + 2) v m
        acc <- mix acc (int64 (Map.find (i + 2) m2))
        i <- i + 1
    acc


let cellMapOrderI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let x = pickI8 ((i + 5) % 7)
        let m = Map.ofList [ (v, 1); (w, 2); (x, 3) ]
        acc <- Map.fold (fun a k n -> mix a (int64 k + int64 n)) acc m
        for KeyValue(k, n) in m do
            acc <- mix acc (int64 k * 3L + int64 n)
        acc <- List.fold (fun a (k, n) -> mix a (int64 k + int64 n)) acc (Map.toList m)
        i <- i + 1
    acc


let cellSetI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let x = pickI8 ((i + 5) % 7)
        let s = Set.ofList [ v; w; v ]
        acc <- mix acc (if Set.contains v s then 1L else 0L)
        acc <- mix acc (if Set.contains x s then 1L else 0L)
        acc <- mix acc (int64 (Set.count s))
        let s2 = Set.add x s
        acc <- mix acc (int64 (Set.count s2))
        acc <- mix acc (if Set.contains x s2 then 1L else 0L)
        i <- i + 1
    acc


let cellSetOrderI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let x = pickI8 ((i + 5) % 7)
        let s = Set.ofList [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (Set.toList s)
        acc <- mix acc (int64 (Set.minElement s))
        acc <- mix acc (int64 (Set.maxElement s))
        for k in s do
            acc <- mix acc (int64 k * 3L)
        i <- i + 1
    acc


let cellDictKeyI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let d = Dictionary<sbyte, int>()
        d.[v] <- i
        d.[w] <- i + 1
        let x = pickI8 ((i + 5) % 7)
        acc <- mix acc (int64 d.[w])
        let found =
            match d.TryGetValue v with
            | true, n -> int64 n
            | _ -> -1L
        acc <- mix acc found
        acc <- mix acc (if d.ContainsKey x then 1L else 0L)
        acc <- mix acc (int64 d.Count)
        i <- i + 1
    acc


let cellDictValI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let d = Dictionary<int, sbyte>()
        d.[i] <- v
        d.[i + 1] <- w
        acc <- mix acc (int64 d.[i])
        let found =
            match d.TryGetValue(i + 1) with
            | true, x -> int64 x
            | _ -> -1L
        acc <- mix acc found
        d.[i] <- w
        acc <- mix acc (int64 d.[i])
        i <- i + 1
    acc


let cellResizeArrayI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let ra = ResizeArray<sbyte>()
        ra.Add v
        ra.Add w
        ra.Add v
        acc <- mix acc (int64 ra.[0] * 3L + int64 ra.[1])
        ra.[2] <- w
        acc <- mix acc (int64 ra.[2] + int64 ra.Count)
        for x in ra do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let cellHashSetI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let hs = HashSet<sbyte>()
        acc <- mix acc (if hs.Add v then 1L else 0L)
        acc <- mix acc (if hs.Add w then 1L else 0L)
        acc <- mix acc (if hs.Add v then 1L else 0L)
        let x = pickI8 ((i + 5) % 7)
        acc <- mix acc (if hs.Contains x then 1L else 0L)
        acc <- mix acc (int64 hs.Count)
        i <- i + 1
    acc


let cellStackI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let st = Stack<sbyte>()
        st.Push v
        st.Push w
        acc <- mix acc (int64 (st.Peek()))
        acc <- mix acc (int64 (st.Pop()) * 3L + int64 (st.Pop()) + int64 st.Count)
        i <- i + 1
    acc


let private mkAnonI8 (i: int) (v: sbyte) (w: sbyte) : {| A: int; V: sbyte; W: sbyte |} = {| A = i; V = v; W = w |}

let cellAnonRecI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let r = mkAnonI8 i v w
        acc <- mix acc (int64 r.V * 3L + int64 r.W + int64 r.A)
        i <- i + 1
    acc


let cellGenericI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let b = gbox v i
        acc <- mix acc (int64 (gunbox b) + int64 b.Count)
        let p = gpair v "s"
        let q = gpair w v
        acc <- mix acc (int64 p.First + int64 p.Second.Length)
        acc <- mix acc (int64 q.Second * 3L + int64 q.First)
        let unpacked =
            match gun v i with
            | GSome(x, n) -> int64 x + int64 n
            | GNone -> 5L
        acc <- mix acc unpacked
        acc <- mix acc (int64 (gid w))
        acc <- mix acc (int64 (gfirst (v, "g")))
        i <- i + 1
    acc


let cellLazyI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let l = lazy (if i % 2 = 0 then v else w)
        acc <- mix acc (int64 l.Value)
        acc <- mix acc (int64 (l.Force()))
        i <- i + 1
    acc


let private riskyI8 (i: int) (v: sbyte) : sbyte = if i % 3 = 0 then failwith "boom" else v

let cellTryWithI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let r =
            try
                riskyI8 i v
            with _ ->
                w
        acc <- mix acc (int64 r)
        i <- i + 1
    acc


type OuterI8 = { Items: sbyte[]; Pairs: (sbyte * string) list; Opt: sbyte option; Inner: NestInI8 }
and NestInI8 = { Deep: sbyte; Name: string }
let private mkOuterI8 (v: sbyte) (w: sbyte) : OuterI8 =
    { Items = [| v; w |]; Pairs = [ (w, "a"); (v, "bc") ]; Opt = Some w; Inner = { Deep = v; Name = "n" } }

let cellNestedI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let o = mkOuterI8 v w
        acc <- mix acc (int64 o.Items.[0] * 3L + int64 o.Items.[1])
        for (x, s) in o.Pairs do
            acc <- mix acc (int64 x + int64 s.Length)
        acc <- mix acc (match o.Opt with Some x -> int64 x | None -> 0L)
        acc <- mix acc (int64 o.Inner.Deep)
        let opts = [ Some v; None; Some w ]
        for o2 in opts do
            acc <- mix acc (match o2 with Some x -> int64 x | None -> 9L)
        let ot = Some(v, w)
        acc <- mix acc (match ot with Some(a, b) -> int64 a * 3L + int64 b | None -> 0L)
        i <- i + 1
    acc


let cellArithI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (int64 (v + w))
        acc <- mix acc (int64 (v - w))
        acc <- mix acc (int64 (v * 3y))
        acc <- mix acc (int64 (v * w))
        acc <- mix acc (int64 (v / 3y))
        acc <- mix acc (int64 (v % 7y))
        acc <- mix acc (int64 (v + 1y))
        acc <- mix acc (int64 (v - 1y))
        i <- i + 1
    acc


let cellBitsI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (int64 (v >>> 3))
        acc <- mix acc (int64 (v <<< 2))
        acc <- mix acc (int64 (v >>> (i % 7)))
        acc <- mix acc (int64 (v &&& w))
        acc <- mix acc (int64 (v ||| w))
        acc <- mix acc (int64 (v ^^^ w))
        acc <- mix acc (int64 (~~~v))
        i <- i + 1
    acc


let cellCompareI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (if v < w then 1L else 0L)
        acc <- mix acc (if v <= w then 1L else 0L)
        acc <- mix acc (if v > w then 1L else 0L)
        acc <- mix acc (if v >= w then 1L else 0L)
        acc <- mix acc (if v = w then 1L else 0L)
        acc <- mix acc (if v <> w then 1L else 0L)
        acc <- mix acc (int64 (max v w))
        acc <- mix acc (int64 (min v w))
        acc <- mix acc (int64 (compare v w))
        i <- i + 1
    acc


let cellConvertI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (int64 (sbyte v))
        acc <- mix acc (int64 (byte v))
        acc <- mix acc (int64 (int16 v))
        acc <- mix acc (int64 (uint16 v))
        acc <- mix acc (int64 (int32 v))
        acc <- mix acc (int64 (uint32 v))
        acc <- mix acc (int64 v)
        acc <- mix acc (int64 (uint64 v))
        acc <- mix acc (int64 (char (uint16 v)))
        i <- i + 1
    acc


let cellToFloatI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (int64 (float v / 8.0))
        acc <- mix acc (if float v < 0.0 then 1L else 0L)
        i <- i + 1
    acc


let cellToStringI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let s = string v
        for c in s do
            acc <- mix acc (int64 c)
        let s2 = v.ToString()
        acc <- mix acc (int64 s2.Length)
        i <- i + 1
    acc


let cellHashI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        acc <- mix acc (int64 (hash v))
        i <- i + 1
    acc


let cellSortI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let x = pickI8 ((i + 5) % 7)
        let xs = [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sort xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortDescending xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortBy (fun k -> k) xs)
        acc <- mix acc (int64 (List.max xs))
        acc <- mix acc (int64 (List.min xs))
        let arr = [| v; w; x |]
        let sorted = Array.sort arr
        acc <- mix acc (int64 sorted.[0] * 3L + int64 sorted.[2])
        i <- i + 1
    acc


let cellListEqI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let x = pickI8 ((i + 5) % 7)
        let xs = [ v; w; v ]
        acc <- mix acc (if List.contains x xs then 1L else 0L)
        acc <- mix acc (if List.contains w xs then 1L else 0L)
        acc <- mix acc (int64 (List.length (List.distinct xs)))
        acc <- mix acc (match List.tryFind (fun k -> k = w) xs with Some k -> int64 k | None -> -7L)
        acc <- mix acc (if List.exists (fun k -> k = x) xs then 1L else 0L)
        acc <- mix acc (match List.tryFindIndex (fun k -> k = w) xs with Some n -> int64 n | None -> -7L)
        i <- i + 1
    acc


let cellMatchConstI8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI8 (i % 7)
        let w = pickI8 ((i + 3) % 7)
        let r =
            match v with
            | -128y -> 1L
            | 127y -> 2L
            | -1y -> 3L
            | 0y -> 4L
            | 100y -> 5L
            | -100y -> 6L
            | 1y -> 7L
            | _ -> 0L
        acc <- mix acc r
        i <- i + 1
    acc


// ---------------------------------------------------------------------------
// byte
// ---------------------------------------------------------------------------

let private pickU8 (k: int) : byte =
    if k = 0 then 255uy
    elif k = 1 then 128uy
    elif k = 2 then 0uy
    elif k = 3 then 127uy
    elif k = 4 then 200uy
    elif k = 5 then 1uy
    else 129uy

let private top0U8 : byte = 255uy
let private top1U8 : byte = 128uy
let private top2U8 : byte = 0uy
let private top3U8 : byte = 127uy
let private top4U8 : byte = 200uy
let private top5U8 : byte = 1uy
let private top6U8 : byte = 129uy
let mutable private topMutU8 : byte = 255uy
let private topArrU8 : byte[] = [| 255uy; 128uy; 0uy; 127uy; 200uy; 1uy; 129uy |]
let private topListU8 : byte list = [ 255uy; 128uy; 0uy; 127uy; 200uy; 1uy; 129uy ]
let private topComputedU8 : byte = pickU8 2


type RecAU8 = { A: int; V: byte; Z: string }
type RecMU8 = { mutable M: byte; Tail: int }
let private mkRecAU8 (i: int) (v: byte) : RecAU8 = { A = i; V = v; Z = "z" }
let private mkRecMU8 (i: int) (v: byte) : RecMU8 = { M = v; Tail = i }
let private readRecAU8 (r: RecAU8) : int64 = int64 r.V * 3L + int64 r.A + int64 r.Z.Length

let cellRecordU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let r = mkRecAU8 i v
        let m = mkRecMU8 i v
        acc <- mix acc (readRecAU8 r)
        acc <- mix acc (int64 m.M)
        m.M <- w
        acc <- mix acc (int64 m.M + int64 m.Tail)
        let r2 = { r with A = i + 1 }
        acc <- mix acc (int64 r2.V + int64 r2.A)
        i <- i + 1
    acc


type UnU8 =
    | UnAU8 of byte
    | UnBU8 of int * byte * string
    | UnCU8
    | UnDU8 of first: byte * second: byte
let private mkUnU8 (i: int) (v: byte) (w: byte) : UnU8 =
    if i % 4 = 0 then UnAU8 v
    elif i % 4 = 1 then UnBU8(i, v, "u")
    elif i % 4 = 2 then UnCU8
    else UnDU8(v, w)
let private readUnU8 (u: UnU8) : int64 =
    match u with
    | UnAU8 x -> int64 x
    | UnBU8(n, x, s) -> int64 x * 5L + int64 n + int64 s.Length
    | UnCU8 -> 17L
    | UnDU8(a, b) -> int64 a * 7L + int64 b

let cellUnionU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (readUnU8 (mkUnU8 i v w))
        acc <- mix acc (readUnU8 (mkUnU8 (i + 1) w v))
        i <- i + 1
    acc


type ClsU8(seed: byte, label: string) =
    let mutable cur = seed
    member _.Seed = seed
    member _.Cur
        with get () = cur
        and set (x: byte) = cur <- x
    member _.Label = label
    member _.Swap(x: byte) : byte =
        let old = cur
        cur <- x
        old

let cellClassU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let c = ClsU8(v, "c")
        acc <- mix acc (int64 c.Seed)
        acc <- mix acc (int64 (c.Swap w))
        acc <- mix acc (int64 c.Cur)
        c.Cur <- v
        acc <- mix acc (int64 c.Cur + int64 c.Label.Length)
        i <- i + 1
    acc


let private mkTupU8 (i: int) (v: byte) (w: byte) : int * byte * string * byte = (i, v, "t", w)
let private readTupU8 (t: int * byte * string * byte) : int64 =
    let (n, a, s, b) = t
    int64 a * 3L + int64 b + int64 n + int64 s.Length
let private swapPairU8 (p: byte * byte) : byte * byte = (snd p, fst p)

let cellTupleU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (readTupU8 (mkTupU8 i v w))
        let (a, b) = swapPairU8 (v, w)
        acc <- mix acc (int64 a * 3L + int64 b)
        i <- i + 1
    acc


let private mkListU8 (v: byte) (w: byte) : byte list = [ v; w; v ]
let rec private sumListU8 (xs: byte list) (acc: int64) : int64 =
    match xs with
    | [] -> acc
    | x :: rest -> sumListU8 rest (mix acc (int64 x))

let cellListU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let xs = mkListU8 v w
        acc <- sumListU8 xs acc
        acc <- sumListU8 (List.rev xs) acc
        acc <- sumListU8 (List.map (fun x -> x) xs) acc
        acc <- mix acc (int64 (List.head xs))
        acc <- sumListU8 (xs @ [ w ]) acc
        acc <- List.fold (fun a x -> mix a (int64 x)) acc xs
        acc <- sumListU8 (List.filter (fun x -> x = w) xs) acc
        for x in xs do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkArrU8 (v: byte) (w: byte) : byte[] =
    let a = Array.zeroCreate<byte> 4
    a.[0] <- v
    a.[1] <- w
    a.[3] <- v
    a

let cellArrayU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let a = mkArrU8 v w
        let mutable j = 0
        while j < a.Length do
            acc <- mix acc (int64 a.[j])
            j <- j + 1
        let b = [| w; v |]
        acc <- mix acc (int64 b.[0] * 3L + int64 b.[1])
        let c = Array.map (fun x -> x) a
        acc <- mix acc (int64 c.[1])
        let d = Array.create 3 v
        acc <- mix acc (int64 d.[2])
        let e = Array.init 3 (fun k -> if k = 1 then v else w)
        acc <- mix acc (int64 e.[1] * 3L + int64 e.[2])
        for x in a do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkOptU8 (i: int) (v: byte) : byte option = if i % 5 = 4 then None else Some v
let private readOptU8 (o: byte option) : int64 =
    match o with
    | Some x -> int64 x
    | None -> 23L

let cellOptionU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (readOptU8 (mkOptU8 i v))
        let o2 = Option.map (fun x -> x) (mkOptU8 i w)
        acc <- mix acc (readOptU8 o2)
        acc <- mix acc (int64 (defaultArg (mkOptU8 i v) w))
        acc <- mix acc (if (mkOptU8 i v).IsSome then 1L else 0L)
        i <- i + 1
    acc


let private mkVOptU8 (i: int) (v: byte) : byte voption = if i % 5 = 4 then ValueNone else ValueSome v
let private readVOptU8 (o: byte voption) : int64 =
    match o with
    | ValueSome x -> int64 x
    | ValueNone -> 23L

let cellVOptionU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (readVOptU8 (mkVOptU8 i v))
        acc <- mix acc (readVOptU8 (mkVOptU8 (i + 1) w))
        i <- i + 1
    acc


let private mkResU8 (i: int) (v: byte) (w: byte) : Result<byte, byte> = if i % 3 = 0 then Error w else Ok v
let private readResU8 (r: Result<byte, byte>) : int64 =
    match r with
    | Ok x -> int64 x
    | Error y -> int64 y * 3L

let cellResultU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (readResU8 (mkResU8 i v w))
        acc <- mix acc (readResU8 (mkResU8 (i + 1) w v))
        i <- i + 1
    acc


let private applyFnU8 (f: int -> byte) (n: int) : byte = f n
let private makeChooserU8 (v: byte) (w: byte) : int -> byte = fun n -> if n % 2 = 0 then v else w

let cellClosureU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let f = makeChooserU8 v w
        acc <- mix acc (int64 (applyFnU8 f i))
        acc <- mix acc (int64 (applyFnU8 f (i + 1)))
        let g = fun (n: int) -> if n % 3 = 0 then v else w
        acc <- mix acc (int64 (applyFnU8 g i))
        acc <- mix acc (int64 (applyFnU8 g (i + 1)))
        i <- i + 1
    acc


let private runTwiceU8 (f: unit -> unit) : unit =
    f ()
    f ()
    f ()

let cellRefCellU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let mutable m = v
        let step = fun () -> m <- (if m = v then w else v)
        runTwiceU8 step
        acc <- mix acc (int64 m)
        m <- w
        runTwiceU8 step
        acc <- mix acc (int64 m)
        i <- i + 1
    acc


let cellTopLevelU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let k = i % 7
        let t =
            if k = 0 then top0U8
            elif k = 1 then top1U8
            elif k = 2 then top2U8
            elif k = 3 then top3U8
            elif k = 4 then top4U8
            elif k = 5 then top5U8
            else top6U8
        acc <- mix acc (int64 t)
        topMutU8 <- t
        acc <- mix acc (int64 topMutU8)
        acc <- mix acc (int64 topArrU8.[k])
        acc <- mix acc (int64 (List.item k topListU8))
        acc <- mix acc (int64 topComputedU8)
        i <- i + 1
    acc


let rec private passU8 (n: int) (x: byte) (pad: string) (y: byte) : byte =
    if n <= 0 then (if pad.Length > 0 then x else y) else passU8 (n - 1) y pad x
let private manyU8 (a: byte) (b: byte) (c: byte) (d: byte) (e: byte) (f: byte) (g: byte) (h: byte) (k: int) : byte =
    if k % 8 = 0 then a elif k % 8 = 1 then b elif k % 8 = 2 then c elif k % 8 = 3 then d
    elif k % 8 = 4 then e elif k % 8 = 5 then f elif k % 8 = 6 then g else h

let cellFunArgU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (int64 (passU8 (i % 3) v "p" w))
        acc <- mix acc (int64 (manyU8 v w w v v v w w i))
        acc <- mix acc (int64 (manyU8 w v v w w w v v (i + 5)))
        i <- i + 1
    acc


let cellMapKeyU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let m = Map.ofList [ (v, i); (w, i + 1) ]
        acc <- mix acc (match Map.tryFind v m with Some n -> int64 n | None -> -1L)
        acc <- mix acc (if Map.containsKey w m then 1L else 0L)
        let x = pickU8 ((i + 5) % 7)
        acc <- mix acc (if Map.containsKey x m then 1L else 0L)
        let m2 = Map.add x 99 m
        acc <- mix acc (int64 (Map.find x m2))
        acc <- mix acc (int64 (Map.count m2))
        i <- i + 1
    acc


let cellMapValU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let m = Map.ofList [ (i, v); (i + 1, w) ]
        acc <- mix acc (int64 (Map.find i m))
        acc <- mix acc (match Map.tryFind (i + 1) m with Some x -> int64 x | None -> -1L)
        let m2 = Map.add (i + 2) v m
        acc <- mix acc (int64 (Map.find (i + 2) m2))
        i <- i + 1
    acc


let cellMapOrderU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let x = pickU8 ((i + 5) % 7)
        let m = Map.ofList [ (v, 1); (w, 2); (x, 3) ]
        acc <- Map.fold (fun a k n -> mix a (int64 k + int64 n)) acc m
        for KeyValue(k, n) in m do
            acc <- mix acc (int64 k * 3L + int64 n)
        acc <- List.fold (fun a (k, n) -> mix a (int64 k + int64 n)) acc (Map.toList m)
        i <- i + 1
    acc


let cellSetU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let x = pickU8 ((i + 5) % 7)
        let s = Set.ofList [ v; w; v ]
        acc <- mix acc (if Set.contains v s then 1L else 0L)
        acc <- mix acc (if Set.contains x s then 1L else 0L)
        acc <- mix acc (int64 (Set.count s))
        let s2 = Set.add x s
        acc <- mix acc (int64 (Set.count s2))
        acc <- mix acc (if Set.contains x s2 then 1L else 0L)
        i <- i + 1
    acc


let cellSetOrderU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let x = pickU8 ((i + 5) % 7)
        let s = Set.ofList [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (Set.toList s)
        acc <- mix acc (int64 (Set.minElement s))
        acc <- mix acc (int64 (Set.maxElement s))
        for k in s do
            acc <- mix acc (int64 k * 3L)
        i <- i + 1
    acc


let cellDictKeyU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let d = Dictionary<byte, int>()
        d.[v] <- i
        d.[w] <- i + 1
        let x = pickU8 ((i + 5) % 7)
        acc <- mix acc (int64 d.[w])
        let found =
            match d.TryGetValue v with
            | true, n -> int64 n
            | _ -> -1L
        acc <- mix acc found
        acc <- mix acc (if d.ContainsKey x then 1L else 0L)
        acc <- mix acc (int64 d.Count)
        i <- i + 1
    acc


let cellDictValU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let d = Dictionary<int, byte>()
        d.[i] <- v
        d.[i + 1] <- w
        acc <- mix acc (int64 d.[i])
        let found =
            match d.TryGetValue(i + 1) with
            | true, x -> int64 x
            | _ -> -1L
        acc <- mix acc found
        d.[i] <- w
        acc <- mix acc (int64 d.[i])
        i <- i + 1
    acc


let cellResizeArrayU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let ra = ResizeArray<byte>()
        ra.Add v
        ra.Add w
        ra.Add v
        acc <- mix acc (int64 ra.[0] * 3L + int64 ra.[1])
        ra.[2] <- w
        acc <- mix acc (int64 ra.[2] + int64 ra.Count)
        for x in ra do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let cellHashSetU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let hs = HashSet<byte>()
        acc <- mix acc (if hs.Add v then 1L else 0L)
        acc <- mix acc (if hs.Add w then 1L else 0L)
        acc <- mix acc (if hs.Add v then 1L else 0L)
        let x = pickU8 ((i + 5) % 7)
        acc <- mix acc (if hs.Contains x then 1L else 0L)
        acc <- mix acc (int64 hs.Count)
        i <- i + 1
    acc


let cellStackU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let st = Stack<byte>()
        st.Push v
        st.Push w
        acc <- mix acc (int64 (st.Peek()))
        acc <- mix acc (int64 (st.Pop()) * 3L + int64 (st.Pop()) + int64 st.Count)
        i <- i + 1
    acc


let private mkAnonU8 (i: int) (v: byte) (w: byte) : {| A: int; V: byte; W: byte |} = {| A = i; V = v; W = w |}

let cellAnonRecU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let r = mkAnonU8 i v w
        acc <- mix acc (int64 r.V * 3L + int64 r.W + int64 r.A)
        i <- i + 1
    acc


let cellGenericU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let b = gbox v i
        acc <- mix acc (int64 (gunbox b) + int64 b.Count)
        let p = gpair v "s"
        let q = gpair w v
        acc <- mix acc (int64 p.First + int64 p.Second.Length)
        acc <- mix acc (int64 q.Second * 3L + int64 q.First)
        let unpacked =
            match gun v i with
            | GSome(x, n) -> int64 x + int64 n
            | GNone -> 5L
        acc <- mix acc unpacked
        acc <- mix acc (int64 (gid w))
        acc <- mix acc (int64 (gfirst (v, "g")))
        i <- i + 1
    acc


let cellLazyU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let l = lazy (if i % 2 = 0 then v else w)
        acc <- mix acc (int64 l.Value)
        acc <- mix acc (int64 (l.Force()))
        i <- i + 1
    acc


let private riskyU8 (i: int) (v: byte) : byte = if i % 3 = 0 then failwith "boom" else v

let cellTryWithU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let r =
            try
                riskyU8 i v
            with _ ->
                w
        acc <- mix acc (int64 r)
        i <- i + 1
    acc


type OuterU8 = { Items: byte[]; Pairs: (byte * string) list; Opt: byte option; Inner: NestInU8 }
and NestInU8 = { Deep: byte; Name: string }
let private mkOuterU8 (v: byte) (w: byte) : OuterU8 =
    { Items = [| v; w |]; Pairs = [ (w, "a"); (v, "bc") ]; Opt = Some w; Inner = { Deep = v; Name = "n" } }

let cellNestedU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let o = mkOuterU8 v w
        acc <- mix acc (int64 o.Items.[0] * 3L + int64 o.Items.[1])
        for (x, s) in o.Pairs do
            acc <- mix acc (int64 x + int64 s.Length)
        acc <- mix acc (match o.Opt with Some x -> int64 x | None -> 0L)
        acc <- mix acc (int64 o.Inner.Deep)
        let opts = [ Some v; None; Some w ]
        for o2 in opts do
            acc <- mix acc (match o2 with Some x -> int64 x | None -> 9L)
        let ot = Some(v, w)
        acc <- mix acc (match ot with Some(a, b) -> int64 a * 3L + int64 b | None -> 0L)
        i <- i + 1
    acc


let cellArithU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (int64 (v + w))
        acc <- mix acc (int64 (v - w))
        acc <- mix acc (int64 (v * 3uy))
        acc <- mix acc (int64 (v * w))
        acc <- mix acc (int64 (v / 3uy))
        acc <- mix acc (int64 (v % 7uy))
        acc <- mix acc (int64 (v + 1uy))
        acc <- mix acc (int64 (v - 1uy))
        i <- i + 1
    acc


let cellBitsU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (int64 (v >>> 3))
        acc <- mix acc (int64 (v <<< 2))
        acc <- mix acc (int64 (v >>> (i % 7)))
        acc <- mix acc (int64 (v &&& w))
        acc <- mix acc (int64 (v ||| w))
        acc <- mix acc (int64 (v ^^^ w))
        acc <- mix acc (int64 (~~~v))
        i <- i + 1
    acc


let cellCompareU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (if v < w then 1L else 0L)
        acc <- mix acc (if v <= w then 1L else 0L)
        acc <- mix acc (if v > w then 1L else 0L)
        acc <- mix acc (if v >= w then 1L else 0L)
        acc <- mix acc (if v = w then 1L else 0L)
        acc <- mix acc (if v <> w then 1L else 0L)
        acc <- mix acc (int64 (max v w))
        acc <- mix acc (int64 (min v w))
        acc <- mix acc (int64 (compare v w))
        i <- i + 1
    acc


let cellConvertU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (int64 (sbyte v))
        acc <- mix acc (int64 (byte v))
        acc <- mix acc (int64 (int16 v))
        acc <- mix acc (int64 (uint16 v))
        acc <- mix acc (int64 (int32 v))
        acc <- mix acc (int64 (uint32 v))
        acc <- mix acc (int64 v)
        acc <- mix acc (int64 (uint64 v))
        acc <- mix acc (int64 (char (uint16 v)))
        i <- i + 1
    acc


let cellToFloatU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (int64 (float v / 8.0))
        acc <- mix acc (if float v < 0.0 then 1L else 0L)
        i <- i + 1
    acc


let cellToStringU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let s = string v
        for c in s do
            acc <- mix acc (int64 c)
        let s2 = v.ToString()
        acc <- mix acc (int64 s2.Length)
        i <- i + 1
    acc


let cellHashU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        acc <- mix acc (int64 (hash v))
        i <- i + 1
    acc


let cellSortU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let x = pickU8 ((i + 5) % 7)
        let xs = [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sort xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortDescending xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortBy (fun k -> k) xs)
        acc <- mix acc (int64 (List.max xs))
        acc <- mix acc (int64 (List.min xs))
        let arr = [| v; w; x |]
        let sorted = Array.sort arr
        acc <- mix acc (int64 sorted.[0] * 3L + int64 sorted.[2])
        i <- i + 1
    acc


let cellListEqU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let x = pickU8 ((i + 5) % 7)
        let xs = [ v; w; v ]
        acc <- mix acc (if List.contains x xs then 1L else 0L)
        acc <- mix acc (if List.contains w xs then 1L else 0L)
        acc <- mix acc (int64 (List.length (List.distinct xs)))
        acc <- mix acc (match List.tryFind (fun k -> k = w) xs with Some k -> int64 k | None -> -7L)
        acc <- mix acc (if List.exists (fun k -> k = x) xs then 1L else 0L)
        acc <- mix acc (match List.tryFindIndex (fun k -> k = w) xs with Some n -> int64 n | None -> -7L)
        i <- i + 1
    acc


let cellMatchConstU8 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU8 (i % 7)
        let w = pickU8 ((i + 3) % 7)
        let r =
            match v with
            | 255uy -> 1L
            | 128uy -> 2L
            | 0uy -> 3L
            | 127uy -> 4L
            | 200uy -> 5L
            | 1uy -> 6L
            | 129uy -> 7L
            | _ -> 0L
        acc <- mix acc r
        i <- i + 1
    acc


// ---------------------------------------------------------------------------
// int16
// ---------------------------------------------------------------------------

let private pickI16 (k: int) : int16 =
    if k = 0 then -32768s
    elif k = 1 then 32767s
    elif k = 2 then -1s
    elif k = 3 then 12345s
    elif k = 4 then 0s
    elif k = 5 then -12345s
    else 256s

let private top0I16 : int16 = -32768s
let private top1I16 : int16 = 32767s
let private top2I16 : int16 = -1s
let private top3I16 : int16 = 12345s
let private top4I16 : int16 = 0s
let private top5I16 : int16 = -12345s
let private top6I16 : int16 = 256s
let mutable private topMutI16 : int16 = -32768s
let private topArrI16 : int16[] = [| -32768s; 32767s; -1s; 12345s; 0s; -12345s; 256s |]
let private topListI16 : int16 list = [ -32768s; 32767s; -1s; 12345s; 0s; -12345s; 256s ]
let private topComputedI16 : int16 = pickI16 2


type RecAI16 = { A: int; V: int16; Z: string }
type RecMI16 = { mutable M: int16; Tail: int }
let private mkRecAI16 (i: int) (v: int16) : RecAI16 = { A = i; V = v; Z = "z" }
let private mkRecMI16 (i: int) (v: int16) : RecMI16 = { M = v; Tail = i }
let private readRecAI16 (r: RecAI16) : int64 = int64 r.V * 3L + int64 r.A + int64 r.Z.Length

let cellRecordI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let r = mkRecAI16 i v
        let m = mkRecMI16 i v
        acc <- mix acc (readRecAI16 r)
        acc <- mix acc (int64 m.M)
        m.M <- w
        acc <- mix acc (int64 m.M + int64 m.Tail)
        let r2 = { r with A = i + 1 }
        acc <- mix acc (int64 r2.V + int64 r2.A)
        i <- i + 1
    acc


type UnI16 =
    | UnAI16 of int16
    | UnBI16 of int * int16 * string
    | UnCI16
    | UnDI16 of first: int16 * second: int16
let private mkUnI16 (i: int) (v: int16) (w: int16) : UnI16 =
    if i % 4 = 0 then UnAI16 v
    elif i % 4 = 1 then UnBI16(i, v, "u")
    elif i % 4 = 2 then UnCI16
    else UnDI16(v, w)
let private readUnI16 (u: UnI16) : int64 =
    match u with
    | UnAI16 x -> int64 x
    | UnBI16(n, x, s) -> int64 x * 5L + int64 n + int64 s.Length
    | UnCI16 -> 17L
    | UnDI16(a, b) -> int64 a * 7L + int64 b

let cellUnionI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (readUnI16 (mkUnI16 i v w))
        acc <- mix acc (readUnI16 (mkUnI16 (i + 1) w v))
        i <- i + 1
    acc


type ClsI16(seed: int16, label: string) =
    let mutable cur = seed
    member _.Seed = seed
    member _.Cur
        with get () = cur
        and set (x: int16) = cur <- x
    member _.Label = label
    member _.Swap(x: int16) : int16 =
        let old = cur
        cur <- x
        old

let cellClassI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let c = ClsI16(v, "c")
        acc <- mix acc (int64 c.Seed)
        acc <- mix acc (int64 (c.Swap w))
        acc <- mix acc (int64 c.Cur)
        c.Cur <- v
        acc <- mix acc (int64 c.Cur + int64 c.Label.Length)
        i <- i + 1
    acc


let private mkTupI16 (i: int) (v: int16) (w: int16) : int * int16 * string * int16 = (i, v, "t", w)
let private readTupI16 (t: int * int16 * string * int16) : int64 =
    let (n, a, s, b) = t
    int64 a * 3L + int64 b + int64 n + int64 s.Length
let private swapPairI16 (p: int16 * int16) : int16 * int16 = (snd p, fst p)

let cellTupleI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (readTupI16 (mkTupI16 i v w))
        let (a, b) = swapPairI16 (v, w)
        acc <- mix acc (int64 a * 3L + int64 b)
        i <- i + 1
    acc


let private mkListI16 (v: int16) (w: int16) : int16 list = [ v; w; v ]
let rec private sumListI16 (xs: int16 list) (acc: int64) : int64 =
    match xs with
    | [] -> acc
    | x :: rest -> sumListI16 rest (mix acc (int64 x))

let cellListI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let xs = mkListI16 v w
        acc <- sumListI16 xs acc
        acc <- sumListI16 (List.rev xs) acc
        acc <- sumListI16 (List.map (fun x -> x) xs) acc
        acc <- mix acc (int64 (List.head xs))
        acc <- sumListI16 (xs @ [ w ]) acc
        acc <- List.fold (fun a x -> mix a (int64 x)) acc xs
        acc <- sumListI16 (List.filter (fun x -> x = w) xs) acc
        for x in xs do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkArrI16 (v: int16) (w: int16) : int16[] =
    let a = Array.zeroCreate<int16> 4
    a.[0] <- v
    a.[1] <- w
    a.[3] <- v
    a

let cellArrayI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let a = mkArrI16 v w
        let mutable j = 0
        while j < a.Length do
            acc <- mix acc (int64 a.[j])
            j <- j + 1
        let b = [| w; v |]
        acc <- mix acc (int64 b.[0] * 3L + int64 b.[1])
        let c = Array.map (fun x -> x) a
        acc <- mix acc (int64 c.[1])
        let d = Array.create 3 v
        acc <- mix acc (int64 d.[2])
        let e = Array.init 3 (fun k -> if k = 1 then v else w)
        acc <- mix acc (int64 e.[1] * 3L + int64 e.[2])
        for x in a do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkOptI16 (i: int) (v: int16) : int16 option = if i % 5 = 4 then None else Some v
let private readOptI16 (o: int16 option) : int64 =
    match o with
    | Some x -> int64 x
    | None -> 23L

let cellOptionI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (readOptI16 (mkOptI16 i v))
        let o2 = Option.map (fun x -> x) (mkOptI16 i w)
        acc <- mix acc (readOptI16 o2)
        acc <- mix acc (int64 (defaultArg (mkOptI16 i v) w))
        acc <- mix acc (if (mkOptI16 i v).IsSome then 1L else 0L)
        i <- i + 1
    acc


let private mkVOptI16 (i: int) (v: int16) : int16 voption = if i % 5 = 4 then ValueNone else ValueSome v
let private readVOptI16 (o: int16 voption) : int64 =
    match o with
    | ValueSome x -> int64 x
    | ValueNone -> 23L

let cellVOptionI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (readVOptI16 (mkVOptI16 i v))
        acc <- mix acc (readVOptI16 (mkVOptI16 (i + 1) w))
        i <- i + 1
    acc


let private mkResI16 (i: int) (v: int16) (w: int16) : Result<int16, int16> = if i % 3 = 0 then Error w else Ok v
let private readResI16 (r: Result<int16, int16>) : int64 =
    match r with
    | Ok x -> int64 x
    | Error y -> int64 y * 3L

let cellResultI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (readResI16 (mkResI16 i v w))
        acc <- mix acc (readResI16 (mkResI16 (i + 1) w v))
        i <- i + 1
    acc


let private applyFnI16 (f: int -> int16) (n: int) : int16 = f n
let private makeChooserI16 (v: int16) (w: int16) : int -> int16 = fun n -> if n % 2 = 0 then v else w

let cellClosureI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let f = makeChooserI16 v w
        acc <- mix acc (int64 (applyFnI16 f i))
        acc <- mix acc (int64 (applyFnI16 f (i + 1)))
        let g = fun (n: int) -> if n % 3 = 0 then v else w
        acc <- mix acc (int64 (applyFnI16 g i))
        acc <- mix acc (int64 (applyFnI16 g (i + 1)))
        i <- i + 1
    acc


let private runTwiceI16 (f: unit -> unit) : unit =
    f ()
    f ()
    f ()

let cellRefCellI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let mutable m = v
        let step = fun () -> m <- (if m = v then w else v)
        runTwiceI16 step
        acc <- mix acc (int64 m)
        m <- w
        runTwiceI16 step
        acc <- mix acc (int64 m)
        i <- i + 1
    acc


let cellTopLevelI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let k = i % 7
        let t =
            if k = 0 then top0I16
            elif k = 1 then top1I16
            elif k = 2 then top2I16
            elif k = 3 then top3I16
            elif k = 4 then top4I16
            elif k = 5 then top5I16
            else top6I16
        acc <- mix acc (int64 t)
        topMutI16 <- t
        acc <- mix acc (int64 topMutI16)
        acc <- mix acc (int64 topArrI16.[k])
        acc <- mix acc (int64 (List.item k topListI16))
        acc <- mix acc (int64 topComputedI16)
        i <- i + 1
    acc


let rec private passI16 (n: int) (x: int16) (pad: string) (y: int16) : int16 =
    if n <= 0 then (if pad.Length > 0 then x else y) else passI16 (n - 1) y pad x
let private manyI16 (a: int16) (b: int16) (c: int16) (d: int16) (e: int16) (f: int16) (g: int16) (h: int16) (k: int) : int16 =
    if k % 8 = 0 then a elif k % 8 = 1 then b elif k % 8 = 2 then c elif k % 8 = 3 then d
    elif k % 8 = 4 then e elif k % 8 = 5 then f elif k % 8 = 6 then g else h

let cellFunArgI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (int64 (passI16 (i % 3) v "p" w))
        acc <- mix acc (int64 (manyI16 v w w v v v w w i))
        acc <- mix acc (int64 (manyI16 w v v w w w v v (i + 5)))
        i <- i + 1
    acc


let cellMapKeyI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let m = Map.ofList [ (v, i); (w, i + 1) ]
        acc <- mix acc (match Map.tryFind v m with Some n -> int64 n | None -> -1L)
        acc <- mix acc (if Map.containsKey w m then 1L else 0L)
        let x = pickI16 ((i + 5) % 7)
        acc <- mix acc (if Map.containsKey x m then 1L else 0L)
        let m2 = Map.add x 99 m
        acc <- mix acc (int64 (Map.find x m2))
        acc <- mix acc (int64 (Map.count m2))
        i <- i + 1
    acc


let cellMapValI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let m = Map.ofList [ (i, v); (i + 1, w) ]
        acc <- mix acc (int64 (Map.find i m))
        acc <- mix acc (match Map.tryFind (i + 1) m with Some x -> int64 x | None -> -1L)
        let m2 = Map.add (i + 2) v m
        acc <- mix acc (int64 (Map.find (i + 2) m2))
        i <- i + 1
    acc


let cellMapOrderI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let x = pickI16 ((i + 5) % 7)
        let m = Map.ofList [ (v, 1); (w, 2); (x, 3) ]
        acc <- Map.fold (fun a k n -> mix a (int64 k + int64 n)) acc m
        for KeyValue(k, n) in m do
            acc <- mix acc (int64 k * 3L + int64 n)
        acc <- List.fold (fun a (k, n) -> mix a (int64 k + int64 n)) acc (Map.toList m)
        i <- i + 1
    acc


let cellSetI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let x = pickI16 ((i + 5) % 7)
        let s = Set.ofList [ v; w; v ]
        acc <- mix acc (if Set.contains v s then 1L else 0L)
        acc <- mix acc (if Set.contains x s then 1L else 0L)
        acc <- mix acc (int64 (Set.count s))
        let s2 = Set.add x s
        acc <- mix acc (int64 (Set.count s2))
        acc <- mix acc (if Set.contains x s2 then 1L else 0L)
        i <- i + 1
    acc


let cellSetOrderI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let x = pickI16 ((i + 5) % 7)
        let s = Set.ofList [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (Set.toList s)
        acc <- mix acc (int64 (Set.minElement s))
        acc <- mix acc (int64 (Set.maxElement s))
        for k in s do
            acc <- mix acc (int64 k * 3L)
        i <- i + 1
    acc


let cellDictKeyI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let d = Dictionary<int16, int>()
        d.[v] <- i
        d.[w] <- i + 1
        let x = pickI16 ((i + 5) % 7)
        acc <- mix acc (int64 d.[w])
        let found =
            match d.TryGetValue v with
            | true, n -> int64 n
            | _ -> -1L
        acc <- mix acc found
        acc <- mix acc (if d.ContainsKey x then 1L else 0L)
        acc <- mix acc (int64 d.Count)
        i <- i + 1
    acc


let cellDictValI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let d = Dictionary<int, int16>()
        d.[i] <- v
        d.[i + 1] <- w
        acc <- mix acc (int64 d.[i])
        let found =
            match d.TryGetValue(i + 1) with
            | true, x -> int64 x
            | _ -> -1L
        acc <- mix acc found
        d.[i] <- w
        acc <- mix acc (int64 d.[i])
        i <- i + 1
    acc


let cellResizeArrayI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let ra = ResizeArray<int16>()
        ra.Add v
        ra.Add w
        ra.Add v
        acc <- mix acc (int64 ra.[0] * 3L + int64 ra.[1])
        ra.[2] <- w
        acc <- mix acc (int64 ra.[2] + int64 ra.Count)
        for x in ra do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let cellHashSetI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let hs = HashSet<int16>()
        acc <- mix acc (if hs.Add v then 1L else 0L)
        acc <- mix acc (if hs.Add w then 1L else 0L)
        acc <- mix acc (if hs.Add v then 1L else 0L)
        let x = pickI16 ((i + 5) % 7)
        acc <- mix acc (if hs.Contains x then 1L else 0L)
        acc <- mix acc (int64 hs.Count)
        i <- i + 1
    acc


let cellStackI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let st = Stack<int16>()
        st.Push v
        st.Push w
        acc <- mix acc (int64 (st.Peek()))
        acc <- mix acc (int64 (st.Pop()) * 3L + int64 (st.Pop()) + int64 st.Count)
        i <- i + 1
    acc


let private mkAnonI16 (i: int) (v: int16) (w: int16) : {| A: int; V: int16; W: int16 |} = {| A = i; V = v; W = w |}

let cellAnonRecI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let r = mkAnonI16 i v w
        acc <- mix acc (int64 r.V * 3L + int64 r.W + int64 r.A)
        i <- i + 1
    acc


let cellGenericI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let b = gbox v i
        acc <- mix acc (int64 (gunbox b) + int64 b.Count)
        let p = gpair v "s"
        let q = gpair w v
        acc <- mix acc (int64 p.First + int64 p.Second.Length)
        acc <- mix acc (int64 q.Second * 3L + int64 q.First)
        let unpacked =
            match gun v i with
            | GSome(x, n) -> int64 x + int64 n
            | GNone -> 5L
        acc <- mix acc unpacked
        acc <- mix acc (int64 (gid w))
        acc <- mix acc (int64 (gfirst (v, "g")))
        i <- i + 1
    acc


let cellLazyI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let l = lazy (if i % 2 = 0 then v else w)
        acc <- mix acc (int64 l.Value)
        acc <- mix acc (int64 (l.Force()))
        i <- i + 1
    acc


let private riskyI16 (i: int) (v: int16) : int16 = if i % 3 = 0 then failwith "boom" else v

let cellTryWithI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let r =
            try
                riskyI16 i v
            with _ ->
                w
        acc <- mix acc (int64 r)
        i <- i + 1
    acc


type OuterI16 = { Items: int16[]; Pairs: (int16 * string) list; Opt: int16 option; Inner: NestInI16 }
and NestInI16 = { Deep: int16; Name: string }
let private mkOuterI16 (v: int16) (w: int16) : OuterI16 =
    { Items = [| v; w |]; Pairs = [ (w, "a"); (v, "bc") ]; Opt = Some w; Inner = { Deep = v; Name = "n" } }

let cellNestedI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let o = mkOuterI16 v w
        acc <- mix acc (int64 o.Items.[0] * 3L + int64 o.Items.[1])
        for (x, s) in o.Pairs do
            acc <- mix acc (int64 x + int64 s.Length)
        acc <- mix acc (match o.Opt with Some x -> int64 x | None -> 0L)
        acc <- mix acc (int64 o.Inner.Deep)
        let opts = [ Some v; None; Some w ]
        for o2 in opts do
            acc <- mix acc (match o2 with Some x -> int64 x | None -> 9L)
        let ot = Some(v, w)
        acc <- mix acc (match ot with Some(a, b) -> int64 a * 3L + int64 b | None -> 0L)
        i <- i + 1
    acc


let cellArithI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (int64 (v + w))
        acc <- mix acc (int64 (v - w))
        acc <- mix acc (int64 (v * 3s))
        acc <- mix acc (int64 (v * w))
        acc <- mix acc (int64 (v / 3s))
        acc <- mix acc (int64 (v % 7s))
        acc <- mix acc (int64 (v + 1s))
        acc <- mix acc (int64 (v - 1s))
        i <- i + 1
    acc


let cellBitsI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (int64 (v >>> 3))
        acc <- mix acc (int64 (v <<< 2))
        acc <- mix acc (int64 (v >>> (i % 7)))
        acc <- mix acc (int64 (v &&& w))
        acc <- mix acc (int64 (v ||| w))
        acc <- mix acc (int64 (v ^^^ w))
        acc <- mix acc (int64 (~~~v))
        i <- i + 1
    acc


let cellCompareI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (if v < w then 1L else 0L)
        acc <- mix acc (if v <= w then 1L else 0L)
        acc <- mix acc (if v > w then 1L else 0L)
        acc <- mix acc (if v >= w then 1L else 0L)
        acc <- mix acc (if v = w then 1L else 0L)
        acc <- mix acc (if v <> w then 1L else 0L)
        acc <- mix acc (int64 (max v w))
        acc <- mix acc (int64 (min v w))
        acc <- mix acc (int64 (compare v w))
        i <- i + 1
    acc


let cellConvertI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (int64 (sbyte v))
        acc <- mix acc (int64 (byte v))
        acc <- mix acc (int64 (int16 v))
        acc <- mix acc (int64 (uint16 v))
        acc <- mix acc (int64 (int32 v))
        acc <- mix acc (int64 (uint32 v))
        acc <- mix acc (int64 v)
        acc <- mix acc (int64 (uint64 v))
        acc <- mix acc (int64 (char (uint16 v)))
        i <- i + 1
    acc


let cellToFloatI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (int64 (float v / 8.0))
        acc <- mix acc (if float v < 0.0 then 1L else 0L)
        i <- i + 1
    acc


let cellToStringI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let s = string v
        for c in s do
            acc <- mix acc (int64 c)
        let s2 = v.ToString()
        acc <- mix acc (int64 s2.Length)
        i <- i + 1
    acc


let cellHashI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        acc <- mix acc (int64 (hash v))
        i <- i + 1
    acc


let cellSortI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let x = pickI16 ((i + 5) % 7)
        let xs = [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sort xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortDescending xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortBy (fun k -> k) xs)
        acc <- mix acc (int64 (List.max xs))
        acc <- mix acc (int64 (List.min xs))
        let arr = [| v; w; x |]
        let sorted = Array.sort arr
        acc <- mix acc (int64 sorted.[0] * 3L + int64 sorted.[2])
        i <- i + 1
    acc


let cellListEqI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let x = pickI16 ((i + 5) % 7)
        let xs = [ v; w; v ]
        acc <- mix acc (if List.contains x xs then 1L else 0L)
        acc <- mix acc (if List.contains w xs then 1L else 0L)
        acc <- mix acc (int64 (List.length (List.distinct xs)))
        acc <- mix acc (match List.tryFind (fun k -> k = w) xs with Some k -> int64 k | None -> -7L)
        acc <- mix acc (if List.exists (fun k -> k = x) xs then 1L else 0L)
        acc <- mix acc (match List.tryFindIndex (fun k -> k = w) xs with Some n -> int64 n | None -> -7L)
        i <- i + 1
    acc


let cellMatchConstI16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI16 (i % 7)
        let w = pickI16 ((i + 3) % 7)
        let r =
            match v with
            | -32768s -> 1L
            | 32767s -> 2L
            | -1s -> 3L
            | 12345s -> 4L
            | 0s -> 5L
            | -12345s -> 6L
            | 256s -> 7L
            | _ -> 0L
        acc <- mix acc r
        i <- i + 1
    acc


// ---------------------------------------------------------------------------
// uint16
// ---------------------------------------------------------------------------

let private pickU16 (k: int) : uint16 =
    if k = 0 then 65535us
    elif k = 1 then 32768us
    elif k = 2 then 1us
    elif k = 3 then 0us
    elif k = 4 then 40000us
    elif k = 5 then 32767us
    else 256us

let private top0U16 : uint16 = 65535us
let private top1U16 : uint16 = 32768us
let private top2U16 : uint16 = 1us
let private top3U16 : uint16 = 0us
let private top4U16 : uint16 = 40000us
let private top5U16 : uint16 = 32767us
let private top6U16 : uint16 = 256us
let mutable private topMutU16 : uint16 = 65535us
let private topArrU16 : uint16[] = [| 65535us; 32768us; 1us; 0us; 40000us; 32767us; 256us |]
let private topListU16 : uint16 list = [ 65535us; 32768us; 1us; 0us; 40000us; 32767us; 256us ]
let private topComputedU16 : uint16 = pickU16 2


type RecAU16 = { A: int; V: uint16; Z: string }
type RecMU16 = { mutable M: uint16; Tail: int }
let private mkRecAU16 (i: int) (v: uint16) : RecAU16 = { A = i; V = v; Z = "z" }
let private mkRecMU16 (i: int) (v: uint16) : RecMU16 = { M = v; Tail = i }
let private readRecAU16 (r: RecAU16) : int64 = int64 r.V * 3L + int64 r.A + int64 r.Z.Length

let cellRecordU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let r = mkRecAU16 i v
        let m = mkRecMU16 i v
        acc <- mix acc (readRecAU16 r)
        acc <- mix acc (int64 m.M)
        m.M <- w
        acc <- mix acc (int64 m.M + int64 m.Tail)
        let r2 = { r with A = i + 1 }
        acc <- mix acc (int64 r2.V + int64 r2.A)
        i <- i + 1
    acc


type UnU16 =
    | UnAU16 of uint16
    | UnBU16 of int * uint16 * string
    | UnCU16
    | UnDU16 of first: uint16 * second: uint16
let private mkUnU16 (i: int) (v: uint16) (w: uint16) : UnU16 =
    if i % 4 = 0 then UnAU16 v
    elif i % 4 = 1 then UnBU16(i, v, "u")
    elif i % 4 = 2 then UnCU16
    else UnDU16(v, w)
let private readUnU16 (u: UnU16) : int64 =
    match u with
    | UnAU16 x -> int64 x
    | UnBU16(n, x, s) -> int64 x * 5L + int64 n + int64 s.Length
    | UnCU16 -> 17L
    | UnDU16(a, b) -> int64 a * 7L + int64 b

let cellUnionU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (readUnU16 (mkUnU16 i v w))
        acc <- mix acc (readUnU16 (mkUnU16 (i + 1) w v))
        i <- i + 1
    acc


type ClsU16(seed: uint16, label: string) =
    let mutable cur = seed
    member _.Seed = seed
    member _.Cur
        with get () = cur
        and set (x: uint16) = cur <- x
    member _.Label = label
    member _.Swap(x: uint16) : uint16 =
        let old = cur
        cur <- x
        old

let cellClassU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let c = ClsU16(v, "c")
        acc <- mix acc (int64 c.Seed)
        acc <- mix acc (int64 (c.Swap w))
        acc <- mix acc (int64 c.Cur)
        c.Cur <- v
        acc <- mix acc (int64 c.Cur + int64 c.Label.Length)
        i <- i + 1
    acc


let private mkTupU16 (i: int) (v: uint16) (w: uint16) : int * uint16 * string * uint16 = (i, v, "t", w)
let private readTupU16 (t: int * uint16 * string * uint16) : int64 =
    let (n, a, s, b) = t
    int64 a * 3L + int64 b + int64 n + int64 s.Length
let private swapPairU16 (p: uint16 * uint16) : uint16 * uint16 = (snd p, fst p)

let cellTupleU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (readTupU16 (mkTupU16 i v w))
        let (a, b) = swapPairU16 (v, w)
        acc <- mix acc (int64 a * 3L + int64 b)
        i <- i + 1
    acc


let private mkListU16 (v: uint16) (w: uint16) : uint16 list = [ v; w; v ]
let rec private sumListU16 (xs: uint16 list) (acc: int64) : int64 =
    match xs with
    | [] -> acc
    | x :: rest -> sumListU16 rest (mix acc (int64 x))

let cellListU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let xs = mkListU16 v w
        acc <- sumListU16 xs acc
        acc <- sumListU16 (List.rev xs) acc
        acc <- sumListU16 (List.map (fun x -> x) xs) acc
        acc <- mix acc (int64 (List.head xs))
        acc <- sumListU16 (xs @ [ w ]) acc
        acc <- List.fold (fun a x -> mix a (int64 x)) acc xs
        acc <- sumListU16 (List.filter (fun x -> x = w) xs) acc
        for x in xs do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkArrU16 (v: uint16) (w: uint16) : uint16[] =
    let a = Array.zeroCreate<uint16> 4
    a.[0] <- v
    a.[1] <- w
    a.[3] <- v
    a

let cellArrayU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let a = mkArrU16 v w
        let mutable j = 0
        while j < a.Length do
            acc <- mix acc (int64 a.[j])
            j <- j + 1
        let b = [| w; v |]
        acc <- mix acc (int64 b.[0] * 3L + int64 b.[1])
        let c = Array.map (fun x -> x) a
        acc <- mix acc (int64 c.[1])
        let d = Array.create 3 v
        acc <- mix acc (int64 d.[2])
        let e = Array.init 3 (fun k -> if k = 1 then v else w)
        acc <- mix acc (int64 e.[1] * 3L + int64 e.[2])
        for x in a do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkOptU16 (i: int) (v: uint16) : uint16 option = if i % 5 = 4 then None else Some v
let private readOptU16 (o: uint16 option) : int64 =
    match o with
    | Some x -> int64 x
    | None -> 23L

let cellOptionU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (readOptU16 (mkOptU16 i v))
        let o2 = Option.map (fun x -> x) (mkOptU16 i w)
        acc <- mix acc (readOptU16 o2)
        acc <- mix acc (int64 (defaultArg (mkOptU16 i v) w))
        acc <- mix acc (if (mkOptU16 i v).IsSome then 1L else 0L)
        i <- i + 1
    acc


let private mkVOptU16 (i: int) (v: uint16) : uint16 voption = if i % 5 = 4 then ValueNone else ValueSome v
let private readVOptU16 (o: uint16 voption) : int64 =
    match o with
    | ValueSome x -> int64 x
    | ValueNone -> 23L

let cellVOptionU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (readVOptU16 (mkVOptU16 i v))
        acc <- mix acc (readVOptU16 (mkVOptU16 (i + 1) w))
        i <- i + 1
    acc


let private mkResU16 (i: int) (v: uint16) (w: uint16) : Result<uint16, uint16> = if i % 3 = 0 then Error w else Ok v
let private readResU16 (r: Result<uint16, uint16>) : int64 =
    match r with
    | Ok x -> int64 x
    | Error y -> int64 y * 3L

let cellResultU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (readResU16 (mkResU16 i v w))
        acc <- mix acc (readResU16 (mkResU16 (i + 1) w v))
        i <- i + 1
    acc


let private applyFnU16 (f: int -> uint16) (n: int) : uint16 = f n
let private makeChooserU16 (v: uint16) (w: uint16) : int -> uint16 = fun n -> if n % 2 = 0 then v else w

let cellClosureU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let f = makeChooserU16 v w
        acc <- mix acc (int64 (applyFnU16 f i))
        acc <- mix acc (int64 (applyFnU16 f (i + 1)))
        let g = fun (n: int) -> if n % 3 = 0 then v else w
        acc <- mix acc (int64 (applyFnU16 g i))
        acc <- mix acc (int64 (applyFnU16 g (i + 1)))
        i <- i + 1
    acc


let private runTwiceU16 (f: unit -> unit) : unit =
    f ()
    f ()
    f ()

let cellRefCellU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let mutable m = v
        let step = fun () -> m <- (if m = v then w else v)
        runTwiceU16 step
        acc <- mix acc (int64 m)
        m <- w
        runTwiceU16 step
        acc <- mix acc (int64 m)
        i <- i + 1
    acc


let cellTopLevelU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let k = i % 7
        let t =
            if k = 0 then top0U16
            elif k = 1 then top1U16
            elif k = 2 then top2U16
            elif k = 3 then top3U16
            elif k = 4 then top4U16
            elif k = 5 then top5U16
            else top6U16
        acc <- mix acc (int64 t)
        topMutU16 <- t
        acc <- mix acc (int64 topMutU16)
        acc <- mix acc (int64 topArrU16.[k])
        acc <- mix acc (int64 (List.item k topListU16))
        acc <- mix acc (int64 topComputedU16)
        i <- i + 1
    acc


let rec private passU16 (n: int) (x: uint16) (pad: string) (y: uint16) : uint16 =
    if n <= 0 then (if pad.Length > 0 then x else y) else passU16 (n - 1) y pad x
let private manyU16 (a: uint16) (b: uint16) (c: uint16) (d: uint16) (e: uint16) (f: uint16) (g: uint16) (h: uint16) (k: int) : uint16 =
    if k % 8 = 0 then a elif k % 8 = 1 then b elif k % 8 = 2 then c elif k % 8 = 3 then d
    elif k % 8 = 4 then e elif k % 8 = 5 then f elif k % 8 = 6 then g else h

let cellFunArgU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (int64 (passU16 (i % 3) v "p" w))
        acc <- mix acc (int64 (manyU16 v w w v v v w w i))
        acc <- mix acc (int64 (manyU16 w v v w w w v v (i + 5)))
        i <- i + 1
    acc


let cellMapKeyU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let m = Map.ofList [ (v, i); (w, i + 1) ]
        acc <- mix acc (match Map.tryFind v m with Some n -> int64 n | None -> -1L)
        acc <- mix acc (if Map.containsKey w m then 1L else 0L)
        let x = pickU16 ((i + 5) % 7)
        acc <- mix acc (if Map.containsKey x m then 1L else 0L)
        let m2 = Map.add x 99 m
        acc <- mix acc (int64 (Map.find x m2))
        acc <- mix acc (int64 (Map.count m2))
        i <- i + 1
    acc


let cellMapValU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let m = Map.ofList [ (i, v); (i + 1, w) ]
        acc <- mix acc (int64 (Map.find i m))
        acc <- mix acc (match Map.tryFind (i + 1) m with Some x -> int64 x | None -> -1L)
        let m2 = Map.add (i + 2) v m
        acc <- mix acc (int64 (Map.find (i + 2) m2))
        i <- i + 1
    acc


let cellMapOrderU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let x = pickU16 ((i + 5) % 7)
        let m = Map.ofList [ (v, 1); (w, 2); (x, 3) ]
        acc <- Map.fold (fun a k n -> mix a (int64 k + int64 n)) acc m
        for KeyValue(k, n) in m do
            acc <- mix acc (int64 k * 3L + int64 n)
        acc <- List.fold (fun a (k, n) -> mix a (int64 k + int64 n)) acc (Map.toList m)
        i <- i + 1
    acc


let cellSetU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let x = pickU16 ((i + 5) % 7)
        let s = Set.ofList [ v; w; v ]
        acc <- mix acc (if Set.contains v s then 1L else 0L)
        acc <- mix acc (if Set.contains x s then 1L else 0L)
        acc <- mix acc (int64 (Set.count s))
        let s2 = Set.add x s
        acc <- mix acc (int64 (Set.count s2))
        acc <- mix acc (if Set.contains x s2 then 1L else 0L)
        i <- i + 1
    acc


let cellSetOrderU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let x = pickU16 ((i + 5) % 7)
        let s = Set.ofList [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (Set.toList s)
        acc <- mix acc (int64 (Set.minElement s))
        acc <- mix acc (int64 (Set.maxElement s))
        for k in s do
            acc <- mix acc (int64 k * 3L)
        i <- i + 1
    acc


let cellDictKeyU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let d = Dictionary<uint16, int>()
        d.[v] <- i
        d.[w] <- i + 1
        let x = pickU16 ((i + 5) % 7)
        acc <- mix acc (int64 d.[w])
        let found =
            match d.TryGetValue v with
            | true, n -> int64 n
            | _ -> -1L
        acc <- mix acc found
        acc <- mix acc (if d.ContainsKey x then 1L else 0L)
        acc <- mix acc (int64 d.Count)
        i <- i + 1
    acc


let cellDictValU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let d = Dictionary<int, uint16>()
        d.[i] <- v
        d.[i + 1] <- w
        acc <- mix acc (int64 d.[i])
        let found =
            match d.TryGetValue(i + 1) with
            | true, x -> int64 x
            | _ -> -1L
        acc <- mix acc found
        d.[i] <- w
        acc <- mix acc (int64 d.[i])
        i <- i + 1
    acc


let cellResizeArrayU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let ra = ResizeArray<uint16>()
        ra.Add v
        ra.Add w
        ra.Add v
        acc <- mix acc (int64 ra.[0] * 3L + int64 ra.[1])
        ra.[2] <- w
        acc <- mix acc (int64 ra.[2] + int64 ra.Count)
        for x in ra do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let cellHashSetU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let hs = HashSet<uint16>()
        acc <- mix acc (if hs.Add v then 1L else 0L)
        acc <- mix acc (if hs.Add w then 1L else 0L)
        acc <- mix acc (if hs.Add v then 1L else 0L)
        let x = pickU16 ((i + 5) % 7)
        acc <- mix acc (if hs.Contains x then 1L else 0L)
        acc <- mix acc (int64 hs.Count)
        i <- i + 1
    acc


let cellStackU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let st = Stack<uint16>()
        st.Push v
        st.Push w
        acc <- mix acc (int64 (st.Peek()))
        acc <- mix acc (int64 (st.Pop()) * 3L + int64 (st.Pop()) + int64 st.Count)
        i <- i + 1
    acc


let private mkAnonU16 (i: int) (v: uint16) (w: uint16) : {| A: int; V: uint16; W: uint16 |} = {| A = i; V = v; W = w |}

let cellAnonRecU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let r = mkAnonU16 i v w
        acc <- mix acc (int64 r.V * 3L + int64 r.W + int64 r.A)
        i <- i + 1
    acc


let cellGenericU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let b = gbox v i
        acc <- mix acc (int64 (gunbox b) + int64 b.Count)
        let p = gpair v "s"
        let q = gpair w v
        acc <- mix acc (int64 p.First + int64 p.Second.Length)
        acc <- mix acc (int64 q.Second * 3L + int64 q.First)
        let unpacked =
            match gun v i with
            | GSome(x, n) -> int64 x + int64 n
            | GNone -> 5L
        acc <- mix acc unpacked
        acc <- mix acc (int64 (gid w))
        acc <- mix acc (int64 (gfirst (v, "g")))
        i <- i + 1
    acc


let cellLazyU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let l = lazy (if i % 2 = 0 then v else w)
        acc <- mix acc (int64 l.Value)
        acc <- mix acc (int64 (l.Force()))
        i <- i + 1
    acc


let private riskyU16 (i: int) (v: uint16) : uint16 = if i % 3 = 0 then failwith "boom" else v

let cellTryWithU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let r =
            try
                riskyU16 i v
            with _ ->
                w
        acc <- mix acc (int64 r)
        i <- i + 1
    acc


type OuterU16 = { Items: uint16[]; Pairs: (uint16 * string) list; Opt: uint16 option; Inner: NestInU16 }
and NestInU16 = { Deep: uint16; Name: string }
let private mkOuterU16 (v: uint16) (w: uint16) : OuterU16 =
    { Items = [| v; w |]; Pairs = [ (w, "a"); (v, "bc") ]; Opt = Some w; Inner = { Deep = v; Name = "n" } }

let cellNestedU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let o = mkOuterU16 v w
        acc <- mix acc (int64 o.Items.[0] * 3L + int64 o.Items.[1])
        for (x, s) in o.Pairs do
            acc <- mix acc (int64 x + int64 s.Length)
        acc <- mix acc (match o.Opt with Some x -> int64 x | None -> 0L)
        acc <- mix acc (int64 o.Inner.Deep)
        let opts = [ Some v; None; Some w ]
        for o2 in opts do
            acc <- mix acc (match o2 with Some x -> int64 x | None -> 9L)
        let ot = Some(v, w)
        acc <- mix acc (match ot with Some(a, b) -> int64 a * 3L + int64 b | None -> 0L)
        i <- i + 1
    acc


let cellArithU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (int64 (v + w))
        acc <- mix acc (int64 (v - w))
        acc <- mix acc (int64 (v * 3us))
        acc <- mix acc (int64 (v * w))
        acc <- mix acc (int64 (v / 3us))
        acc <- mix acc (int64 (v % 7us))
        acc <- mix acc (int64 (v + 1us))
        acc <- mix acc (int64 (v - 1us))
        i <- i + 1
    acc


let cellBitsU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (int64 (v >>> 3))
        acc <- mix acc (int64 (v <<< 2))
        acc <- mix acc (int64 (v >>> (i % 7)))
        acc <- mix acc (int64 (v &&& w))
        acc <- mix acc (int64 (v ||| w))
        acc <- mix acc (int64 (v ^^^ w))
        acc <- mix acc (int64 (~~~v))
        i <- i + 1
    acc


let cellCompareU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (if v < w then 1L else 0L)
        acc <- mix acc (if v <= w then 1L else 0L)
        acc <- mix acc (if v > w then 1L else 0L)
        acc <- mix acc (if v >= w then 1L else 0L)
        acc <- mix acc (if v = w then 1L else 0L)
        acc <- mix acc (if v <> w then 1L else 0L)
        acc <- mix acc (int64 (max v w))
        acc <- mix acc (int64 (min v w))
        acc <- mix acc (int64 (compare v w))
        i <- i + 1
    acc


let cellConvertU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (int64 (sbyte v))
        acc <- mix acc (int64 (byte v))
        acc <- mix acc (int64 (int16 v))
        acc <- mix acc (int64 (uint16 v))
        acc <- mix acc (int64 (int32 v))
        acc <- mix acc (int64 (uint32 v))
        acc <- mix acc (int64 v)
        acc <- mix acc (int64 (uint64 v))
        acc <- mix acc (int64 (char (uint16 v)))
        i <- i + 1
    acc


let cellToFloatU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (int64 (float v / 8.0))
        acc <- mix acc (if float v < 0.0 then 1L else 0L)
        i <- i + 1
    acc


let cellToStringU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let s = string v
        for c in s do
            acc <- mix acc (int64 c)
        let s2 = v.ToString()
        acc <- mix acc (int64 s2.Length)
        i <- i + 1
    acc


let cellHashU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        acc <- mix acc (int64 (hash v))
        i <- i + 1
    acc


let cellSortU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let x = pickU16 ((i + 5) % 7)
        let xs = [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sort xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortDescending xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortBy (fun k -> k) xs)
        acc <- mix acc (int64 (List.max xs))
        acc <- mix acc (int64 (List.min xs))
        let arr = [| v; w; x |]
        let sorted = Array.sort arr
        acc <- mix acc (int64 sorted.[0] * 3L + int64 sorted.[2])
        i <- i + 1
    acc


let cellListEqU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let x = pickU16 ((i + 5) % 7)
        let xs = [ v; w; v ]
        acc <- mix acc (if List.contains x xs then 1L else 0L)
        acc <- mix acc (if List.contains w xs then 1L else 0L)
        acc <- mix acc (int64 (List.length (List.distinct xs)))
        acc <- mix acc (match List.tryFind (fun k -> k = w) xs with Some k -> int64 k | None -> -7L)
        acc <- mix acc (if List.exists (fun k -> k = x) xs then 1L else 0L)
        acc <- mix acc (match List.tryFindIndex (fun k -> k = w) xs with Some n -> int64 n | None -> -7L)
        i <- i + 1
    acc


let cellMatchConstU16 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU16 (i % 7)
        let w = pickU16 ((i + 3) % 7)
        let r =
            match v with
            | 65535us -> 1L
            | 32768us -> 2L
            | 1us -> 3L
            | 0us -> 4L
            | 40000us -> 5L
            | 32767us -> 6L
            | 256us -> 7L
            | _ -> 0L
        acc <- mix acc r
        i <- i + 1
    acc


// ---------------------------------------------------------------------------
// int32
// ---------------------------------------------------------------------------

let private pickI32 (k: int) : int32 =
    if k = 0 then -2147483648
    elif k = 1 then 2147483647
    elif k = 2 then 0x7FFFFFF2
    elif k = 3 then -14
    elif k = 4 then 0x10000000
    elif k = 5 then 0x20000000
    elif k = 6 then 0x40000000
    elif k = 7 then -1073741825
    elif k = 8 then -1
    elif k = 9 then 0
    else -268435457

let private top0I32 : int32 = -2147483648
let private top1I32 : int32 = 2147483647
let private top2I32 : int32 = 0x7FFFFFF2
let private top3I32 : int32 = -14
let private top4I32 : int32 = 0x10000000
let private top5I32 : int32 = 0x20000000
let private top6I32 : int32 = 0x40000000
let private top7I32 : int32 = -1073741825
let private top8I32 : int32 = -1
let private top9I32 : int32 = 0
let private top10I32 : int32 = -268435457
let mutable private topMutI32 : int32 = -2147483648
let private topArrI32 : int32[] = [| -2147483648; 2147483647; 0x7FFFFFF2; -14; 0x10000000; 0x20000000; 0x40000000; -1073741825; -1; 0; -268435457 |]
let private topListI32 : int32 list = [ -2147483648; 2147483647; 0x7FFFFFF2; -14; 0x10000000; 0x20000000; 0x40000000; -1073741825; -1; 0; -268435457 ]
let private topComputedI32 : int32 = pickI32 2


type RecAI32 = { A: int; V: int32; Z: string }
type RecMI32 = { mutable M: int32; Tail: int }
let private mkRecAI32 (i: int) (v: int32) : RecAI32 = { A = i; V = v; Z = "z" }
let private mkRecMI32 (i: int) (v: int32) : RecMI32 = { M = v; Tail = i }
let private readRecAI32 (r: RecAI32) : int64 = int64 r.V * 3L + int64 r.A + int64 r.Z.Length

let cellRecordI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let r = mkRecAI32 i v
        let m = mkRecMI32 i v
        acc <- mix acc (readRecAI32 r)
        acc <- mix acc (int64 m.M)
        m.M <- w
        acc <- mix acc (int64 m.M + int64 m.Tail)
        let r2 = { r with A = i + 1 }
        acc <- mix acc (int64 r2.V + int64 r2.A)
        i <- i + 1
    acc


type UnI32 =
    | UnAI32 of int32
    | UnBI32 of int * int32 * string
    | UnCI32
    | UnDI32 of first: int32 * second: int32
let private mkUnI32 (i: int) (v: int32) (w: int32) : UnI32 =
    if i % 4 = 0 then UnAI32 v
    elif i % 4 = 1 then UnBI32(i, v, "u")
    elif i % 4 = 2 then UnCI32
    else UnDI32(v, w)
let private readUnI32 (u: UnI32) : int64 =
    match u with
    | UnAI32 x -> int64 x
    | UnBI32(n, x, s) -> int64 x * 5L + int64 n + int64 s.Length
    | UnCI32 -> 17L
    | UnDI32(a, b) -> int64 a * 7L + int64 b

let cellUnionI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (readUnI32 (mkUnI32 i v w))
        acc <- mix acc (readUnI32 (mkUnI32 (i + 1) w v))
        i <- i + 1
    acc


type ClsI32(seed: int32, label: string) =
    let mutable cur = seed
    member _.Seed = seed
    member _.Cur
        with get () = cur
        and set (x: int32) = cur <- x
    member _.Label = label
    member _.Swap(x: int32) : int32 =
        let old = cur
        cur <- x
        old

let cellClassI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let c = ClsI32(v, "c")
        acc <- mix acc (int64 c.Seed)
        acc <- mix acc (int64 (c.Swap w))
        acc <- mix acc (int64 c.Cur)
        c.Cur <- v
        acc <- mix acc (int64 c.Cur + int64 c.Label.Length)
        i <- i + 1
    acc


let private mkTupI32 (i: int) (v: int32) (w: int32) : int * int32 * string * int32 = (i, v, "t", w)
let private readTupI32 (t: int * int32 * string * int32) : int64 =
    let (n, a, s, b) = t
    int64 a * 3L + int64 b + int64 n + int64 s.Length
let private swapPairI32 (p: int32 * int32) : int32 * int32 = (snd p, fst p)

let cellTupleI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (readTupI32 (mkTupI32 i v w))
        let (a, b) = swapPairI32 (v, w)
        acc <- mix acc (int64 a * 3L + int64 b)
        i <- i + 1
    acc


let private mkListI32 (v: int32) (w: int32) : int32 list = [ v; w; v ]
let rec private sumListI32 (xs: int32 list) (acc: int64) : int64 =
    match xs with
    | [] -> acc
    | x :: rest -> sumListI32 rest (mix acc (int64 x))

let cellListI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let xs = mkListI32 v w
        acc <- sumListI32 xs acc
        acc <- sumListI32 (List.rev xs) acc
        acc <- sumListI32 (List.map (fun x -> x) xs) acc
        acc <- mix acc (int64 (List.head xs))
        acc <- sumListI32 (xs @ [ w ]) acc
        acc <- List.fold (fun a x -> mix a (int64 x)) acc xs
        acc <- sumListI32 (List.filter (fun x -> x = w) xs) acc
        for x in xs do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkArrI32 (v: int32) (w: int32) : int32[] =
    let a = Array.zeroCreate<int32> 4
    a.[0] <- v
    a.[1] <- w
    a.[3] <- v
    a

let cellArrayI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let a = mkArrI32 v w
        let mutable j = 0
        while j < a.Length do
            acc <- mix acc (int64 a.[j])
            j <- j + 1
        let b = [| w; v |]
        acc <- mix acc (int64 b.[0] * 3L + int64 b.[1])
        let c = Array.map (fun x -> x) a
        acc <- mix acc (int64 c.[1])
        let d = Array.create 3 v
        acc <- mix acc (int64 d.[2])
        let e = Array.init 3 (fun k -> if k = 1 then v else w)
        acc <- mix acc (int64 e.[1] * 3L + int64 e.[2])
        for x in a do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkOptI32 (i: int) (v: int32) : int32 option = if i % 5 = 4 then None else Some v
let private readOptI32 (o: int32 option) : int64 =
    match o with
    | Some x -> int64 x
    | None -> 23L

let cellOptionI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (readOptI32 (mkOptI32 i v))
        let o2 = Option.map (fun x -> x) (mkOptI32 i w)
        acc <- mix acc (readOptI32 o2)
        acc <- mix acc (int64 (defaultArg (mkOptI32 i v) w))
        acc <- mix acc (if (mkOptI32 i v).IsSome then 1L else 0L)
        i <- i + 1
    acc


let private mkVOptI32 (i: int) (v: int32) : int32 voption = if i % 5 = 4 then ValueNone else ValueSome v
let private readVOptI32 (o: int32 voption) : int64 =
    match o with
    | ValueSome x -> int64 x
    | ValueNone -> 23L

let cellVOptionI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (readVOptI32 (mkVOptI32 i v))
        acc <- mix acc (readVOptI32 (mkVOptI32 (i + 1) w))
        i <- i + 1
    acc


let private mkResI32 (i: int) (v: int32) (w: int32) : Result<int32, int32> = if i % 3 = 0 then Error w else Ok v
let private readResI32 (r: Result<int32, int32>) : int64 =
    match r with
    | Ok x -> int64 x
    | Error y -> int64 y * 3L

let cellResultI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (readResI32 (mkResI32 i v w))
        acc <- mix acc (readResI32 (mkResI32 (i + 1) w v))
        i <- i + 1
    acc


let private applyFnI32 (f: int -> int32) (n: int) : int32 = f n
let private makeChooserI32 (v: int32) (w: int32) : int -> int32 = fun n -> if n % 2 = 0 then v else w

let cellClosureI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let f = makeChooserI32 v w
        acc <- mix acc (int64 (applyFnI32 f i))
        acc <- mix acc (int64 (applyFnI32 f (i + 1)))
        let g = fun (n: int) -> if n % 3 = 0 then v else w
        acc <- mix acc (int64 (applyFnI32 g i))
        acc <- mix acc (int64 (applyFnI32 g (i + 1)))
        i <- i + 1
    acc


let private runTwiceI32 (f: unit -> unit) : unit =
    f ()
    f ()
    f ()

let cellRefCellI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let mutable m = v
        let step = fun () -> m <- (if m = v then w else v)
        runTwiceI32 step
        acc <- mix acc (int64 m)
        m <- w
        runTwiceI32 step
        acc <- mix acc (int64 m)
        i <- i + 1
    acc


let cellTopLevelI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let k = i % 11
        let t =
            if k = 0 then top0I32
            elif k = 1 then top1I32
            elif k = 2 then top2I32
            elif k = 3 then top3I32
            elif k = 4 then top4I32
            elif k = 5 then top5I32
            elif k = 6 then top6I32
            elif k = 7 then top7I32
            elif k = 8 then top8I32
            elif k = 9 then top9I32
            else top10I32
        acc <- mix acc (int64 t)
        topMutI32 <- t
        acc <- mix acc (int64 topMutI32)
        acc <- mix acc (int64 topArrI32.[k])
        acc <- mix acc (int64 (List.item k topListI32))
        acc <- mix acc (int64 topComputedI32)
        i <- i + 1
    acc


let rec private passI32 (n: int) (x: int32) (pad: string) (y: int32) : int32 =
    if n <= 0 then (if pad.Length > 0 then x else y) else passI32 (n - 1) y pad x
let private manyI32 (a: int32) (b: int32) (c: int32) (d: int32) (e: int32) (f: int32) (g: int32) (h: int32) (k: int) : int32 =
    if k % 8 = 0 then a elif k % 8 = 1 then b elif k % 8 = 2 then c elif k % 8 = 3 then d
    elif k % 8 = 4 then e elif k % 8 = 5 then f elif k % 8 = 6 then g else h

let cellFunArgI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (int64 (passI32 (i % 3) v "p" w))
        acc <- mix acc (int64 (manyI32 v w w v v v w w i))
        acc <- mix acc (int64 (manyI32 w v v w w w v v (i + 5)))
        i <- i + 1
    acc


let cellMapKeyI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let m = Map.ofList [ (v, i); (w, i + 1) ]
        acc <- mix acc (match Map.tryFind v m with Some n -> int64 n | None -> -1L)
        acc <- mix acc (if Map.containsKey w m then 1L else 0L)
        let x = pickI32 ((i + 5) % 11)
        acc <- mix acc (if Map.containsKey x m then 1L else 0L)
        let m2 = Map.add x 99 m
        acc <- mix acc (int64 (Map.find x m2))
        acc <- mix acc (int64 (Map.count m2))
        i <- i + 1
    acc


let cellMapValI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let m = Map.ofList [ (i, v); (i + 1, w) ]
        acc <- mix acc (int64 (Map.find i m))
        acc <- mix acc (match Map.tryFind (i + 1) m with Some x -> int64 x | None -> -1L)
        let m2 = Map.add (i + 2) v m
        acc <- mix acc (int64 (Map.find (i + 2) m2))
        i <- i + 1
    acc


let cellMapOrderI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let x = pickI32 ((i + 5) % 11)
        let m = Map.ofList [ (v, 1); (w, 2); (x, 3) ]
        acc <- Map.fold (fun a k n -> mix a (int64 k + int64 n)) acc m
        for KeyValue(k, n) in m do
            acc <- mix acc (int64 k * 3L + int64 n)
        acc <- List.fold (fun a (k, n) -> mix a (int64 k + int64 n)) acc (Map.toList m)
        i <- i + 1
    acc


let cellSetI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let x = pickI32 ((i + 5) % 11)
        let s = Set.ofList [ v; w; v ]
        acc <- mix acc (if Set.contains v s then 1L else 0L)
        acc <- mix acc (if Set.contains x s then 1L else 0L)
        acc <- mix acc (int64 (Set.count s))
        let s2 = Set.add x s
        acc <- mix acc (int64 (Set.count s2))
        acc <- mix acc (if Set.contains x s2 then 1L else 0L)
        i <- i + 1
    acc


let cellSetOrderI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let x = pickI32 ((i + 5) % 11)
        let s = Set.ofList [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (Set.toList s)
        acc <- mix acc (int64 (Set.minElement s))
        acc <- mix acc (int64 (Set.maxElement s))
        for k in s do
            acc <- mix acc (int64 k * 3L)
        i <- i + 1
    acc


let cellDictKeyI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let d = Dictionary<int32, int>()
        d.[v] <- i
        d.[w] <- i + 1
        let x = pickI32 ((i + 5) % 11)
        acc <- mix acc (int64 d.[w])
        let found =
            match d.TryGetValue v with
            | true, n -> int64 n
            | _ -> -1L
        acc <- mix acc found
        acc <- mix acc (if d.ContainsKey x then 1L else 0L)
        acc <- mix acc (int64 d.Count)
        i <- i + 1
    acc


let cellDictValI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let d = Dictionary<int, int32>()
        d.[i] <- v
        d.[i + 1] <- w
        acc <- mix acc (int64 d.[i])
        let found =
            match d.TryGetValue(i + 1) with
            | true, x -> int64 x
            | _ -> -1L
        acc <- mix acc found
        d.[i] <- w
        acc <- mix acc (int64 d.[i])
        i <- i + 1
    acc


let cellResizeArrayI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let ra = ResizeArray<int32>()
        ra.Add v
        ra.Add w
        ra.Add v
        acc <- mix acc (int64 ra.[0] * 3L + int64 ra.[1])
        ra.[2] <- w
        acc <- mix acc (int64 ra.[2] + int64 ra.Count)
        for x in ra do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let cellHashSetI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let hs = HashSet<int32>()
        acc <- mix acc (if hs.Add v then 1L else 0L)
        acc <- mix acc (if hs.Add w then 1L else 0L)
        acc <- mix acc (if hs.Add v then 1L else 0L)
        let x = pickI32 ((i + 5) % 11)
        acc <- mix acc (if hs.Contains x then 1L else 0L)
        acc <- mix acc (int64 hs.Count)
        i <- i + 1
    acc


let cellStackI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let st = Stack<int32>()
        st.Push v
        st.Push w
        acc <- mix acc (int64 (st.Peek()))
        acc <- mix acc (int64 (st.Pop()) * 3L + int64 (st.Pop()) + int64 st.Count)
        i <- i + 1
    acc


let private mkAnonI32 (i: int) (v: int32) (w: int32) : {| A: int; V: int32; W: int32 |} = {| A = i; V = v; W = w |}

let cellAnonRecI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let r = mkAnonI32 i v w
        acc <- mix acc (int64 r.V * 3L + int64 r.W + int64 r.A)
        i <- i + 1
    acc


let cellGenericI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let b = gbox v i
        acc <- mix acc (int64 (gunbox b) + int64 b.Count)
        let p = gpair v "s"
        let q = gpair w v
        acc <- mix acc (int64 p.First + int64 p.Second.Length)
        acc <- mix acc (int64 q.Second * 3L + int64 q.First)
        let unpacked =
            match gun v i with
            | GSome(x, n) -> int64 x + int64 n
            | GNone -> 5L
        acc <- mix acc unpacked
        acc <- mix acc (int64 (gid w))
        acc <- mix acc (int64 (gfirst (v, "g")))
        i <- i + 1
    acc


let cellLazyI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let l = lazy (if i % 2 = 0 then v else w)
        acc <- mix acc (int64 l.Value)
        acc <- mix acc (int64 (l.Force()))
        i <- i + 1
    acc


let private riskyI32 (i: int) (v: int32) : int32 = if i % 3 = 0 then failwith "boom" else v

let cellTryWithI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let r =
            try
                riskyI32 i v
            with _ ->
                w
        acc <- mix acc (int64 r)
        i <- i + 1
    acc


type OuterI32 = { Items: int32[]; Pairs: (int32 * string) list; Opt: int32 option; Inner: NestInI32 }
and NestInI32 = { Deep: int32; Name: string }
let private mkOuterI32 (v: int32) (w: int32) : OuterI32 =
    { Items = [| v; w |]; Pairs = [ (w, "a"); (v, "bc") ]; Opt = Some w; Inner = { Deep = v; Name = "n" } }

let cellNestedI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let o = mkOuterI32 v w
        acc <- mix acc (int64 o.Items.[0] * 3L + int64 o.Items.[1])
        for (x, s) in o.Pairs do
            acc <- mix acc (int64 x + int64 s.Length)
        acc <- mix acc (match o.Opt with Some x -> int64 x | None -> 0L)
        acc <- mix acc (int64 o.Inner.Deep)
        let opts = [ Some v; None; Some w ]
        for o2 in opts do
            acc <- mix acc (match o2 with Some x -> int64 x | None -> 9L)
        let ot = Some(v, w)
        acc <- mix acc (match ot with Some(a, b) -> int64 a * 3L + int64 b | None -> 0L)
        i <- i + 1
    acc


let cellArithI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (int64 (v + w))
        acc <- mix acc (int64 (v - w))
        acc <- mix acc (int64 (v * 3))
        acc <- mix acc (int64 (v * w))
        acc <- mix acc (int64 (v / 3))
        acc <- mix acc (int64 (v % 7))
        acc <- mix acc (int64 (v + 1))
        acc <- mix acc (int64 (v - 1))
        i <- i + 1
    acc


let cellBitsI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (int64 (v >>> 3))
        acc <- mix acc (int64 (v <<< 2))
        acc <- mix acc (int64 (v >>> (i % 7)))
        acc <- mix acc (int64 (v &&& w))
        acc <- mix acc (int64 (v ||| w))
        acc <- mix acc (int64 (v ^^^ w))
        acc <- mix acc (int64 (~~~v))
        i <- i + 1
    acc


let cellCompareI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (if v < w then 1L else 0L)
        acc <- mix acc (if v <= w then 1L else 0L)
        acc <- mix acc (if v > w then 1L else 0L)
        acc <- mix acc (if v >= w then 1L else 0L)
        acc <- mix acc (if v = w then 1L else 0L)
        acc <- mix acc (if v <> w then 1L else 0L)
        acc <- mix acc (int64 (max v w))
        acc <- mix acc (int64 (min v w))
        acc <- mix acc (int64 (compare v w))
        i <- i + 1
    acc


let cellConvertI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (int64 (sbyte v))
        acc <- mix acc (int64 (byte v))
        acc <- mix acc (int64 (int16 v))
        acc <- mix acc (int64 (uint16 v))
        acc <- mix acc (int64 (int32 v))
        acc <- mix acc (int64 (uint32 v))
        acc <- mix acc (int64 v)
        acc <- mix acc (int64 (uint64 v))
        acc <- mix acc (int64 (char (uint16 v)))
        i <- i + 1
    acc


let cellToFloatI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (int64 (float v / 8.0))
        acc <- mix acc (if float v < 0.0 then 1L else 0L)
        i <- i + 1
    acc


let cellToStringI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let s = string v
        for c in s do
            acc <- mix acc (int64 c)
        let s2 = v.ToString()
        acc <- mix acc (int64 s2.Length)
        i <- i + 1
    acc


let cellHashI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        acc <- mix acc (int64 (hash v))
        i <- i + 1
    acc


let cellSortI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let x = pickI32 ((i + 5) % 11)
        let xs = [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sort xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortDescending xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortBy (fun k -> k) xs)
        acc <- mix acc (int64 (List.max xs))
        acc <- mix acc (int64 (List.min xs))
        let arr = [| v; w; x |]
        let sorted = Array.sort arr
        acc <- mix acc (int64 sorted.[0] * 3L + int64 sorted.[2])
        i <- i + 1
    acc


let cellListEqI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let x = pickI32 ((i + 5) % 11)
        let xs = [ v; w; v ]
        acc <- mix acc (if List.contains x xs then 1L else 0L)
        acc <- mix acc (if List.contains w xs then 1L else 0L)
        acc <- mix acc (int64 (List.length (List.distinct xs)))
        acc <- mix acc (match List.tryFind (fun k -> k = w) xs with Some k -> int64 k | None -> -7L)
        acc <- mix acc (if List.exists (fun k -> k = x) xs then 1L else 0L)
        acc <- mix acc (match List.tryFindIndex (fun k -> k = w) xs with Some n -> int64 n | None -> -7L)
        i <- i + 1
    acc


let cellMatchConstI32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI32 (i % 11)
        let w = pickI32 ((i + 3) % 11)
        let r =
            match v with
            | -2147483648 -> 1L
            | 2147483647 -> 2L
            | 0x7FFFFFF2 -> 3L
            | -14 -> 4L
            | 0x10000000 -> 5L
            | 0x20000000 -> 6L
            | 0x40000000 -> 7L
            | -1073741825 -> 8L
            | -1 -> 9L
            | 0 -> 10L
            | -268435457 -> 11L
            | _ -> 0L
        acc <- mix acc r
        i <- i + 1
    acc


// ---------------------------------------------------------------------------
// uint32
// ---------------------------------------------------------------------------

let private pickU32 (k: int) : uint32 =
    if k = 0 then 0xFFFFFFFFu
    elif k = 1 then 0x80000000u
    elif k = 2 then 0x80000001u
    elif k = 3 then 0x7FFFFFFFu
    elif k = 4 then 0x10000000u
    elif k = 5 then 0xF0000000u
    elif k = 6 then 0x20000000u
    elif k = 7 then 0u
    elif k = 8 then 0x40000000u
    elif k = 9 then 0xDEADBEEFu
    else 1u

let private top0U32 : uint32 = 0xFFFFFFFFu
let private top1U32 : uint32 = 0x80000000u
let private top2U32 : uint32 = 0x80000001u
let private top3U32 : uint32 = 0x7FFFFFFFu
let private top4U32 : uint32 = 0x10000000u
let private top5U32 : uint32 = 0xF0000000u
let private top6U32 : uint32 = 0x20000000u
let private top7U32 : uint32 = 0u
let private top8U32 : uint32 = 0x40000000u
let private top9U32 : uint32 = 0xDEADBEEFu
let private top10U32 : uint32 = 1u
let mutable private topMutU32 : uint32 = 0xFFFFFFFFu
let private topArrU32 : uint32[] = [| 0xFFFFFFFFu; 0x80000000u; 0x80000001u; 0x7FFFFFFFu; 0x10000000u; 0xF0000000u; 0x20000000u; 0u; 0x40000000u; 0xDEADBEEFu; 1u |]
let private topListU32 : uint32 list = [ 0xFFFFFFFFu; 0x80000000u; 0x80000001u; 0x7FFFFFFFu; 0x10000000u; 0xF0000000u; 0x20000000u; 0u; 0x40000000u; 0xDEADBEEFu; 1u ]
let private topComputedU32 : uint32 = pickU32 2


type RecAU32 = { A: int; V: uint32; Z: string }
type RecMU32 = { mutable M: uint32; Tail: int }
let private mkRecAU32 (i: int) (v: uint32) : RecAU32 = { A = i; V = v; Z = "z" }
let private mkRecMU32 (i: int) (v: uint32) : RecMU32 = { M = v; Tail = i }
let private readRecAU32 (r: RecAU32) : int64 = int64 r.V * 3L + int64 r.A + int64 r.Z.Length

let cellRecordU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let r = mkRecAU32 i v
        let m = mkRecMU32 i v
        acc <- mix acc (readRecAU32 r)
        acc <- mix acc (int64 m.M)
        m.M <- w
        acc <- mix acc (int64 m.M + int64 m.Tail)
        let r2 = { r with A = i + 1 }
        acc <- mix acc (int64 r2.V + int64 r2.A)
        i <- i + 1
    acc


type UnU32 =
    | UnAU32 of uint32
    | UnBU32 of int * uint32 * string
    | UnCU32
    | UnDU32 of first: uint32 * second: uint32
let private mkUnU32 (i: int) (v: uint32) (w: uint32) : UnU32 =
    if i % 4 = 0 then UnAU32 v
    elif i % 4 = 1 then UnBU32(i, v, "u")
    elif i % 4 = 2 then UnCU32
    else UnDU32(v, w)
let private readUnU32 (u: UnU32) : int64 =
    match u with
    | UnAU32 x -> int64 x
    | UnBU32(n, x, s) -> int64 x * 5L + int64 n + int64 s.Length
    | UnCU32 -> 17L
    | UnDU32(a, b) -> int64 a * 7L + int64 b

let cellUnionU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (readUnU32 (mkUnU32 i v w))
        acc <- mix acc (readUnU32 (mkUnU32 (i + 1) w v))
        i <- i + 1
    acc


type ClsU32(seed: uint32, label: string) =
    let mutable cur = seed
    member _.Seed = seed
    member _.Cur
        with get () = cur
        and set (x: uint32) = cur <- x
    member _.Label = label
    member _.Swap(x: uint32) : uint32 =
        let old = cur
        cur <- x
        old

let cellClassU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let c = ClsU32(v, "c")
        acc <- mix acc (int64 c.Seed)
        acc <- mix acc (int64 (c.Swap w))
        acc <- mix acc (int64 c.Cur)
        c.Cur <- v
        acc <- mix acc (int64 c.Cur + int64 c.Label.Length)
        i <- i + 1
    acc


let private mkTupU32 (i: int) (v: uint32) (w: uint32) : int * uint32 * string * uint32 = (i, v, "t", w)
let private readTupU32 (t: int * uint32 * string * uint32) : int64 =
    let (n, a, s, b) = t
    int64 a * 3L + int64 b + int64 n + int64 s.Length
let private swapPairU32 (p: uint32 * uint32) : uint32 * uint32 = (snd p, fst p)

let cellTupleU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (readTupU32 (mkTupU32 i v w))
        let (a, b) = swapPairU32 (v, w)
        acc <- mix acc (int64 a * 3L + int64 b)
        i <- i + 1
    acc


let private mkListU32 (v: uint32) (w: uint32) : uint32 list = [ v; w; v ]
let rec private sumListU32 (xs: uint32 list) (acc: int64) : int64 =
    match xs with
    | [] -> acc
    | x :: rest -> sumListU32 rest (mix acc (int64 x))

let cellListU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let xs = mkListU32 v w
        acc <- sumListU32 xs acc
        acc <- sumListU32 (List.rev xs) acc
        acc <- sumListU32 (List.map (fun x -> x) xs) acc
        acc <- mix acc (int64 (List.head xs))
        acc <- sumListU32 (xs @ [ w ]) acc
        acc <- List.fold (fun a x -> mix a (int64 x)) acc xs
        acc <- sumListU32 (List.filter (fun x -> x = w) xs) acc
        for x in xs do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkArrU32 (v: uint32) (w: uint32) : uint32[] =
    let a = Array.zeroCreate<uint32> 4
    a.[0] <- v
    a.[1] <- w
    a.[3] <- v
    a

let cellArrayU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let a = mkArrU32 v w
        let mutable j = 0
        while j < a.Length do
            acc <- mix acc (int64 a.[j])
            j <- j + 1
        let b = [| w; v |]
        acc <- mix acc (int64 b.[0] * 3L + int64 b.[1])
        let c = Array.map (fun x -> x) a
        acc <- mix acc (int64 c.[1])
        let d = Array.create 3 v
        acc <- mix acc (int64 d.[2])
        let e = Array.init 3 (fun k -> if k = 1 then v else w)
        acc <- mix acc (int64 e.[1] * 3L + int64 e.[2])
        for x in a do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkOptU32 (i: int) (v: uint32) : uint32 option = if i % 5 = 4 then None else Some v
let private readOptU32 (o: uint32 option) : int64 =
    match o with
    | Some x -> int64 x
    | None -> 23L

let cellOptionU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (readOptU32 (mkOptU32 i v))
        let o2 = Option.map (fun x -> x) (mkOptU32 i w)
        acc <- mix acc (readOptU32 o2)
        acc <- mix acc (int64 (defaultArg (mkOptU32 i v) w))
        acc <- mix acc (if (mkOptU32 i v).IsSome then 1L else 0L)
        i <- i + 1
    acc


let private mkVOptU32 (i: int) (v: uint32) : uint32 voption = if i % 5 = 4 then ValueNone else ValueSome v
let private readVOptU32 (o: uint32 voption) : int64 =
    match o with
    | ValueSome x -> int64 x
    | ValueNone -> 23L

let cellVOptionU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (readVOptU32 (mkVOptU32 i v))
        acc <- mix acc (readVOptU32 (mkVOptU32 (i + 1) w))
        i <- i + 1
    acc


let private mkResU32 (i: int) (v: uint32) (w: uint32) : Result<uint32, uint32> = if i % 3 = 0 then Error w else Ok v
let private readResU32 (r: Result<uint32, uint32>) : int64 =
    match r with
    | Ok x -> int64 x
    | Error y -> int64 y * 3L

let cellResultU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (readResU32 (mkResU32 i v w))
        acc <- mix acc (readResU32 (mkResU32 (i + 1) w v))
        i <- i + 1
    acc


let private applyFnU32 (f: int -> uint32) (n: int) : uint32 = f n
let private makeChooserU32 (v: uint32) (w: uint32) : int -> uint32 = fun n -> if n % 2 = 0 then v else w

let cellClosureU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let f = makeChooserU32 v w
        acc <- mix acc (int64 (applyFnU32 f i))
        acc <- mix acc (int64 (applyFnU32 f (i + 1)))
        let g = fun (n: int) -> if n % 3 = 0 then v else w
        acc <- mix acc (int64 (applyFnU32 g i))
        acc <- mix acc (int64 (applyFnU32 g (i + 1)))
        i <- i + 1
    acc


let private runTwiceU32 (f: unit -> unit) : unit =
    f ()
    f ()
    f ()

let cellRefCellU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let mutable m = v
        let step = fun () -> m <- (if m = v then w else v)
        runTwiceU32 step
        acc <- mix acc (int64 m)
        m <- w
        runTwiceU32 step
        acc <- mix acc (int64 m)
        i <- i + 1
    acc


let cellTopLevelU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let k = i % 11
        let t =
            if k = 0 then top0U32
            elif k = 1 then top1U32
            elif k = 2 then top2U32
            elif k = 3 then top3U32
            elif k = 4 then top4U32
            elif k = 5 then top5U32
            elif k = 6 then top6U32
            elif k = 7 then top7U32
            elif k = 8 then top8U32
            elif k = 9 then top9U32
            else top10U32
        acc <- mix acc (int64 t)
        topMutU32 <- t
        acc <- mix acc (int64 topMutU32)
        acc <- mix acc (int64 topArrU32.[k])
        acc <- mix acc (int64 (List.item k topListU32))
        acc <- mix acc (int64 topComputedU32)
        i <- i + 1
    acc


let rec private passU32 (n: int) (x: uint32) (pad: string) (y: uint32) : uint32 =
    if n <= 0 then (if pad.Length > 0 then x else y) else passU32 (n - 1) y pad x
let private manyU32 (a: uint32) (b: uint32) (c: uint32) (d: uint32) (e: uint32) (f: uint32) (g: uint32) (h: uint32) (k: int) : uint32 =
    if k % 8 = 0 then a elif k % 8 = 1 then b elif k % 8 = 2 then c elif k % 8 = 3 then d
    elif k % 8 = 4 then e elif k % 8 = 5 then f elif k % 8 = 6 then g else h

let cellFunArgU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (int64 (passU32 (i % 3) v "p" w))
        acc <- mix acc (int64 (manyU32 v w w v v v w w i))
        acc <- mix acc (int64 (manyU32 w v v w w w v v (i + 5)))
        i <- i + 1
    acc


let cellMapKeyU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let m = Map.ofList [ (v, i); (w, i + 1) ]
        acc <- mix acc (match Map.tryFind v m with Some n -> int64 n | None -> -1L)
        acc <- mix acc (if Map.containsKey w m then 1L else 0L)
        let x = pickU32 ((i + 5) % 11)
        acc <- mix acc (if Map.containsKey x m then 1L else 0L)
        let m2 = Map.add x 99 m
        acc <- mix acc (int64 (Map.find x m2))
        acc <- mix acc (int64 (Map.count m2))
        i <- i + 1
    acc


let cellMapValU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let m = Map.ofList [ (i, v); (i + 1, w) ]
        acc <- mix acc (int64 (Map.find i m))
        acc <- mix acc (match Map.tryFind (i + 1) m with Some x -> int64 x | None -> -1L)
        let m2 = Map.add (i + 2) v m
        acc <- mix acc (int64 (Map.find (i + 2) m2))
        i <- i + 1
    acc


let cellMapOrderU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let x = pickU32 ((i + 5) % 11)
        let m = Map.ofList [ (v, 1); (w, 2); (x, 3) ]
        acc <- Map.fold (fun a k n -> mix a (int64 k + int64 n)) acc m
        for KeyValue(k, n) in m do
            acc <- mix acc (int64 k * 3L + int64 n)
        acc <- List.fold (fun a (k, n) -> mix a (int64 k + int64 n)) acc (Map.toList m)
        i <- i + 1
    acc


let cellSetU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let x = pickU32 ((i + 5) % 11)
        let s = Set.ofList [ v; w; v ]
        acc <- mix acc (if Set.contains v s then 1L else 0L)
        acc <- mix acc (if Set.contains x s then 1L else 0L)
        acc <- mix acc (int64 (Set.count s))
        let s2 = Set.add x s
        acc <- mix acc (int64 (Set.count s2))
        acc <- mix acc (if Set.contains x s2 then 1L else 0L)
        i <- i + 1
    acc


let cellSetOrderU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let x = pickU32 ((i + 5) % 11)
        let s = Set.ofList [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (Set.toList s)
        acc <- mix acc (int64 (Set.minElement s))
        acc <- mix acc (int64 (Set.maxElement s))
        for k in s do
            acc <- mix acc (int64 k * 3L)
        i <- i + 1
    acc


let cellDictKeyU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let d = Dictionary<uint32, int>()
        d.[v] <- i
        d.[w] <- i + 1
        let x = pickU32 ((i + 5) % 11)
        acc <- mix acc (int64 d.[w])
        let found =
            match d.TryGetValue v with
            | true, n -> int64 n
            | _ -> -1L
        acc <- mix acc found
        acc <- mix acc (if d.ContainsKey x then 1L else 0L)
        acc <- mix acc (int64 d.Count)
        i <- i + 1
    acc


let cellDictValU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let d = Dictionary<int, uint32>()
        d.[i] <- v
        d.[i + 1] <- w
        acc <- mix acc (int64 d.[i])
        let found =
            match d.TryGetValue(i + 1) with
            | true, x -> int64 x
            | _ -> -1L
        acc <- mix acc found
        d.[i] <- w
        acc <- mix acc (int64 d.[i])
        i <- i + 1
    acc


let cellResizeArrayU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let ra = ResizeArray<uint32>()
        ra.Add v
        ra.Add w
        ra.Add v
        acc <- mix acc (int64 ra.[0] * 3L + int64 ra.[1])
        ra.[2] <- w
        acc <- mix acc (int64 ra.[2] + int64 ra.Count)
        for x in ra do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let cellHashSetU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let hs = HashSet<uint32>()
        acc <- mix acc (if hs.Add v then 1L else 0L)
        acc <- mix acc (if hs.Add w then 1L else 0L)
        acc <- mix acc (if hs.Add v then 1L else 0L)
        let x = pickU32 ((i + 5) % 11)
        acc <- mix acc (if hs.Contains x then 1L else 0L)
        acc <- mix acc (int64 hs.Count)
        i <- i + 1
    acc


let cellStackU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let st = Stack<uint32>()
        st.Push v
        st.Push w
        acc <- mix acc (int64 (st.Peek()))
        acc <- mix acc (int64 (st.Pop()) * 3L + int64 (st.Pop()) + int64 st.Count)
        i <- i + 1
    acc


let private mkAnonU32 (i: int) (v: uint32) (w: uint32) : {| A: int; V: uint32; W: uint32 |} = {| A = i; V = v; W = w |}

let cellAnonRecU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let r = mkAnonU32 i v w
        acc <- mix acc (int64 r.V * 3L + int64 r.W + int64 r.A)
        i <- i + 1
    acc


let cellGenericU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let b = gbox v i
        acc <- mix acc (int64 (gunbox b) + int64 b.Count)
        let p = gpair v "s"
        let q = gpair w v
        acc <- mix acc (int64 p.First + int64 p.Second.Length)
        acc <- mix acc (int64 q.Second * 3L + int64 q.First)
        let unpacked =
            match gun v i with
            | GSome(x, n) -> int64 x + int64 n
            | GNone -> 5L
        acc <- mix acc unpacked
        acc <- mix acc (int64 (gid w))
        acc <- mix acc (int64 (gfirst (v, "g")))
        i <- i + 1
    acc


let cellLazyU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let l = lazy (if i % 2 = 0 then v else w)
        acc <- mix acc (int64 l.Value)
        acc <- mix acc (int64 (l.Force()))
        i <- i + 1
    acc


let private riskyU32 (i: int) (v: uint32) : uint32 = if i % 3 = 0 then failwith "boom" else v

let cellTryWithU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let r =
            try
                riskyU32 i v
            with _ ->
                w
        acc <- mix acc (int64 r)
        i <- i + 1
    acc


type OuterU32 = { Items: uint32[]; Pairs: (uint32 * string) list; Opt: uint32 option; Inner: NestInU32 }
and NestInU32 = { Deep: uint32; Name: string }
let private mkOuterU32 (v: uint32) (w: uint32) : OuterU32 =
    { Items = [| v; w |]; Pairs = [ (w, "a"); (v, "bc") ]; Opt = Some w; Inner = { Deep = v; Name = "n" } }

let cellNestedU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let o = mkOuterU32 v w
        acc <- mix acc (int64 o.Items.[0] * 3L + int64 o.Items.[1])
        for (x, s) in o.Pairs do
            acc <- mix acc (int64 x + int64 s.Length)
        acc <- mix acc (match o.Opt with Some x -> int64 x | None -> 0L)
        acc <- mix acc (int64 o.Inner.Deep)
        let opts = [ Some v; None; Some w ]
        for o2 in opts do
            acc <- mix acc (match o2 with Some x -> int64 x | None -> 9L)
        let ot = Some(v, w)
        acc <- mix acc (match ot with Some(a, b) -> int64 a * 3L + int64 b | None -> 0L)
        i <- i + 1
    acc


let cellArithU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (int64 (v + w))
        acc <- mix acc (int64 (v - w))
        acc <- mix acc (int64 (v * 3u))
        acc <- mix acc (int64 (v * w))
        acc <- mix acc (int64 (v / 3u))
        acc <- mix acc (int64 (v % 7u))
        acc <- mix acc (int64 (v + 1u))
        acc <- mix acc (int64 (v - 1u))
        i <- i + 1
    acc


let cellBitsU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (int64 (v >>> 3))
        acc <- mix acc (int64 (v <<< 2))
        acc <- mix acc (int64 (v >>> (i % 7)))
        acc <- mix acc (int64 (v &&& w))
        acc <- mix acc (int64 (v ||| w))
        acc <- mix acc (int64 (v ^^^ w))
        acc <- mix acc (int64 (~~~v))
        i <- i + 1
    acc


let cellCompareU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (if v < w then 1L else 0L)
        acc <- mix acc (if v <= w then 1L else 0L)
        acc <- mix acc (if v > w then 1L else 0L)
        acc <- mix acc (if v >= w then 1L else 0L)
        acc <- mix acc (if v = w then 1L else 0L)
        acc <- mix acc (if v <> w then 1L else 0L)
        acc <- mix acc (int64 (max v w))
        acc <- mix acc (int64 (min v w))
        acc <- mix acc (int64 (compare v w))
        i <- i + 1
    acc


let cellConvertU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (int64 (sbyte v))
        acc <- mix acc (int64 (byte v))
        acc <- mix acc (int64 (int16 v))
        acc <- mix acc (int64 (uint16 v))
        acc <- mix acc (int64 (int32 v))
        acc <- mix acc (int64 (uint32 v))
        acc <- mix acc (int64 v)
        acc <- mix acc (int64 (uint64 v))
        acc <- mix acc (int64 (char (uint16 v)))
        i <- i + 1
    acc


let cellToFloatU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (int64 (float v / 8.0))
        acc <- mix acc (if float v < 0.0 then 1L else 0L)
        i <- i + 1
    acc


let cellToStringU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let s = string v
        for c in s do
            acc <- mix acc (int64 c)
        let s2 = v.ToString()
        acc <- mix acc (int64 s2.Length)
        i <- i + 1
    acc


let cellHashU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        acc <- mix acc (int64 (hash v))
        i <- i + 1
    acc


let cellSortU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let x = pickU32 ((i + 5) % 11)
        let xs = [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sort xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortDescending xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortBy (fun k -> k) xs)
        acc <- mix acc (int64 (List.max xs))
        acc <- mix acc (int64 (List.min xs))
        let arr = [| v; w; x |]
        let sorted = Array.sort arr
        acc <- mix acc (int64 sorted.[0] * 3L + int64 sorted.[2])
        i <- i + 1
    acc


let cellListEqU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let x = pickU32 ((i + 5) % 11)
        let xs = [ v; w; v ]
        acc <- mix acc (if List.contains x xs then 1L else 0L)
        acc <- mix acc (if List.contains w xs then 1L else 0L)
        acc <- mix acc (int64 (List.length (List.distinct xs)))
        acc <- mix acc (match List.tryFind (fun k -> k = w) xs with Some k -> int64 k | None -> -7L)
        acc <- mix acc (if List.exists (fun k -> k = x) xs then 1L else 0L)
        acc <- mix acc (match List.tryFindIndex (fun k -> k = w) xs with Some n -> int64 n | None -> -7L)
        i <- i + 1
    acc


let cellMatchConstU32 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU32 (i % 11)
        let w = pickU32 ((i + 3) % 11)
        let r =
            match v with
            | 0xFFFFFFFFu -> 1L
            | 0x80000001u -> 3L
            | 0x7FFFFFFFu -> 4L
            | 0x10000000u -> 5L
            | 0xF0000000u -> 6L
            | 0x20000000u -> 7L
            | 0x40000000u -> 9L
            | 0xDEADBEEFu -> 10L
            | 1u -> 11L
            | _ -> 0L
        acc <- mix acc r
        i <- i + 1
    acc


// ---------------------------------------------------------------------------
// int64
// ---------------------------------------------------------------------------

let private pickI64 (k: int) : int64 =
    if k = 0 then 0x123456789ABCL
    elif k = 1 then -9223372036854775808L
    elif k = 2 then 9223372036854775807L
    elif k = 3 then -1L
    elif k = 4 then 0x100000000L
    elif k = 5 then -4294967297L
    elif k = 6 then 0x20000000000001L
    elif k = 7 then 0x80000000L
    elif k = 8 then -2147483649L
    elif k = 9 then 0x7FFFFFFFL
    else -9007199254740993L

let private top0I64 : int64 = 0x123456789ABCL
let private top1I64 : int64 = -9223372036854775808L
let private top2I64 : int64 = 9223372036854775807L
let private top3I64 : int64 = -1L
let private top4I64 : int64 = 0x100000000L
let private top5I64 : int64 = -4294967297L
let private top6I64 : int64 = 0x20000000000001L
let private top7I64 : int64 = 0x80000000L
let private top8I64 : int64 = -2147483649L
let private top9I64 : int64 = 0x7FFFFFFFL
let private top10I64 : int64 = -9007199254740993L
let mutable private topMutI64 : int64 = 0x123456789ABCL
let private topArrI64 : int64[] = [| 0x123456789ABCL; -9223372036854775808L; 9223372036854775807L; -1L; 0x100000000L; -4294967297L; 0x20000000000001L; 0x80000000L; -2147483649L; 0x7FFFFFFFL; -9007199254740993L |]
let private topListI64 : int64 list = [ 0x123456789ABCL; -9223372036854775808L; 9223372036854775807L; -1L; 0x100000000L; -4294967297L; 0x20000000000001L; 0x80000000L; -2147483649L; 0x7FFFFFFFL; -9007199254740993L ]
let private topComputedI64 : int64 = pickI64 2


type RecAI64 = { A: int; V: int64; Z: string }
type RecMI64 = { mutable M: int64; Tail: int }
let private mkRecAI64 (i: int) (v: int64) : RecAI64 = { A = i; V = v; Z = "z" }
let private mkRecMI64 (i: int) (v: int64) : RecMI64 = { M = v; Tail = i }
let private readRecAI64 (r: RecAI64) : int64 = int64 r.V * 3L + int64 r.A + int64 r.Z.Length

let cellRecordI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let r = mkRecAI64 i v
        let m = mkRecMI64 i v
        acc <- mix acc (readRecAI64 r)
        acc <- mix acc (int64 m.M)
        m.M <- w
        acc <- mix acc (int64 m.M + int64 m.Tail)
        let r2 = { r with A = i + 1 }
        acc <- mix acc (int64 r2.V + int64 r2.A)
        i <- i + 1
    acc


type UnI64 =
    | UnAI64 of int64
    | UnBI64 of int * int64 * string
    | UnCI64
    | UnDI64 of first: int64 * second: int64
let private mkUnI64 (i: int) (v: int64) (w: int64) : UnI64 =
    if i % 4 = 0 then UnAI64 v
    elif i % 4 = 1 then UnBI64(i, v, "u")
    elif i % 4 = 2 then UnCI64
    else UnDI64(v, w)
let private readUnI64 (u: UnI64) : int64 =
    match u with
    | UnAI64 x -> int64 x
    | UnBI64(n, x, s) -> int64 x * 5L + int64 n + int64 s.Length
    | UnCI64 -> 17L
    | UnDI64(a, b) -> int64 a * 7L + int64 b

let cellUnionI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (readUnI64 (mkUnI64 i v w))
        acc <- mix acc (readUnI64 (mkUnI64 (i + 1) w v))
        i <- i + 1
    acc


type ClsI64(seed: int64, label: string) =
    let mutable cur = seed
    member _.Seed = seed
    member _.Cur
        with get () = cur
        and set (x: int64) = cur <- x
    member _.Label = label
    member _.Swap(x: int64) : int64 =
        let old = cur
        cur <- x
        old

let cellClassI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let c = ClsI64(v, "c")
        acc <- mix acc (int64 c.Seed)
        acc <- mix acc (int64 (c.Swap w))
        acc <- mix acc (int64 c.Cur)
        c.Cur <- v
        acc <- mix acc (int64 c.Cur + int64 c.Label.Length)
        i <- i + 1
    acc


let private mkTupI64 (i: int) (v: int64) (w: int64) : int * int64 * string * int64 = (i, v, "t", w)
let private readTupI64 (t: int * int64 * string * int64) : int64 =
    let (n, a, s, b) = t
    int64 a * 3L + int64 b + int64 n + int64 s.Length
let private swapPairI64 (p: int64 * int64) : int64 * int64 = (snd p, fst p)

let cellTupleI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (readTupI64 (mkTupI64 i v w))
        let (a, b) = swapPairI64 (v, w)
        acc <- mix acc (int64 a * 3L + int64 b)
        i <- i + 1
    acc


let private mkListI64 (v: int64) (w: int64) : int64 list = [ v; w; v ]
let rec private sumListI64 (xs: int64 list) (acc: int64) : int64 =
    match xs with
    | [] -> acc
    | x :: rest -> sumListI64 rest (mix acc (int64 x))

let cellListI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let xs = mkListI64 v w
        acc <- sumListI64 xs acc
        acc <- sumListI64 (List.rev xs) acc
        acc <- sumListI64 (List.map (fun x -> x) xs) acc
        acc <- mix acc (int64 (List.head xs))
        acc <- sumListI64 (xs @ [ w ]) acc
        acc <- List.fold (fun a x -> mix a (int64 x)) acc xs
        acc <- sumListI64 (List.filter (fun x -> x = w) xs) acc
        for x in xs do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkArrI64 (v: int64) (w: int64) : int64[] =
    let a = Array.zeroCreate<int64> 4
    a.[0] <- v
    a.[1] <- w
    a.[3] <- v
    a

let cellArrayI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let a = mkArrI64 v w
        let mutable j = 0
        while j < a.Length do
            acc <- mix acc (int64 a.[j])
            j <- j + 1
        let b = [| w; v |]
        acc <- mix acc (int64 b.[0] * 3L + int64 b.[1])
        let c = Array.map (fun x -> x) a
        acc <- mix acc (int64 c.[1])
        let d = Array.create 3 v
        acc <- mix acc (int64 d.[2])
        let e = Array.init 3 (fun k -> if k = 1 then v else w)
        acc <- mix acc (int64 e.[1] * 3L + int64 e.[2])
        for x in a do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkOptI64 (i: int) (v: int64) : int64 option = if i % 5 = 4 then None else Some v
let private readOptI64 (o: int64 option) : int64 =
    match o with
    | Some x -> int64 x
    | None -> 23L

let cellOptionI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (readOptI64 (mkOptI64 i v))
        let o2 = Option.map (fun x -> x) (mkOptI64 i w)
        acc <- mix acc (readOptI64 o2)
        acc <- mix acc (int64 (defaultArg (mkOptI64 i v) w))
        acc <- mix acc (if (mkOptI64 i v).IsSome then 1L else 0L)
        i <- i + 1
    acc


let private mkVOptI64 (i: int) (v: int64) : int64 voption = if i % 5 = 4 then ValueNone else ValueSome v
let private readVOptI64 (o: int64 voption) : int64 =
    match o with
    | ValueSome x -> int64 x
    | ValueNone -> 23L

let cellVOptionI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (readVOptI64 (mkVOptI64 i v))
        acc <- mix acc (readVOptI64 (mkVOptI64 (i + 1) w))
        i <- i + 1
    acc


let private mkResI64 (i: int) (v: int64) (w: int64) : Result<int64, int64> = if i % 3 = 0 then Error w else Ok v
let private readResI64 (r: Result<int64, int64>) : int64 =
    match r with
    | Ok x -> int64 x
    | Error y -> int64 y * 3L

let cellResultI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (readResI64 (mkResI64 i v w))
        acc <- mix acc (readResI64 (mkResI64 (i + 1) w v))
        i <- i + 1
    acc


let private applyFnI64 (f: int -> int64) (n: int) : int64 = f n
let private makeChooserI64 (v: int64) (w: int64) : int -> int64 = fun n -> if n % 2 = 0 then v else w

let cellClosureI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let f = makeChooserI64 v w
        acc <- mix acc (int64 (applyFnI64 f i))
        acc <- mix acc (int64 (applyFnI64 f (i + 1)))
        let g = fun (n: int) -> if n % 3 = 0 then v else w
        acc <- mix acc (int64 (applyFnI64 g i))
        acc <- mix acc (int64 (applyFnI64 g (i + 1)))
        i <- i + 1
    acc


let private runTwiceI64 (f: unit -> unit) : unit =
    f ()
    f ()
    f ()

let cellRefCellI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let mutable m = v
        let step = fun () -> m <- (if m = v then w else v)
        runTwiceI64 step
        acc <- mix acc (int64 m)
        m <- w
        runTwiceI64 step
        acc <- mix acc (int64 m)
        i <- i + 1
    acc


let cellTopLevelI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let k = i % 11
        let t =
            if k = 0 then top0I64
            elif k = 1 then top1I64
            elif k = 2 then top2I64
            elif k = 3 then top3I64
            elif k = 4 then top4I64
            elif k = 5 then top5I64
            elif k = 6 then top6I64
            elif k = 7 then top7I64
            elif k = 8 then top8I64
            elif k = 9 then top9I64
            else top10I64
        acc <- mix acc (int64 t)
        topMutI64 <- t
        acc <- mix acc (int64 topMutI64)
        acc <- mix acc (int64 topArrI64.[k])
        acc <- mix acc (int64 (List.item k topListI64))
        acc <- mix acc (int64 topComputedI64)
        i <- i + 1
    acc


let rec private passI64 (n: int) (x: int64) (pad: string) (y: int64) : int64 =
    if n <= 0 then (if pad.Length > 0 then x else y) else passI64 (n - 1) y pad x
let private manyI64 (a: int64) (b: int64) (c: int64) (d: int64) (e: int64) (f: int64) (g: int64) (h: int64) (k: int) : int64 =
    if k % 8 = 0 then a elif k % 8 = 1 then b elif k % 8 = 2 then c elif k % 8 = 3 then d
    elif k % 8 = 4 then e elif k % 8 = 5 then f elif k % 8 = 6 then g else h

let cellFunArgI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (int64 (passI64 (i % 3) v "p" w))
        acc <- mix acc (int64 (manyI64 v w w v v v w w i))
        acc <- mix acc (int64 (manyI64 w v v w w w v v (i + 5)))
        i <- i + 1
    acc


let cellMapKeyI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let m = Map.ofList [ (v, i); (w, i + 1) ]
        acc <- mix acc (match Map.tryFind v m with Some n -> int64 n | None -> -1L)
        acc <- mix acc (if Map.containsKey w m then 1L else 0L)
        let x = pickI64 ((i + 5) % 11)
        acc <- mix acc (if Map.containsKey x m then 1L else 0L)
        let m2 = Map.add x 99 m
        acc <- mix acc (int64 (Map.find x m2))
        acc <- mix acc (int64 (Map.count m2))
        i <- i + 1
    acc


let cellMapValI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let m = Map.ofList [ (i, v); (i + 1, w) ]
        acc <- mix acc (int64 (Map.find i m))
        acc <- mix acc (match Map.tryFind (i + 1) m with Some x -> int64 x | None -> -1L)
        let m2 = Map.add (i + 2) v m
        acc <- mix acc (int64 (Map.find (i + 2) m2))
        i <- i + 1
    acc


let cellMapOrderI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let x = pickI64 ((i + 5) % 11)
        let m = Map.ofList [ (v, 1); (w, 2); (x, 3) ]
        acc <- Map.fold (fun a k n -> mix a (int64 k + int64 n)) acc m
        for KeyValue(k, n) in m do
            acc <- mix acc (int64 k * 3L + int64 n)
        acc <- List.fold (fun a (k, n) -> mix a (int64 k + int64 n)) acc (Map.toList m)
        i <- i + 1
    acc


let cellSetI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let x = pickI64 ((i + 5) % 11)
        let s = Set.ofList [ v; w; v ]
        acc <- mix acc (if Set.contains v s then 1L else 0L)
        acc <- mix acc (if Set.contains x s then 1L else 0L)
        acc <- mix acc (int64 (Set.count s))
        let s2 = Set.add x s
        acc <- mix acc (int64 (Set.count s2))
        acc <- mix acc (if Set.contains x s2 then 1L else 0L)
        i <- i + 1
    acc


let cellSetOrderI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let x = pickI64 ((i + 5) % 11)
        let s = Set.ofList [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (Set.toList s)
        acc <- mix acc (int64 (Set.minElement s))
        acc <- mix acc (int64 (Set.maxElement s))
        for k in s do
            acc <- mix acc (int64 k * 3L)
        i <- i + 1
    acc


let cellDictKeyI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let d = Dictionary<int64, int>()
        d.[v] <- i
        d.[w] <- i + 1
        let x = pickI64 ((i + 5) % 11)
        acc <- mix acc (int64 d.[w])
        let found =
            match d.TryGetValue v with
            | true, n -> int64 n
            | _ -> -1L
        acc <- mix acc found
        acc <- mix acc (if d.ContainsKey x then 1L else 0L)
        acc <- mix acc (int64 d.Count)
        i <- i + 1
    acc


let cellDictValI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let d = Dictionary<int, int64>()
        d.[i] <- v
        d.[i + 1] <- w
        acc <- mix acc (int64 d.[i])
        let found =
            match d.TryGetValue(i + 1) with
            | true, x -> int64 x
            | _ -> -1L
        acc <- mix acc found
        d.[i] <- w
        acc <- mix acc (int64 d.[i])
        i <- i + 1
    acc


let cellResizeArrayI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let ra = ResizeArray<int64>()
        ra.Add v
        ra.Add w
        ra.Add v
        acc <- mix acc (int64 ra.[0] * 3L + int64 ra.[1])
        ra.[2] <- w
        acc <- mix acc (int64 ra.[2] + int64 ra.Count)
        for x in ra do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let cellHashSetI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let hs = HashSet<int64>()
        acc <- mix acc (if hs.Add v then 1L else 0L)
        acc <- mix acc (if hs.Add w then 1L else 0L)
        acc <- mix acc (if hs.Add v then 1L else 0L)
        let x = pickI64 ((i + 5) % 11)
        acc <- mix acc (if hs.Contains x then 1L else 0L)
        acc <- mix acc (int64 hs.Count)
        i <- i + 1
    acc


let cellStackI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let st = Stack<int64>()
        st.Push v
        st.Push w
        acc <- mix acc (int64 (st.Peek()))
        acc <- mix acc (int64 (st.Pop()) * 3L + int64 (st.Pop()) + int64 st.Count)
        i <- i + 1
    acc


let private mkAnonI64 (i: int) (v: int64) (w: int64) : {| A: int; V: int64; W: int64 |} = {| A = i; V = v; W = w |}

let cellAnonRecI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let r = mkAnonI64 i v w
        acc <- mix acc (int64 r.V * 3L + int64 r.W + int64 r.A)
        i <- i + 1
    acc


let cellGenericI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let b = gbox v i
        acc <- mix acc (int64 (gunbox b) + int64 b.Count)
        let p = gpair v "s"
        let q = gpair w v
        acc <- mix acc (int64 p.First + int64 p.Second.Length)
        acc <- mix acc (int64 q.Second * 3L + int64 q.First)
        let unpacked =
            match gun v i with
            | GSome(x, n) -> int64 x + int64 n
            | GNone -> 5L
        acc <- mix acc unpacked
        acc <- mix acc (int64 (gid w))
        acc <- mix acc (int64 (gfirst (v, "g")))
        i <- i + 1
    acc


let cellLazyI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let l = lazy (if i % 2 = 0 then v else w)
        acc <- mix acc (int64 l.Value)
        acc <- mix acc (int64 (l.Force()))
        i <- i + 1
    acc


let private riskyI64 (i: int) (v: int64) : int64 = if i % 3 = 0 then failwith "boom" else v

let cellTryWithI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let r =
            try
                riskyI64 i v
            with _ ->
                w
        acc <- mix acc (int64 r)
        i <- i + 1
    acc


type OuterI64 = { Items: int64[]; Pairs: (int64 * string) list; Opt: int64 option; Inner: NestInI64 }
and NestInI64 = { Deep: int64; Name: string }
let private mkOuterI64 (v: int64) (w: int64) : OuterI64 =
    { Items = [| v; w |]; Pairs = [ (w, "a"); (v, "bc") ]; Opt = Some w; Inner = { Deep = v; Name = "n" } }

let cellNestedI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let o = mkOuterI64 v w
        acc <- mix acc (int64 o.Items.[0] * 3L + int64 o.Items.[1])
        for (x, s) in o.Pairs do
            acc <- mix acc (int64 x + int64 s.Length)
        acc <- mix acc (match o.Opt with Some x -> int64 x | None -> 0L)
        acc <- mix acc (int64 o.Inner.Deep)
        let opts = [ Some v; None; Some w ]
        for o2 in opts do
            acc <- mix acc (match o2 with Some x -> int64 x | None -> 9L)
        let ot = Some(v, w)
        acc <- mix acc (match ot with Some(a, b) -> int64 a * 3L + int64 b | None -> 0L)
        i <- i + 1
    acc


let cellArithI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (int64 (v + w))
        acc <- mix acc (int64 (v - w))
        acc <- mix acc (int64 (v * 3L))
        acc <- mix acc (int64 (v * w))
        acc <- mix acc (int64 (v / 3L))
        acc <- mix acc (int64 (v % 7L))
        acc <- mix acc (int64 (v + 1L))
        acc <- mix acc (int64 (v - 1L))
        i <- i + 1
    acc


let cellBitsI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (int64 (v >>> 3))
        acc <- mix acc (int64 (v <<< 2))
        acc <- mix acc (int64 (v >>> (i % 7)))
        acc <- mix acc (int64 (v &&& w))
        acc <- mix acc (int64 (v ||| w))
        acc <- mix acc (int64 (v ^^^ w))
        acc <- mix acc (int64 (~~~v))
        i <- i + 1
    acc


let cellCompareI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (if v < w then 1L else 0L)
        acc <- mix acc (if v <= w then 1L else 0L)
        acc <- mix acc (if v > w then 1L else 0L)
        acc <- mix acc (if v >= w then 1L else 0L)
        acc <- mix acc (if v = w then 1L else 0L)
        acc <- mix acc (if v <> w then 1L else 0L)
        acc <- mix acc (int64 (max v w))
        acc <- mix acc (int64 (min v w))
        acc <- mix acc (int64 (compare v w))
        i <- i + 1
    acc


let cellConvertI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (int64 (sbyte v))
        acc <- mix acc (int64 (byte v))
        acc <- mix acc (int64 (int16 v))
        acc <- mix acc (int64 (uint16 v))
        acc <- mix acc (int64 (int32 v))
        acc <- mix acc (int64 (uint32 v))
        acc <- mix acc (int64 v)
        acc <- mix acc (int64 (uint64 v))
        acc <- mix acc (int64 (char (uint16 v)))
        i <- i + 1
    acc


let cellToFloatI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (int64 (float v / 8.0))
        acc <- mix acc (if float v < 0.0 then 1L else 0L)
        i <- i + 1
    acc


let cellToStringI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let s = string v
        for c in s do
            acc <- mix acc (int64 c)
        let s2 = v.ToString()
        acc <- mix acc (int64 s2.Length)
        i <- i + 1
    acc


let cellHashI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        acc <- mix acc (int64 (hash v))
        i <- i + 1
    acc


let cellSortI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let x = pickI64 ((i + 5) % 11)
        let xs = [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sort xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortDescending xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortBy (fun k -> k) xs)
        acc <- mix acc (int64 (List.max xs))
        acc <- mix acc (int64 (List.min xs))
        let arr = [| v; w; x |]
        let sorted = Array.sort arr
        acc <- mix acc (int64 sorted.[0] * 3L + int64 sorted.[2])
        i <- i + 1
    acc


let cellListEqI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let x = pickI64 ((i + 5) % 11)
        let xs = [ v; w; v ]
        acc <- mix acc (if List.contains x xs then 1L else 0L)
        acc <- mix acc (if List.contains w xs then 1L else 0L)
        acc <- mix acc (int64 (List.length (List.distinct xs)))
        acc <- mix acc (match List.tryFind (fun k -> k = w) xs with Some k -> int64 k | None -> -7L)
        acc <- mix acc (if List.exists (fun k -> k = x) xs then 1L else 0L)
        acc <- mix acc (match List.tryFindIndex (fun k -> k = w) xs with Some n -> int64 n | None -> -7L)
        i <- i + 1
    acc


let cellMatchConstI64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickI64 (i % 11)
        let w = pickI64 ((i + 3) % 11)
        let r =
            match v with
            | 0x123456789ABCL -> 1L
            | -9223372036854775808L -> 2L
            | 9223372036854775807L -> 3L
            | -1L -> 4L
            | 0x100000000L -> 5L
            | -4294967297L -> 6L
            | 0x20000000000001L -> 7L
            | 0x80000000L -> 8L
            | -2147483649L -> 9L
            | 0x7FFFFFFFL -> 10L
            | -9007199254740993L -> 11L
            | _ -> 0L
        acc <- mix acc r
        i <- i + 1
    acc


// ---------------------------------------------------------------------------
// uint64
// ---------------------------------------------------------------------------

let private pickU64 (k: int) : uint64 =
    if k = 0 then 0xFFFFFFFFFFFFFFFFUL
    elif k = 1 then 0x8000000000000000UL
    elif k = 2 then 0x20000000000001UL
    elif k = 3 then 0x100000000UL
    elif k = 4 then 0xFFFFFFFFUL
    elif k = 5 then 0x123456789ABCUL
    elif k = 6 then 0x8000000000000001UL
    elif k = 7 then 0UL
    elif k = 8 then 0x7FFFFFFFFFFFFFFFUL
    elif k = 9 then 0x80000000UL
    else 0xDEADBEEFCAFEF00DUL

let private top0U64 : uint64 = 0xFFFFFFFFFFFFFFFFUL
let private top1U64 : uint64 = 0x8000000000000000UL
let private top2U64 : uint64 = 0x20000000000001UL
let private top3U64 : uint64 = 0x100000000UL
let private top4U64 : uint64 = 0xFFFFFFFFUL
let private top5U64 : uint64 = 0x123456789ABCUL
let private top6U64 : uint64 = 0x8000000000000001UL
let private top7U64 : uint64 = 0UL
let private top8U64 : uint64 = 0x7FFFFFFFFFFFFFFFUL
let private top9U64 : uint64 = 0x80000000UL
let private top10U64 : uint64 = 0xDEADBEEFCAFEF00DUL
let mutable private topMutU64 : uint64 = 0xFFFFFFFFFFFFFFFFUL
let private topArrU64 : uint64[] = [| 0xFFFFFFFFFFFFFFFFUL; 0x8000000000000000UL; 0x20000000000001UL; 0x100000000UL; 0xFFFFFFFFUL; 0x123456789ABCUL; 0x8000000000000001UL; 0UL; 0x7FFFFFFFFFFFFFFFUL; 0x80000000UL; 0xDEADBEEFCAFEF00DUL |]
let private topListU64 : uint64 list = [ 0xFFFFFFFFFFFFFFFFUL; 0x8000000000000000UL; 0x20000000000001UL; 0x100000000UL; 0xFFFFFFFFUL; 0x123456789ABCUL; 0x8000000000000001UL; 0UL; 0x7FFFFFFFFFFFFFFFUL; 0x80000000UL; 0xDEADBEEFCAFEF00DUL ]
let private topComputedU64 : uint64 = pickU64 2


type RecAU64 = { A: int; V: uint64; Z: string }
type RecMU64 = { mutable M: uint64; Tail: int }
let private mkRecAU64 (i: int) (v: uint64) : RecAU64 = { A = i; V = v; Z = "z" }
let private mkRecMU64 (i: int) (v: uint64) : RecMU64 = { M = v; Tail = i }
let private readRecAU64 (r: RecAU64) : int64 = int64 r.V * 3L + int64 r.A + int64 r.Z.Length

let cellRecordU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let r = mkRecAU64 i v
        let m = mkRecMU64 i v
        acc <- mix acc (readRecAU64 r)
        acc <- mix acc (int64 m.M)
        m.M <- w
        acc <- mix acc (int64 m.M + int64 m.Tail)
        let r2 = { r with A = i + 1 }
        acc <- mix acc (int64 r2.V + int64 r2.A)
        i <- i + 1
    acc


type UnU64 =
    | UnAU64 of uint64
    | UnBU64 of int * uint64 * string
    | UnCU64
    | UnDU64 of first: uint64 * second: uint64
let private mkUnU64 (i: int) (v: uint64) (w: uint64) : UnU64 =
    if i % 4 = 0 then UnAU64 v
    elif i % 4 = 1 then UnBU64(i, v, "u")
    elif i % 4 = 2 then UnCU64
    else UnDU64(v, w)
let private readUnU64 (u: UnU64) : int64 =
    match u with
    | UnAU64 x -> int64 x
    | UnBU64(n, x, s) -> int64 x * 5L + int64 n + int64 s.Length
    | UnCU64 -> 17L
    | UnDU64(a, b) -> int64 a * 7L + int64 b

let cellUnionU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (readUnU64 (mkUnU64 i v w))
        acc <- mix acc (readUnU64 (mkUnU64 (i + 1) w v))
        i <- i + 1
    acc


type ClsU64(seed: uint64, label: string) =
    let mutable cur = seed
    member _.Seed = seed
    member _.Cur
        with get () = cur
        and set (x: uint64) = cur <- x
    member _.Label = label
    member _.Swap(x: uint64) : uint64 =
        let old = cur
        cur <- x
        old

let cellClassU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let c = ClsU64(v, "c")
        acc <- mix acc (int64 c.Seed)
        acc <- mix acc (int64 (c.Swap w))
        acc <- mix acc (int64 c.Cur)
        c.Cur <- v
        acc <- mix acc (int64 c.Cur + int64 c.Label.Length)
        i <- i + 1
    acc


let private mkTupU64 (i: int) (v: uint64) (w: uint64) : int * uint64 * string * uint64 = (i, v, "t", w)
let private readTupU64 (t: int * uint64 * string * uint64) : int64 =
    let (n, a, s, b) = t
    int64 a * 3L + int64 b + int64 n + int64 s.Length
let private swapPairU64 (p: uint64 * uint64) : uint64 * uint64 = (snd p, fst p)

let cellTupleU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (readTupU64 (mkTupU64 i v w))
        let (a, b) = swapPairU64 (v, w)
        acc <- mix acc (int64 a * 3L + int64 b)
        i <- i + 1
    acc


let private mkListU64 (v: uint64) (w: uint64) : uint64 list = [ v; w; v ]
let rec private sumListU64 (xs: uint64 list) (acc: int64) : int64 =
    match xs with
    | [] -> acc
    | x :: rest -> sumListU64 rest (mix acc (int64 x))

let cellListU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let xs = mkListU64 v w
        acc <- sumListU64 xs acc
        acc <- sumListU64 (List.rev xs) acc
        acc <- sumListU64 (List.map (fun x -> x) xs) acc
        acc <- mix acc (int64 (List.head xs))
        acc <- sumListU64 (xs @ [ w ]) acc
        acc <- List.fold (fun a x -> mix a (int64 x)) acc xs
        acc <- sumListU64 (List.filter (fun x -> x = w) xs) acc
        for x in xs do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkArrU64 (v: uint64) (w: uint64) : uint64[] =
    let a = Array.zeroCreate<uint64> 4
    a.[0] <- v
    a.[1] <- w
    a.[3] <- v
    a

let cellArrayU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let a = mkArrU64 v w
        let mutable j = 0
        while j < a.Length do
            acc <- mix acc (int64 a.[j])
            j <- j + 1
        let b = [| w; v |]
        acc <- mix acc (int64 b.[0] * 3L + int64 b.[1])
        let c = Array.map (fun x -> x) a
        acc <- mix acc (int64 c.[1])
        let d = Array.create 3 v
        acc <- mix acc (int64 d.[2])
        let e = Array.init 3 (fun k -> if k = 1 then v else w)
        acc <- mix acc (int64 e.[1] * 3L + int64 e.[2])
        for x in a do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let private mkOptU64 (i: int) (v: uint64) : uint64 option = if i % 5 = 4 then None else Some v
let private readOptU64 (o: uint64 option) : int64 =
    match o with
    | Some x -> int64 x
    | None -> 23L

let cellOptionU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (readOptU64 (mkOptU64 i v))
        let o2 = Option.map (fun x -> x) (mkOptU64 i w)
        acc <- mix acc (readOptU64 o2)
        acc <- mix acc (int64 (defaultArg (mkOptU64 i v) w))
        acc <- mix acc (if (mkOptU64 i v).IsSome then 1L else 0L)
        i <- i + 1
    acc


let private mkVOptU64 (i: int) (v: uint64) : uint64 voption = if i % 5 = 4 then ValueNone else ValueSome v
let private readVOptU64 (o: uint64 voption) : int64 =
    match o with
    | ValueSome x -> int64 x
    | ValueNone -> 23L

let cellVOptionU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (readVOptU64 (mkVOptU64 i v))
        acc <- mix acc (readVOptU64 (mkVOptU64 (i + 1) w))
        i <- i + 1
    acc


let private mkResU64 (i: int) (v: uint64) (w: uint64) : Result<uint64, uint64> = if i % 3 = 0 then Error w else Ok v
let private readResU64 (r: Result<uint64, uint64>) : int64 =
    match r with
    | Ok x -> int64 x
    | Error y -> int64 y * 3L

let cellResultU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (readResU64 (mkResU64 i v w))
        acc <- mix acc (readResU64 (mkResU64 (i + 1) w v))
        i <- i + 1
    acc


let private applyFnU64 (f: int -> uint64) (n: int) : uint64 = f n
let private makeChooserU64 (v: uint64) (w: uint64) : int -> uint64 = fun n -> if n % 2 = 0 then v else w

let cellClosureU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let f = makeChooserU64 v w
        acc <- mix acc (int64 (applyFnU64 f i))
        acc <- mix acc (int64 (applyFnU64 f (i + 1)))
        let g = fun (n: int) -> if n % 3 = 0 then v else w
        acc <- mix acc (int64 (applyFnU64 g i))
        acc <- mix acc (int64 (applyFnU64 g (i + 1)))
        i <- i + 1
    acc


let private runTwiceU64 (f: unit -> unit) : unit =
    f ()
    f ()
    f ()

let cellRefCellU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let mutable m = v
        let step = fun () -> m <- (if m = v then w else v)
        runTwiceU64 step
        acc <- mix acc (int64 m)
        m <- w
        runTwiceU64 step
        acc <- mix acc (int64 m)
        i <- i + 1
    acc


let cellTopLevelU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let k = i % 11
        let t =
            if k = 0 then top0U64
            elif k = 1 then top1U64
            elif k = 2 then top2U64
            elif k = 3 then top3U64
            elif k = 4 then top4U64
            elif k = 5 then top5U64
            elif k = 6 then top6U64
            elif k = 7 then top7U64
            elif k = 8 then top8U64
            elif k = 9 then top9U64
            else top10U64
        acc <- mix acc (int64 t)
        topMutU64 <- t
        acc <- mix acc (int64 topMutU64)
        acc <- mix acc (int64 topArrU64.[k])
        acc <- mix acc (int64 (List.item k topListU64))
        acc <- mix acc (int64 topComputedU64)
        i <- i + 1
    acc


let rec private passU64 (n: int) (x: uint64) (pad: string) (y: uint64) : uint64 =
    if n <= 0 then (if pad.Length > 0 then x else y) else passU64 (n - 1) y pad x
let private manyU64 (a: uint64) (b: uint64) (c: uint64) (d: uint64) (e: uint64) (f: uint64) (g: uint64) (h: uint64) (k: int) : uint64 =
    if k % 8 = 0 then a elif k % 8 = 1 then b elif k % 8 = 2 then c elif k % 8 = 3 then d
    elif k % 8 = 4 then e elif k % 8 = 5 then f elif k % 8 = 6 then g else h

let cellFunArgU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (int64 (passU64 (i % 3) v "p" w))
        acc <- mix acc (int64 (manyU64 v w w v v v w w i))
        acc <- mix acc (int64 (manyU64 w v v w w w v v (i + 5)))
        i <- i + 1
    acc


let cellMapKeyU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let m = Map.ofList [ (v, i); (w, i + 1) ]
        acc <- mix acc (match Map.tryFind v m with Some n -> int64 n | None -> -1L)
        acc <- mix acc (if Map.containsKey w m then 1L else 0L)
        let x = pickU64 ((i + 5) % 11)
        acc <- mix acc (if Map.containsKey x m then 1L else 0L)
        let m2 = Map.add x 99 m
        acc <- mix acc (int64 (Map.find x m2))
        acc <- mix acc (int64 (Map.count m2))
        i <- i + 1
    acc


let cellMapValU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let m = Map.ofList [ (i, v); (i + 1, w) ]
        acc <- mix acc (int64 (Map.find i m))
        acc <- mix acc (match Map.tryFind (i + 1) m with Some x -> int64 x | None -> -1L)
        let m2 = Map.add (i + 2) v m
        acc <- mix acc (int64 (Map.find (i + 2) m2))
        i <- i + 1
    acc


let cellMapOrderU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let x = pickU64 ((i + 5) % 11)
        let m = Map.ofList [ (v, 1); (w, 2); (x, 3) ]
        acc <- Map.fold (fun a k n -> mix a (int64 k + int64 n)) acc m
        for KeyValue(k, n) in m do
            acc <- mix acc (int64 k * 3L + int64 n)
        acc <- List.fold (fun a (k, n) -> mix a (int64 k + int64 n)) acc (Map.toList m)
        i <- i + 1
    acc


let cellSetU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let x = pickU64 ((i + 5) % 11)
        let s = Set.ofList [ v; w; v ]
        acc <- mix acc (if Set.contains v s then 1L else 0L)
        acc <- mix acc (if Set.contains x s then 1L else 0L)
        acc <- mix acc (int64 (Set.count s))
        let s2 = Set.add x s
        acc <- mix acc (int64 (Set.count s2))
        acc <- mix acc (if Set.contains x s2 then 1L else 0L)
        i <- i + 1
    acc


let cellSetOrderU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let x = pickU64 ((i + 5) % 11)
        let s = Set.ofList [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (Set.toList s)
        acc <- mix acc (int64 (Set.minElement s))
        acc <- mix acc (int64 (Set.maxElement s))
        for k in s do
            acc <- mix acc (int64 k * 3L)
        i <- i + 1
    acc


let cellDictKeyU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let d = Dictionary<uint64, int>()
        d.[v] <- i
        d.[w] <- i + 1
        let x = pickU64 ((i + 5) % 11)
        acc <- mix acc (int64 d.[w])
        let found =
            match d.TryGetValue v with
            | true, n -> int64 n
            | _ -> -1L
        acc <- mix acc found
        acc <- mix acc (if d.ContainsKey x then 1L else 0L)
        acc <- mix acc (int64 d.Count)
        i <- i + 1
    acc


let cellDictValU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let d = Dictionary<int, uint64>()
        d.[i] <- v
        d.[i + 1] <- w
        acc <- mix acc (int64 d.[i])
        let found =
            match d.TryGetValue(i + 1) with
            | true, x -> int64 x
            | _ -> -1L
        acc <- mix acc found
        d.[i] <- w
        acc <- mix acc (int64 d.[i])
        i <- i + 1
    acc


let cellResizeArrayU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let ra = ResizeArray<uint64>()
        ra.Add v
        ra.Add w
        ra.Add v
        acc <- mix acc (int64 ra.[0] * 3L + int64 ra.[1])
        ra.[2] <- w
        acc <- mix acc (int64 ra.[2] + int64 ra.Count)
        for x in ra do
            acc <- mix acc (int64 x)
        i <- i + 1
    acc


let cellHashSetU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let hs = HashSet<uint64>()
        acc <- mix acc (if hs.Add v then 1L else 0L)
        acc <- mix acc (if hs.Add w then 1L else 0L)
        acc <- mix acc (if hs.Add v then 1L else 0L)
        let x = pickU64 ((i + 5) % 11)
        acc <- mix acc (if hs.Contains x then 1L else 0L)
        acc <- mix acc (int64 hs.Count)
        i <- i + 1
    acc


let cellStackU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let st = Stack<uint64>()
        st.Push v
        st.Push w
        acc <- mix acc (int64 (st.Peek()))
        acc <- mix acc (int64 (st.Pop()) * 3L + int64 (st.Pop()) + int64 st.Count)
        i <- i + 1
    acc


let private mkAnonU64 (i: int) (v: uint64) (w: uint64) : {| A: int; V: uint64; W: uint64 |} = {| A = i; V = v; W = w |}

let cellAnonRecU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let r = mkAnonU64 i v w
        acc <- mix acc (int64 r.V * 3L + int64 r.W + int64 r.A)
        i <- i + 1
    acc


let cellGenericU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let b = gbox v i
        acc <- mix acc (int64 (gunbox b) + int64 b.Count)
        let p = gpair v "s"
        let q = gpair w v
        acc <- mix acc (int64 p.First + int64 p.Second.Length)
        acc <- mix acc (int64 q.Second * 3L + int64 q.First)
        let unpacked =
            match gun v i with
            | GSome(x, n) -> int64 x + int64 n
            | GNone -> 5L
        acc <- mix acc unpacked
        acc <- mix acc (int64 (gid w))
        acc <- mix acc (int64 (gfirst (v, "g")))
        i <- i + 1
    acc


let cellLazyU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let l = lazy (if i % 2 = 0 then v else w)
        acc <- mix acc (int64 l.Value)
        acc <- mix acc (int64 (l.Force()))
        i <- i + 1
    acc


let private riskyU64 (i: int) (v: uint64) : uint64 = if i % 3 = 0 then failwith "boom" else v

let cellTryWithU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let r =
            try
                riskyU64 i v
            with _ ->
                w
        acc <- mix acc (int64 r)
        i <- i + 1
    acc


type OuterU64 = { Items: uint64[]; Pairs: (uint64 * string) list; Opt: uint64 option; Inner: NestInU64 }
and NestInU64 = { Deep: uint64; Name: string }
let private mkOuterU64 (v: uint64) (w: uint64) : OuterU64 =
    { Items = [| v; w |]; Pairs = [ (w, "a"); (v, "bc") ]; Opt = Some w; Inner = { Deep = v; Name = "n" } }

let cellNestedU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let o = mkOuterU64 v w
        acc <- mix acc (int64 o.Items.[0] * 3L + int64 o.Items.[1])
        for (x, s) in o.Pairs do
            acc <- mix acc (int64 x + int64 s.Length)
        acc <- mix acc (match o.Opt with Some x -> int64 x | None -> 0L)
        acc <- mix acc (int64 o.Inner.Deep)
        let opts = [ Some v; None; Some w ]
        for o2 in opts do
            acc <- mix acc (match o2 with Some x -> int64 x | None -> 9L)
        let ot = Some(v, w)
        acc <- mix acc (match ot with Some(a, b) -> int64 a * 3L + int64 b | None -> 0L)
        i <- i + 1
    acc


let cellArithU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (int64 (v + w))
        acc <- mix acc (int64 (v - w))
        acc <- mix acc (int64 (v * 3UL))
        acc <- mix acc (int64 (v * w))
        acc <- mix acc (int64 (v / 3UL))
        acc <- mix acc (int64 (v % 7UL))
        acc <- mix acc (int64 (v + 1UL))
        acc <- mix acc (int64 (v - 1UL))
        i <- i + 1
    acc


let cellBitsU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (int64 (v >>> 3))
        acc <- mix acc (int64 (v <<< 2))
        acc <- mix acc (int64 (v >>> (i % 7)))
        acc <- mix acc (int64 (v &&& w))
        acc <- mix acc (int64 (v ||| w))
        acc <- mix acc (int64 (v ^^^ w))
        acc <- mix acc (int64 (~~~v))
        i <- i + 1
    acc


let cellCompareU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (if v < w then 1L else 0L)
        acc <- mix acc (if v <= w then 1L else 0L)
        acc <- mix acc (if v > w then 1L else 0L)
        acc <- mix acc (if v >= w then 1L else 0L)
        acc <- mix acc (if v = w then 1L else 0L)
        acc <- mix acc (if v <> w then 1L else 0L)
        acc <- mix acc (int64 (max v w))
        acc <- mix acc (int64 (min v w))
        acc <- mix acc (int64 (compare v w))
        i <- i + 1
    acc


let cellConvertU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (int64 (sbyte v))
        acc <- mix acc (int64 (byte v))
        acc <- mix acc (int64 (int16 v))
        acc <- mix acc (int64 (uint16 v))
        acc <- mix acc (int64 (int32 v))
        acc <- mix acc (int64 (uint32 v))
        acc <- mix acc (int64 v)
        acc <- mix acc (int64 (uint64 v))
        acc <- mix acc (int64 (char (uint16 v)))
        i <- i + 1
    acc


let cellToFloatU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (int64 (float v / 8.0))
        acc <- mix acc (if float v < 0.0 then 1L else 0L)
        i <- i + 1
    acc


let cellToStringU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let s = string v
        for c in s do
            acc <- mix acc (int64 c)
        let s2 = v.ToString()
        acc <- mix acc (int64 s2.Length)
        i <- i + 1
    acc


let cellHashU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        acc <- mix acc (int64 (hash v))
        i <- i + 1
    acc


let cellSortU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let x = pickU64 ((i + 5) % 11)
        let xs = [ v; w; x ]
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sort xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortDescending xs)
        acc <- List.fold (fun a k -> mix a (int64 k)) acc (List.sortBy (fun k -> k) xs)
        acc <- mix acc (int64 (List.max xs))
        acc <- mix acc (int64 (List.min xs))
        let arr = [| v; w; x |]
        let sorted = Array.sort arr
        acc <- mix acc (int64 sorted.[0] * 3L + int64 sorted.[2])
        i <- i + 1
    acc


let cellListEqU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let x = pickU64 ((i + 5) % 11)
        let xs = [ v; w; v ]
        acc <- mix acc (if List.contains x xs then 1L else 0L)
        acc <- mix acc (if List.contains w xs then 1L else 0L)
        acc <- mix acc (int64 (List.length (List.distinct xs)))
        acc <- mix acc (match List.tryFind (fun k -> k = w) xs with Some k -> int64 k | None -> -7L)
        acc <- mix acc (if List.exists (fun k -> k = x) xs then 1L else 0L)
        acc <- mix acc (match List.tryFindIndex (fun k -> k = w) xs with Some n -> int64 n | None -> -7L)
        i <- i + 1
    acc


let cellMatchConstU64 (iterations: int) : int64 =
    let mutable acc = 0L
    let mutable i = 0
    while i < iterations do
        let v = pickU64 (i % 11)
        let w = pickU64 ((i + 3) % 11)
        let r =
            match v with
            | 0xFFFFFFFFFFFFFFFFUL -> 1L
            | 0x8000000000000000UL -> 2L
            | 0x20000000000001UL -> 3L
            | 0x100000000UL -> 4L
            | 0xFFFFFFFFUL -> 5L
            | 0x123456789ABCUL -> 6L
            | 0x8000000000000001UL -> 7L
            | 0UL -> 8L
            | 0x7FFFFFFFFFFFFFFFUL -> 9L
            | 0x80000000UL -> 10L
            | 0xDEADBEEFCAFEF00DUL -> 11L
            | _ -> 0L
        acc <- mix acc r
        i <- i + 1
    acc


// ---------------------------------------------------------------------------
// Sweep rows: one per container, all eight integer types.
// ---------------------------------------------------------------------------

let reprRecordBench (iterations: int) : int64 =
    cellRecordI8 iterations * 3L + cellRecordU8 iterations * 5L + cellRecordI16 iterations * 7L + cellRecordU16 iterations * 11L + cellRecordI32 iterations * 13L + cellRecordU32 iterations * 17L + cellRecordI64 iterations * 19L + cellRecordU64 iterations * 23L

let reprUnionBench (iterations: int) : int64 =
    cellUnionI8 iterations * 3L + cellUnionU8 iterations * 5L + cellUnionI16 iterations * 7L + cellUnionU16 iterations * 11L + cellUnionI32 iterations * 13L + cellUnionU32 iterations * 17L + cellUnionI64 iterations * 19L + cellUnionU64 iterations * 23L

let reprClassBench (iterations: int) : int64 =
    cellClassI8 iterations * 3L + cellClassU8 iterations * 5L + cellClassI16 iterations * 7L + cellClassU16 iterations * 11L + cellClassI32 iterations * 13L + cellClassU32 iterations * 17L + cellClassI64 iterations * 19L + cellClassU64 iterations * 23L

let reprTupleBench (iterations: int) : int64 =
    cellTupleI8 iterations * 3L + cellTupleU8 iterations * 5L + cellTupleI16 iterations * 7L + cellTupleU16 iterations * 11L + cellTupleI32 iterations * 13L + cellTupleU32 iterations * 17L + cellTupleI64 iterations * 19L + cellTupleU64 iterations * 23L

let reprListBench (iterations: int) : int64 =
    cellListI8 iterations * 3L + cellListU8 iterations * 5L + cellListI16 iterations * 7L + cellListU16 iterations * 11L + cellListI32 iterations * 13L + cellListU32 iterations * 17L + cellListI64 iterations * 19L + cellListU64 iterations * 23L

let reprArrayBench (iterations: int) : int64 =
    cellArrayI8 iterations * 3L + cellArrayU8 iterations * 5L + cellArrayI16 iterations * 7L + cellArrayU16 iterations * 11L + cellArrayI32 iterations * 13L + cellArrayU32 iterations * 17L + cellArrayI64 iterations * 19L + cellArrayU64 iterations * 23L

let reprOptionBench (iterations: int) : int64 =
    cellOptionI8 iterations * 3L + cellOptionU8 iterations * 5L + cellOptionI16 iterations * 7L + cellOptionU16 iterations * 11L + cellOptionI32 iterations * 13L + cellOptionU32 iterations * 17L + cellOptionI64 iterations * 19L + cellOptionU64 iterations * 23L

let reprVOptionBench (iterations: int) : int64 =
    cellVOptionI8 iterations * 3L + cellVOptionU8 iterations * 5L + cellVOptionI16 iterations * 7L + cellVOptionU16 iterations * 11L + cellVOptionI32 iterations * 13L + cellVOptionU32 iterations * 17L + cellVOptionI64 iterations * 19L + cellVOptionU64 iterations * 23L

let reprResultBench (iterations: int) : int64 =
    cellResultI8 iterations * 3L + cellResultU8 iterations * 5L + cellResultI16 iterations * 7L + cellResultU16 iterations * 11L + cellResultI32 iterations * 13L + cellResultU32 iterations * 17L + cellResultI64 iterations * 19L + cellResultU64 iterations * 23L

let reprClosureBench (iterations: int) : int64 =
    cellClosureI8 iterations * 3L + cellClosureU8 iterations * 5L + cellClosureI16 iterations * 7L + cellClosureU16 iterations * 11L + cellClosureI32 iterations * 13L + cellClosureU32 iterations * 17L + cellClosureI64 iterations * 19L + cellClosureU64 iterations * 23L

let reprRefCellBench (iterations: int) : int64 =
    cellRefCellI8 iterations * 3L + cellRefCellU8 iterations * 5L + cellRefCellI16 iterations * 7L + cellRefCellU16 iterations * 11L + cellRefCellI32 iterations * 13L + cellRefCellU32 iterations * 17L + cellRefCellI64 iterations * 19L + cellRefCellU64 iterations * 23L

let reprTopLevelBench (iterations: int) : int64 =
    cellTopLevelI8 iterations * 3L + cellTopLevelU8 iterations * 5L + cellTopLevelI16 iterations * 7L + cellTopLevelU16 iterations * 11L + cellTopLevelI32 iterations * 13L + cellTopLevelU32 iterations * 17L + cellTopLevelI64 iterations * 19L + cellTopLevelU64 iterations * 23L

let reprFunArgBench (iterations: int) : int64 =
    cellFunArgI8 iterations * 3L + cellFunArgU8 iterations * 5L + cellFunArgI16 iterations * 7L + cellFunArgU16 iterations * 11L + cellFunArgI32 iterations * 13L + cellFunArgU32 iterations * 17L + cellFunArgI64 iterations * 19L + cellFunArgU64 iterations * 23L

let reprMapKeyBench (iterations: int) : int64 =
    cellMapKeyI8 iterations * 3L + cellMapKeyU8 iterations * 5L + cellMapKeyI16 iterations * 7L + cellMapKeyU16 iterations * 11L + cellMapKeyI32 iterations * 13L + cellMapKeyU32 iterations * 17L + cellMapKeyI64 iterations * 19L + cellMapKeyU64 iterations * 23L

let reprMapValBench (iterations: int) : int64 =
    cellMapValI8 iterations * 3L + cellMapValU8 iterations * 5L + cellMapValI16 iterations * 7L + cellMapValU16 iterations * 11L + cellMapValI32 iterations * 13L + cellMapValU32 iterations * 17L + cellMapValI64 iterations * 19L + cellMapValU64 iterations * 23L

let reprMapOrderBench (iterations: int) : int64 =
    cellMapOrderI8 iterations * 3L + cellMapOrderU8 iterations * 5L + cellMapOrderI16 iterations * 7L + cellMapOrderU16 iterations * 11L + cellMapOrderI32 iterations * 13L + cellMapOrderU32 iterations * 17L + cellMapOrderI64 iterations * 19L + cellMapOrderU64 iterations * 23L

let reprSetBench (iterations: int) : int64 =
    cellSetI8 iterations * 3L + cellSetU8 iterations * 5L + cellSetI16 iterations * 7L + cellSetU16 iterations * 11L + cellSetI32 iterations * 13L + cellSetU32 iterations * 17L + cellSetI64 iterations * 19L + cellSetU64 iterations * 23L

let reprSetOrderBench (iterations: int) : int64 =
    cellSetOrderI8 iterations * 3L + cellSetOrderU8 iterations * 5L + cellSetOrderI16 iterations * 7L + cellSetOrderU16 iterations * 11L + cellSetOrderI32 iterations * 13L + cellSetOrderU32 iterations * 17L + cellSetOrderI64 iterations * 19L + cellSetOrderU64 iterations * 23L

let reprDictKeyBench (iterations: int) : int64 =
    cellDictKeyI8 iterations * 3L + cellDictKeyU8 iterations * 5L + cellDictKeyI16 iterations * 7L + cellDictKeyU16 iterations * 11L + cellDictKeyI32 iterations * 13L + cellDictKeyU32 iterations * 17L + cellDictKeyI64 iterations * 19L + cellDictKeyU64 iterations * 23L

let reprDictValBench (iterations: int) : int64 =
    cellDictValI8 iterations * 3L + cellDictValU8 iterations * 5L + cellDictValI16 iterations * 7L + cellDictValU16 iterations * 11L + cellDictValI32 iterations * 13L + cellDictValU32 iterations * 17L + cellDictValI64 iterations * 19L + cellDictValU64 iterations * 23L

let reprResizeArrayBench (iterations: int) : int64 =
    cellResizeArrayI8 iterations * 3L + cellResizeArrayU8 iterations * 5L + cellResizeArrayI16 iterations * 7L + cellResizeArrayU16 iterations * 11L + cellResizeArrayI32 iterations * 13L + cellResizeArrayU32 iterations * 17L + cellResizeArrayI64 iterations * 19L + cellResizeArrayU64 iterations * 23L

let reprHashSetBench (iterations: int) : int64 =
    cellHashSetI8 iterations * 3L + cellHashSetU8 iterations * 5L + cellHashSetI16 iterations * 7L + cellHashSetU16 iterations * 11L + cellHashSetI32 iterations * 13L + cellHashSetU32 iterations * 17L + cellHashSetI64 iterations * 19L + cellHashSetU64 iterations * 23L

let reprStackBench (iterations: int) : int64 =
    cellStackI8 iterations * 3L + cellStackU8 iterations * 5L + cellStackI16 iterations * 7L + cellStackU16 iterations * 11L + cellStackI32 iterations * 13L + cellStackU32 iterations * 17L + cellStackI64 iterations * 19L + cellStackU64 iterations * 23L

let reprAnonRecBench (iterations: int) : int64 =
    cellAnonRecI8 iterations * 3L + cellAnonRecU8 iterations * 5L + cellAnonRecI16 iterations * 7L + cellAnonRecU16 iterations * 11L + cellAnonRecI32 iterations * 13L + cellAnonRecU32 iterations * 17L + cellAnonRecI64 iterations * 19L + cellAnonRecU64 iterations * 23L

let reprGenericBench (iterations: int) : int64 =
    cellGenericI8 iterations * 3L + cellGenericU8 iterations * 5L + cellGenericI16 iterations * 7L + cellGenericU16 iterations * 11L + cellGenericI32 iterations * 13L + cellGenericU32 iterations * 17L + cellGenericI64 iterations * 19L + cellGenericU64 iterations * 23L

let reprLazyBench (iterations: int) : int64 =
    cellLazyI8 iterations * 3L + cellLazyU8 iterations * 5L + cellLazyI16 iterations * 7L + cellLazyU16 iterations * 11L + cellLazyI32 iterations * 13L + cellLazyU32 iterations * 17L + cellLazyI64 iterations * 19L + cellLazyU64 iterations * 23L

let reprTryWithBench (iterations: int) : int64 =
    cellTryWithI8 iterations * 3L + cellTryWithU8 iterations * 5L + cellTryWithI16 iterations * 7L + cellTryWithU16 iterations * 11L + cellTryWithI32 iterations * 13L + cellTryWithU32 iterations * 17L + cellTryWithI64 iterations * 19L + cellTryWithU64 iterations * 23L

let reprNestedBench (iterations: int) : int64 =
    cellNestedI8 iterations * 3L + cellNestedU8 iterations * 5L + cellNestedI16 iterations * 7L + cellNestedU16 iterations * 11L + cellNestedI32 iterations * 13L + cellNestedU32 iterations * 17L + cellNestedI64 iterations * 19L + cellNestedU64 iterations * 23L

let reprArithBench (iterations: int) : int64 =
    cellArithI8 iterations * 3L + cellArithU8 iterations * 5L + cellArithI16 iterations * 7L + cellArithU16 iterations * 11L + cellArithI32 iterations * 13L + cellArithU32 iterations * 17L + cellArithI64 iterations * 19L + cellArithU64 iterations * 23L

let reprBitsBench (iterations: int) : int64 =
    cellBitsI8 iterations * 3L + cellBitsU8 iterations * 5L + cellBitsI16 iterations * 7L + cellBitsU16 iterations * 11L + cellBitsI32 iterations * 13L + cellBitsU32 iterations * 17L + cellBitsI64 iterations * 19L + cellBitsU64 iterations * 23L

let reprCompareBench (iterations: int) : int64 =
    cellCompareI8 iterations * 3L + cellCompareU8 iterations * 5L + cellCompareI16 iterations * 7L + cellCompareU16 iterations * 11L + cellCompareI32 iterations * 13L + cellCompareU32 iterations * 17L + cellCompareI64 iterations * 19L + cellCompareU64 iterations * 23L

let reprConvertBench (iterations: int) : int64 =
    cellConvertI8 iterations * 3L + cellConvertU8 iterations * 5L + cellConvertI16 iterations * 7L + cellConvertU16 iterations * 11L + cellConvertI32 iterations * 13L + cellConvertU32 iterations * 17L + cellConvertI64 iterations * 19L + cellConvertU64 iterations * 23L

let reprToFloatBench (iterations: int) : int64 =
    cellToFloatI8 iterations * 3L + cellToFloatU8 iterations * 5L + cellToFloatI16 iterations * 7L + cellToFloatU16 iterations * 11L + cellToFloatI32 iterations * 13L + cellToFloatU32 iterations * 17L + cellToFloatI64 iterations * 19L + cellToFloatU64 iterations * 23L

let reprToStringBench (iterations: int) : int64 =
    cellToStringI8 iterations * 3L + cellToStringU8 iterations * 5L + cellToStringI16 iterations * 7L + cellToStringU16 iterations * 11L + cellToStringI32 iterations * 13L + cellToStringU32 iterations * 17L + cellToStringI64 iterations * 19L + cellToStringU64 iterations * 23L

let reprHashBench (iterations: int) : int64 =
    cellHashI8 iterations * 3L + cellHashU8 iterations * 5L + cellHashI16 iterations * 7L + cellHashU16 iterations * 11L + cellHashI32 iterations * 13L + cellHashU32 iterations * 17L + cellHashI64 iterations * 19L + cellHashU64 iterations * 23L

let reprSortBench (iterations: int) : int64 =
    cellSortI8 iterations * 3L + cellSortU8 iterations * 5L + cellSortI16 iterations * 7L + cellSortU16 iterations * 11L + cellSortI32 iterations * 13L + cellSortU32 iterations * 17L + cellSortI64 iterations * 19L + cellSortU64 iterations * 23L

let reprListEqBench (iterations: int) : int64 =
    cellListEqI8 iterations * 3L + cellListEqU8 iterations * 5L + cellListEqI16 iterations * 7L + cellListEqU16 iterations * 11L + cellListEqI32 iterations * 13L + cellListEqU32 iterations * 17L + cellListEqI64 iterations * 19L + cellListEqU64 iterations * 23L

let reprMatchConstBench (iterations: int) : int64 =
    cellMatchConstI8 iterations * 3L + cellMatchConstU8 iterations * 5L + cellMatchConstI16 iterations * 7L + cellMatchConstU16 iterations * 11L + cellMatchConstI32 iterations * 13L + cellMatchConstU32 iterations * 17L + cellMatchConstI64 iterations * 19L + cellMatchConstU64 iterations * 23L


// GENERATED by a one-off script from one template per container, instantiated at the eight
// integer types (F# has no way to say "for every integer type" without SRTP, which the compiled
// corpus does not use). Edit by hand freely; keep the eight instances of a cell in step.
