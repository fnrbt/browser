/// Sweep rows for the F# constructs the typed front-end gained on the way to deleting the legacy
/// one (docs/FCS-TYPED-FRONTEND-PLAN.md, T8): try/with, try/finally, classes, `lazy`,
/// Array.init / List.init, and module-level values whose initialisers call functions that read
/// other module-level values.
///
/// Every bench is `int -> int64` and is run two ways by experiments/fcs-renderer/sweep.sh
/// (group `constructs`): .NET is the oracle. Self-contained: opens nothing but System.
module Browser.FSharpTypedConstructsBench

open System

// ---------------------------------------------------------------------------
// try / with
// ---------------------------------------------------------------------------

let private parseDigit (c: char) : int =
    if c >= '0' && c <= '9' then int c - int '0'
    else failwith "not a digit"

let private digitOr (fallback: int) (c: char) : int =
    try
        parseDigit c
    with _ ->
        fallback

/// A result wider than 32 bits, from either arm.
let private wideDigit (c: char) : int64 =
    try
        int64 (parseDigit c) + 0x500000000L
    with _ ->
        -0x300000001L

/// The handler's value is the expression's value, and so is the body's.
let tryWithFailwithBench (iterations: int) =
    let text = "4x7-19?0"
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let c = text.[i % text.Length]
        checksum <- checksum + int64 (digitOr (-(i % 3) - 1) c) * 3L + int64 i + wideDigit c
        i <- i + 1
    checksum

/// A float through both arms (raw-float representation on the compiled legs), and a handler
/// that reads and writes mutable locals of the enclosing function.
let tryWithFloatStateBench (iterations: int) =
    let mutable caught = 0
    let mutable total = 0.0
    let mutable i = 0
    while i < iterations do
        let scale =
            try
                if i % 4 = 1 then failwith "odd one out"
                float (i % 7) * 0.5 + 1.25
            with _ ->
                caught <- caught + 1
                float caught * 0.125
        total <- total + scale
        i <- i + 1
    int64 (total * 1000.0) + int64 caught * 7L

let private checkedHalf (value: int) : int =
    if value % 2 <> 0 then invalidArg "value" "odd"
    value / 2

/// The exception's message is visible in the handler; an inner handler that rethrows hands the
/// SAME exception to the outer one.
let tryWithMessageRethrowBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let outer =
            try
                let inner =
                    try
                        if i % 5 = 0 then failwith "five"
                        elif i % 5 = 2 then failwith "two"
                        else checkedHalf (i % 5 * 2) + 10
                    with ex ->
                        if ex.Message.Length = 4 then reraise ()
                        else 100 + ex.Message.Length
                inner * 2
            with ex ->
                1000 + ex.Message.Length
        checksum <- checksum + int64 outer + int64 i * 3L
        i <- i + 1
    checksum

/// An exception thrown several calls down unwinds to the nearest handler, and execution
/// carries on normally afterwards.
let rec private descend (depth: int) (limit: int) : int =
    if depth = limit then
        if limit % 3 = 0 then failwith "bottom" else depth
    else
        1 + descend (depth + 1) limit

let tryWithUnwindBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let limit = i % 9
        let value =
            try descend 0 limit
            with _ -> -limit
        checksum <- checksum + int64 value * 5L + 1L
        i <- i + 1
    checksum

// ---------------------------------------------------------------------------
// try / finally
// ---------------------------------------------------------------------------

/// The finaliser runs exactly once on the normal path and once on the exceptional path, and
/// the exception still propagates past it.
let tryFinallyBench (iterations: int) =
    let mutable finalised = 0
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let value =
            try
                try
                    if i % 3 = 0 then failwith "third"
                    i * 2
                finally
                    finalised <- finalised + 1
            with _ ->
                -1
        checksum <- checksum + int64 value + int64 finalised * 11L
        i <- i + 1
    checksum

// ---------------------------------------------------------------------------
// Classes
// ---------------------------------------------------------------------------

