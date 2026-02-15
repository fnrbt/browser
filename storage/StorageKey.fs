/// IndexedDB key types with cross-type total ordering per spec.
/// Serialization to byte arrays for page storage.
module Storage.StorageKey

open System

/// IndexedDB key type hierarchy (sort order matches spec)
type DbKey =
    | NumberKey of float
    | DateKey of float          // ms since epoch
    | StringKey of string
    | BinaryKey of byte array
    | ArrayKey of DbKey list    // Composite keys, compared lexicographically

/// Type rank for ordering: Number < Date < String < Binary < Array
let private typeRank (k: DbKey) =
    match k with
    | NumberKey _ -> 0
    | DateKey _ -> 1
    | StringKey _ -> 2
    | BinaryKey _ -> 3
    | ArrayKey _ -> 4

/// Compare two byte arrays lexicographically
let private compareBytes (a: byte array) (b: byte array) =
    let len = min a.Length b.Length
    let mutable i = 0
    let mutable result = 0
    while i < len && result = 0 do
        result <- compare a.[i] b.[i]
        i <- i + 1
    if result <> 0 then result
    else compare a.Length b.Length

/// Total ordering: Number < Date < String < Binary < Array
/// Within same type: natural ordering
/// Arrays: lexicographic element-by-element comparison
let rec compare (a: DbKey) (b: DbKey) : int =
    let ra = typeRank a
    let rb = typeRank b
    if ra <> rb then Operators.compare ra rb
    else
        match a, b with
        | NumberKey x, NumberKey y ->
            // Handle NaN: NaN == NaN, NaN < everything else
            if Double.IsNaN x && Double.IsNaN y then 0
            elif Double.IsNaN x then -1
            elif Double.IsNaN y then 1
            else Operators.compare x y
        | DateKey x, DateKey y -> Operators.compare x y
        | StringKey x, StringKey y -> String.Compare(x, y, StringComparison.Ordinal)
        | BinaryKey x, BinaryKey y -> compareBytes x y
        | ArrayKey xs, ArrayKey ys ->
            let mutable i = 0
            let mutable result = 0
            let len = min xs.Length ys.Length
            let xArr = xs
            let yArr = ys
            while i < len && result = 0 do
                result <- compare (List.item i xArr) (List.item i yArr)
                i <- i + 1
            if result <> 0 then result
            else Operators.compare xs.Length ys.Length
        | _ -> 0 // unreachable (same type rank)

// =========================================================================
// Serialization
// =========================================================================

// Type tags
let private tagNumber : byte = 0uy
let private tagDate : byte = 1uy
let private tagString : byte = 2uy
let private tagBinary : byte = 3uy
let private tagArray : byte = 4uy

/// Flip sign bit for byte-comparable float ordering.
/// IEEE 754: positive floats already sort correctly in big-endian.
/// Negative floats need all bits flipped. Positive need only sign bit flipped.
let private encodeFloat (v: float) : byte array =
    let bits = BitConverter.DoubleToInt64Bits(v)
    let encoded =
        if bits < 0L then ~~~bits  // negative: flip all bits
        else bits ^^^ Int64.MinValue  // positive: flip sign bit
    let bytes = BitConverter.GetBytes(encoded)
    if BitConverter.IsLittleEndian then Array.Reverse(bytes)
    bytes

let private decodeFloat (bytes: byte array) (offset: int) : float =
    let buf = Array.init 8 (fun i -> bytes.[offset + i])
    if BitConverter.IsLittleEndian then Array.Reverse(buf)
    let encoded = BitConverter.ToInt64(buf, 0)
    let bits =
        if encoded < 0L then encoded ^^^ Int64.MinValue  // was positive
        else ~~~encoded  // was negative
    BitConverter.Int64BitsToDouble(bits)

/// Write a 4-byte big-endian int
let private writeInt32BE (v: int) : byte array =
    let bytes = BitConverter.GetBytes(v)
    if BitConverter.IsLittleEndian then Array.Reverse(bytes)
    bytes

/// Read a 4-byte big-endian int
let private readInt32BE (bytes: byte array) (offset: int) : int =
    let buf = Array.init 4 (fun i -> bytes.[offset + i])
    if BitConverter.IsLittleEndian then Array.Reverse(buf)
    BitConverter.ToInt32(buf, 0)