/// A big-endian cursor: constructor parameters captured as fields, a mutable `let`, methods,
/// a read-only property, a get/set property, a method that builds another instance, and a
/// method calling methods through `this`.
type Cursor(data: byte[], origin: int) =
    let mutable p = 0
    member _.U8() =
        let v = data.[origin + p]
        p <- p + 1
        v
    member _.U16() =
        let v = (uint16 data.[origin + p] <<< 8) ||| uint16 data.[origin + p + 1]
        p <- p + 2
        v
    member this.U24() = (int (this.U16()) <<< 8) ||| int (this.U8())
    member _.Skip(n: int) = p <- p + n
    member _.Pos
        with get () = p
        and set (v: int) = p <- v
    member _.Remaining = data.Length - origin - p
    member _.At(offset: int) = Cursor(data, origin + offset)

let classCursorBench (iterations: int) =
    let data = [| 0x12uy; 0x34uy; 0xFEuy; 0xDCuy; 0x01uy; 0x02uy; 0x03uy; 0x04uy; 0x7Fuy; 0x80uy |]
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let r = Cursor(data, i % 2)
        let a = int (r.U16())
        r.Skip 1
        let b = r.U24()
        let sub = r.At(i % 3)
        let c = int (sub.U8())
        r.Pos <- r.Pos - 2
        let d = int (r.U8())
        checksum <-
            checksum
            + int64 a
            + int64 b * 3L
            + int64 c * 5L
            + int64 d * 7L
            + int64 r.Pos * 11L
            + int64 r.Remaining * 13L
            + int64 sub.Remaining
        i <- i + 1
    checksum

/// Float and reference fields, a `let` computed from the constructor arguments, and a field
/// that is itself an instance of another class.
type Accumulator(label: string, weight: float) =
    let scaled = weight * 2.0
    let mutable total = 0.0
    let mutable count = 0
    member _.Add(value: float) =
        total <- total + value * scaled
        count <- count + 1
    member _.Total = total
    member _.Count = count
    member _.Label = label

type Pair(first: Accumulator, second: Accumulator) =
    member _.Sum = first.Total + second.Total
    member _.Counts = first.Count * 100 + second.Count
    member _.Names = first.Label + "/" + second.Label

let classFloatFieldBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let a = Accumulator("left", 0.75)
        let b = Accumulator("right-hand", float (i % 4) + 0.5)
        let pair = Pair(a, b)
        let mutable k = 0
        while k < 5 do
            a.Add(float (k + i % 3))
            if k % 2 = 0 then b.Add(float k * 1.5)
            k <- k + 1
        checksum <- checksum + int64 (pair.Sum * 16.0) + int64 pair.Counts + int64 pair.Names.Length
        i <- i + 1
    checksum

// ---------------------------------------------------------------------------
// lazy
// ---------------------------------------------------------------------------

/// The body of a `lazy` runs at most once, on the first force; a lazy that is never forced
/// never runs.
let lazyOnceBench (iterations: int) =
    let mutable evaluations = 0
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let seed = i % 13
        let cell =
            lazy (
                evaluations <- evaluations + 1
                seed * seed + 3)
        let ratio =
            lazy (
                evaluations <- evaluations + 100
                float seed * 0.25)
        if i % 3 <> 0 then
            checksum <- checksum + int64 cell.Value + int64 (cell.Force()) + int64 cell.Value
        if i % 4 = 0 then
            checksum <- checksum + int64 (ratio.Value * 8.0)
        i <- i + 1
    checksum + int64 evaluations * 1000L

// ---------------------------------------------------------------------------
// Array.init / List.init
// ---------------------------------------------------------------------------

let collectionInitBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let n = i % 6
        let squares = Array.init n (fun k -> k * k + i % 5)
        let halves = Array.init (n + 1) (fun k -> float k * 0.5)
        let names = List.init n (fun k -> if k % 2 = 0 then "even" else "odd!")
        let mutable k = 0
        while k < squares.Length do
            checksum <- checksum + int64 squares.[k] * int64 (k + 1)
            k <- k + 1
        checksum <- checksum + int64 (halves.[n] * 4.0) + int64 halves.Length
        for name in names do
            checksum <- checksum + int64 name.Length
        i <- i + 1
    checksum

// ---------------------------------------------------------------------------
// Module-level values, in initialisation (file) order
// ---------------------------------------------------------------------------

let private table = [| 3; 1; 4; 1; 5; 9; 2; 6 |]

/// A function that reads a module-level value...
let private tableSum (upTo: int) =
    let mutable sum = 0
    let mutable k = 0
    while k < upTo && k < table.Length do
        sum <- sum + table.[k]
        k <- k + 1
    sum

/// ...called by the initialiser of a LATER module-level value...
let private firstHalf = tableSum 4

/// ...which a later function reads...
let private scaleBy (value: int) = value * firstHalf

/// ...and a still later value is initialised through, lazily.
let private scaledTotal = lazy (scaleBy (tableSum table.Length))

let mutable private adjustment = 0

let private adjust (delta: int) =
    adjustment <- adjustment + delta

let topLevelInitOrderBench (iterations: int) =
    // Module state outlives a call; start every run from the same place.
    adjustment <- 0
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        adjust (i % 3)
        checksum <- checksum + int64 scaledTotal.Value + int64 (scaleBy (i % 5)) + int64 adjustment
        i <- i + 1
    checksum + int64 firstHalf

// ---------------------------------------------------------------------------
// Module initialisation: `do` bindings and effectful values, in file order. A file runs as a
// whole: every value initialiser and every `do`, in source order, also those whose value nothing
// reads. A mutable function slot declared early and filled by a later `do` (engine/Paint.fs does
// this for SVG images) must be set when the module's functions run.
// ---------------------------------------------------------------------------

let mutable private initSteps : int list = []

let private initStep (step: int) =
    initSteps <- step :: initSteps

let private initFirst =
    initStep 1
    10

do initStep 2

let mutable private initRenderSlot : (int -> int -> int) option = None

/// Read before the `do` below that fills the slot; it reports -1 if that never ran.
let private initCallSlot (a: int) (b: int) =
    match initRenderSlot with
    | Some f -> f a b
    | None -> -1

/// Nothing reads this value: its initialiser still runs, for its effect.
let private initUnread =
    initStep 3
    30

do initRenderSlot <- Some (fun a b -> a * 7 + b + initFirst)

do
    initStep 4
    initStep 5

/// The state as it is at this point of the initialisation.
let private initStepsSoFar = List.length initSteps

module private InitNested =
    let mutable hits = 0
    do hits <- hits + 5
    let doubled = hits * 2
    do initStep 6

let private initLast = initStep 7

let moduleDoInitBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + int64 (initCallSlot (i % 11) 3)
        i <- i + 1
    // The order the steps ran in, as digits: 1234567 read back to front.
    let order = initSteps |> List.fold (fun acc step -> acc * 10L + int64 step) 0L
    checksum * 1000L + order * 7L + int64 initStepsSoFar * 101L + int64 InitNested.doubled * 13L

// ---------------------------------------------------------------------------
// String(char[]): the string has exactly the array's code units
// ---------------------------------------------------------------------------

let stringOfCharsBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        // Lengths 0 .. 40 and one long string; code units from ASCII up to 0xFFFF.
        let n = if i % 97 = 96 then 300 else i % 41
        let chars = Array.init n (fun k -> char ((i * 131 + k * 7919) % 65536))
        let text = String(chars)
        checksum <- checksum + int64 text.Length * 31L
        let mutable k = 0
        while k < text.Length do
            checksum <- checksum + int64 (int text.[k]) * int64 (k + 1)
            k <- k + 1
        // The array is still the array afterwards, and a second string from it is equal.
        if n > 0 then
            chars.[0] <- 'x'
            let again = String(chars)
            if again.[0] = 'x' && again.Length = text.Length then checksum <- checksum + 7L
            if n > 1 && again.Substring(1) = text.Substring(1) then checksum <- checksum + 11L
        let ascii = String(Array.init (i % 5) (fun k -> char (int 'a' + (i + k) % 26)))
        checksum <- checksum + int64 (ascii + "!").Length + (if ascii = "" then 3L else int64 (int ascii.[0]))
        i <- i + 1
    checksum

// ---------------------------------------------------------------------------
// ToLowerInvariant / ToUpperInvariant: every length around the four-unit step, ASCII letters at
// every position, and caseless non-ASCII code units (CJK, a snowman) mixed in.
// ---------------------------------------------------------------------------

let stringCaseBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let n = i % 23
        let chars =
            Array.init n (fun k ->
                let r = (i * 37 + k * 11) % 140
                if r < 128 then char r
                elif r < 134 then char 0x4E00
                else char 0x2603)
        let text = String(chars)
        let lower = text.ToLowerInvariant()
        let upper = text.ToUpperInvariant()
        let mutable k = 0
        while k < n do
            checksum <- checksum + int64 (int lower.[k]) * int64 (k + 3) + int64 (int upper.[k]) * int64 (k + 7)
            k <- k + 1
        checksum <- checksum + int64 lower.Length + int64 upper.Length
        if lower = text then checksum <- checksum + 13L
        if upper = text then checksum <- checksum + 17L
        if lower.ToLowerInvariant() = lower then checksum <- checksum + 1L
        i <- i + 1
    checksum

// ---------------------------------------------------------------------------
// Array bounds: an index outside 0 .. Length - 1 throws IndexOutOfRangeException, on a read
// and on a write, for reference, integer, float and byte arrays; the stored value of a failing
// write has been evaluated; an in-range access next to the edge still works.
// ---------------------------------------------------------------------------

let private readOrMinusOne (a: int[]) (i: int) =
    try a.[i] with :? IndexOutOfRangeException -> -1

let private writeOutcome (a: float[]) (i: int) (v: float) =
    try
        a.[i] <- v
        1
    with :? IndexOutOfRangeException -> 0

let arrayBoundsBench (iterations: int) =
    let mutable checksum = 0L
    let mutable evaluated = 0
    let mutable i = 0
    while i < iterations do
        let n = i % 7
        let ints = Array.init n (fun k -> k * 10 + i % 13)
        let floats = Array.zeroCreate<float> n
        let bytes = Array.init n (fun k -> byte (k + i))
        let names = Array.init n (fun k -> if k % 2 = 0 then "ab" else "cde")
        let index = (i % 11) - 2
        checksum <- checksum + int64 (readOrMinusOne ints index) + int64 (readOrMinusOne ints (n - 1)) * 3L
        checksum <- checksum + int64 (readOrMinusOne ints n) * 5L + int64 (readOrMinusOne ints 2147483647) * 7L
        checksum <- checksum + int64 (readOrMinusOne ints -2147483648) * 11L
        checksum <- checksum + int64 (writeOutcome floats index 2.5) * 13L
        let wrote =
            try
                floats.[index] <- (evaluated <- evaluated + 1; 1.5)
                1
            with :? IndexOutOfRangeException -> 0
        checksum <- checksum + int64 wrote * 17L
        let b = try int bytes.[index] with :? IndexOutOfRangeException -> 300
        checksum <- checksum + int64 b * 19L
        let s = try names.[index].Length with :? IndexOutOfRangeException -> 9
        checksum <- checksum + int64 s * 23L
        let wroteByte =
            try
                bytes.[index] <- 7uy
                int bytes.[index]
            with :? IndexOutOfRangeException -> 100
        checksum <- checksum + int64 wroteByte * 29L
        let mutable k = 0
        while k < n do
            checksum <- checksum + int64 (floats.[k] * 2.0) + int64 ints.[k]
            k <- k + 1
        i <- i + 1
    checksum + int64 evaluated * 1000003L

let private charOrMinusOne (s: string) (i: int) =
    try int s.[i] with :? IndexOutOfRangeException -> -1

/// `s.[i]` at -1, Length, Int32.MaxValue, Int32.MinValue and in range, on strings of 0 to 7
/// characters; the message of the exception; the same index computed in a loop that runs off the end.
let stringBoundsBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let n = i % 8
        let s = "abcdefg".Substring(0, n)
        let index = (i % 11) - 2
        checksum <- checksum + int64 (charOrMinusOne s index) + int64 (charOrMinusOne s (n - 1)) * 3L
        checksum <- checksum + int64 (charOrMinusOne s n) * 5L + int64 (charOrMinusOne s 2147483647) * 7L
        checksum <- checksum + int64 (charOrMinusOne s -2147483648) * 11L
        let message = try string s.[n] with ex -> ex.Message
        checksum <- checksum + int64 message.Length * 13L
        let walked =
            try
                let mutable k = 0
                let mutable total = 0
                while true do
                    total <- total + int s.[k]
                    k <- k + 1
                total
            with :? IndexOutOfRangeException -> 17
        checksum <- checksum + int64 walked * 19L
        i <- i + 1
    checksum