/// Serialize a DbKey to byte array
let rec serialize (key: DbKey) : byte array =
    match key with
    | NumberKey v ->
        Array.append [| tagNumber |] (encodeFloat v)
    | DateKey v ->
        Array.append [| tagDate |] (encodeFloat v)
    | StringKey s ->
        let strBytes = Text.Encoding.UTF8.GetBytes(s)
        let result = Array.zeroCreate (1 + 4 + strBytes.Length)
        result.[0] <- tagString
        let lenBytes = writeInt32BE strBytes.Length
        Array.Copy(lenBytes, 0, result, 1, 4)
        Array.Copy(strBytes, 0, result, 5, strBytes.Length)
        result
    | BinaryKey b ->
        let result = Array.zeroCreate (1 + 4 + b.Length)
        result.[0] <- tagBinary
        let lenBytes = writeInt32BE b.Length
        Array.Copy(lenBytes, 0, result, 1, 4)
        Array.Copy(b, 0, result, 5, b.Length)
        result
    | ArrayKey items ->
        let parts = items |> List.map serialize
        let totalLen = parts |> List.sumBy (fun p -> p.Length)
        let result = Array.zeroCreate (1 + 4 + totalLen)
        result.[0] <- tagArray
        let countBytes = writeInt32BE items.Length
        Array.Copy(countBytes, 0, result, 1, 4)
        let mutable pos = 5
        for part in parts do
            Array.Copy(part, 0, result, pos, part.Length)
            pos <- pos + part.Length
        result

/// Deserialize a DbKey from byte array at given offset.
/// Returns (key, nextOffset).
let rec deserialize (bytes: byte array) (offset: int) : DbKey * int =
    let tag = bytes.[offset]
    if tag = tagNumber then
        (NumberKey (decodeFloat bytes (offset + 1)), offset + 9)
    elif tag = tagDate then
        (DateKey (decodeFloat bytes (offset + 1)), offset + 9)
    elif tag = tagString then
        let len = readInt32BE bytes (offset + 1)
        let s = Text.Encoding.UTF8.GetString(bytes, offset + 5, len)
        (StringKey s, offset + 5 + len)
    elif tag = tagBinary then
        let len = readInt32BE bytes (offset + 1)
        let b = Array.init len (fun i -> bytes.[offset + 5 + i])
        (BinaryKey b, offset + 5 + len)
    elif tag = tagArray then
        let count = readInt32BE bytes (offset + 1)
        let mutable pos = offset + 5
        let mutable items = []
        for _ in 1 .. count do
            let (item, nextPos) = deserialize bytes pos
            items <- items @ [item]
            pos <- nextPos
        (ArrayKey items, pos)
    else
        failwithf "Unknown DbKey tag: %d" tag

// =========================================================================
// Key Ranges
// =========================================================================

/// Key range matching (for IDBKeyRange queries)
type KeyRange =
    | Only of DbKey
    | LowerBound of key: DbKey * isOpen: bool
    | UpperBound of key: DbKey * isOpen: bool
    | Bound of lower: DbKey * upper: DbKey * lowerOpen: bool * upperOpen: bool
    | All

/// Check if a key falls within a range
let contains (range: KeyRange) (key: DbKey) : bool =
    match range with
    | All -> true
    | Only k -> compare key k = 0
    | LowerBound(lower, isOpen) ->
        let c = compare key lower
        if isOpen then c > 0 else c >= 0
    | UpperBound(upper, isOpen) ->
        let c = compare key upper
        if isOpen then c < 0 else c <= 0
    | Bound(lower, upper, lowerOpen, upperOpen) ->
        let cl = compare key lower
        let cu = compare key upper
        let aboveLower = if lowerOpen then cl > 0 else cl >= 0
        let belowUpper = if upperOpen then cu < 0 else cu <= 0
        aboveLower && belowUpper

/// Check if a key is at or above the lower bound of a range.
/// Used for cursor start positioning in B+ tree scans.
let isAboveLower (range: KeyRange) (key: DbKey) : bool =
    match range with
    | All -> true
    | Only k -> compare key k >= 0
    | LowerBound(lower, isOpen) ->
        let c = compare key lower
        if isOpen then c > 0 else c >= 0
    | UpperBound _ -> true
    | Bound(lower, _, lowerOpen, _) ->
        let c = compare key lower
        if lowerOpen then c > 0 else c >= 0