let private headOrMinusOne (l: int list) =
    try l.Head with :? InvalidOperationException -> -1

let private tailLengthOrMinusOne (l: int list) =
    try l.Tail.Length with :? InvalidOperationException -> -1

let private moduleHeadOrMinusOne (l: int list) =
    try List.head l with :? ArgumentException -> -1

let private moduleTailLengthOrMinusOne (l: int list) =
    try (List.tail l).Length with :? ArgumentException -> -1

/// `.Head`, `.Tail`, `List.head`, `List.tail` of empty and non-empty lists of int, float and string,
/// which exception each throws and its message. An empty-list property does not throw
/// ArgumentException and List.head does not throw InvalidOperationException.
let listEmptyHeadTailBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let ints = List.init (i % 3) (fun k -> k + i % 5)
        let floats = List.init (i % 2) (fun k -> float k + 0.5)
        let strings = List.init (i % 4) (fun k -> if k = 0 then "ab" else "cde")
        checksum <- checksum + int64 (headOrMinusOne ints) + int64 (tailLengthOrMinusOne ints) * 3L
        checksum <- checksum + int64 (moduleHeadOrMinusOne ints) * 5L + int64 (moduleTailLengthOrMinusOne ints) * 7L
        let f = try floats.Head with :? InvalidOperationException -> -2.5
        checksum <- checksum + int64 (f * 2.0) * 11L
        let s = try strings.Head.Length with :? InvalidOperationException -> 9
        checksum <- checksum + int64 s * 13L
        let propertyMessage = try string ints.Tail.Length with ex -> ex.Message
        let moduleMessage = try string (List.head ints) with ex -> ex.Message
        checksum <- checksum + int64 propertyMessage.Length * 17L + int64 moduleMessage.Length * 19L
        let wrongKind =
            try
                try ints.Head with :? ArgumentException -> 1000
            with :? InvalidOperationException -> 2000
        checksum <- checksum + int64 wrongKind * 23L
        i <- i + 1
    checksum

/// A local recursive function that captures a local of its enclosing function, with a non-tail
/// self-call (so it becomes a closure) and a tail self-call. Closure conversion boxed the captured
/// local twice and the closure read the second box, which the local's value never reached: the
/// function computed with garbage (`star` of the render-fixes agent's CSS language-range matcher;
/// tests/repro/fcs-miscompile-recursive-tail-self-call-in-while.fs).
let private languageRangeMatches (rangeParts: string[]) (language: string) : bool =
    let tags = language.Split('-')
    let rec go (part: int) (tag: int) : bool =
        if part = rangeParts.Length then true
        elif tag >= tags.Length then false
        elif rangeParts.[part] = "*" then
            let mutable matched = false
            let mutable last = tag
            while not matched && last < tags.Length do
                matched <- go (part + 1) (last + 1)
                last <- last + 1
            matched
        else tags.[tag] = rangeParts.[part] && go (part + 1) (tag + 1)
    go 0 0

let private capturedLocalArray (rangeParts: int[]) (n: int) : bool =
    let tags = Array.init n (fun i -> i + 1)
    let rec go (part: int) (tag: int) : bool =
        if part = rangeParts.Length then true
        elif tag >= tags.Length then false
        elif rangeParts.[part] = 0 then go (part + 1) (tag + 1) || go part (tag + 1)
        else tags.[tag] = rangeParts.[part] && go (part + 1) (tag + 1)
    go 0 0

let recursiveCaptureSelfCallBench (iterations: int) : int64 =
    let mutable sum = 0L
    let flag b weight = if b then weight else 0L
    for i in 1 .. iterations do
        sum <- sum
               + flag (languageRangeMatches [| "*"; "ch" |] "de-ch") 1L
               + flag (languageRangeMatches [| "de"; "*"; "ch" |] "de-latn-ch") 10L
               + flag (languageRangeMatches [| "de"; "ch" |] "de-ch") 100L
               + flag (languageRangeMatches [| "de"; "fr" |] "de-ch") 1000L
               + flag (capturedLocalArray [| 0; 2 |] 2) 10000L
               + flag (capturedLocalArray [| 1; 0; 3 |] 3) 100000L
               + flag (capturedLocalArray [| 1; 2 |] (1 + i % 2)) 1000000L
    sum
