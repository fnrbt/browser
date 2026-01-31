/// Poke-inspired bidirectional binary format DSL
///
/// Key insight from GNU poke: a single type definition serves as both
/// encoder AND decoder. The "program" (field list) defines serialization
/// order, while field values form a dependency graph that's resolved
/// independently of that order.
///
/// Write (two-phase):
///   1. Resolve: given values + literals → compute derived fields via deps
///   2. Emit: walk definition order, write each field's resolved value
///
/// Read (two-phase):
///   1. Scan: walk definition order, read wire fields, bind values
///   2. Lift: resolve virtual fields (zero-width computed) from bindings
///
/// Virtual fields (Bits 0 + Computed) are logical values split across
/// multiple wire fields. Example: register number split into REX extension
/// bit + ModRM low 3 bits. On read they're reconstructed; on write they're
/// provided by the user and used to compute the wire fields.
module Js.BinStruct.Codec

open System

/// Byte order for multi-byte fields
type Endian = LE | BE

/// Field width: bit fields are MSB-first within bytes; byte fields align first
type Width =
    | Bits of int            // Bit field (MSB first). 0 = virtual (no I/O).
    | Bytes of int * Endian  // Byte-aligned, with endianness
    | LEB128U                // Unsigned LEB128 (variable length)
    | LEB128S                // Signed LEB128 (variable length)

/// How a field's value is determined
type Source =
    /// User provides (write) / read from stream (read)
    | Given
    /// Fixed constant; verified on read, emitted on write
    | Literal of uint64
    /// Derived from named fields. On write: computed from deps.
    /// On read: read from stream (wire value). Use Bits 0 for
    /// fields that are computed on BOTH sides (virtual).
    | Computed of deps: string list * compute: (Map<string, uint64> -> uint64)
    /// Field present only when predicate holds (evaluated against current bindings)
    | Conditional of pred: (Map<string, uint64> -> bool) * source: Source

/// A single field in a binary format
type FieldSpec = {
    Name: string
    Width: Width
    Source: Source
}

/// A named binary format (ordered list of fields)
type Format = {
    Name: string
    Fields: FieldSpec list
}

/// Bit-level reader — MSB first within each byte
type BitReader(data: byte[]) =
    let mutable bytePos = 0
    let mutable bitPos = 0  // 0–7: bits consumed in current byte

    member _.ReadBits(n: int) : uint64 =
        let mutable result = 0UL
        for _ in 1..n do
            let b = if bytePos < data.Length then data.[bytePos] else 0uy
            let bit = (b >>> (7 - bitPos)) &&& 1uy
            result <- (result <<< 1) ||| uint64 bit
            bitPos <- bitPos + 1
            if bitPos = 8 then
                bitPos <- 0
                bytePos <- bytePos + 1
        result

    member _.ReadBytesLE(n: int) : uint64 =
        if bitPos > 0 then bitPos <- 0; bytePos <- bytePos + 1
        let mutable result = 0UL
        for i in 0 .. n - 1 do
            if bytePos + i < data.Length then
                result <- result ||| (uint64 data.[bytePos + i] <<< (i * 8))
        bytePos <- bytePos + n
        result

    member _.ReadBytesBE(n: int) : uint64 =
        if bitPos > 0 then bitPos <- 0; bytePos <- bytePos + 1
        let mutable result = 0UL
        for i in 0 .. n - 1 do
            if bytePos + i < data.Length then
                result <- (result <<< 8) ||| uint64 data.[bytePos + i]
        bytePos <- bytePos + n
        result

    /// Read unsigned LEB128 (variable-length encoding)
    member _.ReadLEB128U() : uint64 =
        if bitPos > 0 then bitPos <- 0; bytePos <- bytePos + 1
        let mutable result = 0UL
        let mutable shift = 0
        let mutable loop = true
        while loop && bytePos < data.Length do
            let b = data.[bytePos]
            bytePos <- bytePos + 1
            result <- result ||| (uint64 (b &&& 0x7Fuy) <<< shift)
            shift <- shift + 7
            if b &&& 0x80uy = 0uy then loop <- false
        result

    /// Read signed LEB128 (variable-length encoding)
    member _.ReadLEB128S() : int64 =
        if bitPos > 0 then bitPos <- 0; bytePos <- bytePos + 1
        let mutable result = 0L
        let mutable shift = 0
        let mutable loop = true
        let mutable lastByte = 0uy
        while loop && bytePos < data.Length do
            lastByte <- data.[bytePos]
            bytePos <- bytePos + 1
            result <- result ||| (int64 (lastByte &&& 0x7Fuy) <<< shift)
            shift <- shift + 7
            if lastByte &&& 0x80uy = 0uy then loop <- false
        // Sign extend if highest bit of final byte is set
        if shift < 64 && (lastByte &&& 0x40uy) <> 0uy then
            result <- result ||| (~~~0L <<< shift)
        result

/// Bit-level writer — MSB first within each byte
type BitWriter() =
    let buf = ResizeArray<byte>()
    let mutable currentByte = 0uy
    let mutable bitPos = 0  // 0–7: bits written in current byte

    member _.WriteBits(value: uint64, n: int) =
        for i in (n - 1) .. -1 .. 0 do
            let bit = byte ((value >>> i) &&& 1UL)
            currentByte <- currentByte ||| (bit <<< (7 - bitPos))
            bitPos <- bitPos + 1
            if bitPos = 8 then
                buf.Add(currentByte)
                currentByte <- 0uy
                bitPos <- 0

    member _.WriteBytesLE(value: uint64, n: int) =
        if bitPos > 0 then buf.Add(currentByte); currentByte <- 0uy; bitPos <- 0
        for i in 0 .. n - 1 do
            buf.Add(byte (value >>> (i * 8)))

    member _.WriteBytesBE(value: uint64, n: int) =
        if bitPos > 0 then buf.Add(currentByte); currentByte <- 0uy; bitPos <- 0
        for i in (n - 1) .. -1 .. 0 do
            buf.Add(byte (value >>> (i * 8)))

    /// Write unsigned LEB128 (variable-length encoding)
    member _.WriteLEB128U(value: uint64) =
        if bitPos > 0 then buf.Add(currentByte); currentByte <- 0uy; bitPos <- 0
        let mutable v = value
        let mutable loop = true
        while loop do
            let b = byte (v &&& 0x7FUL)
            v <- v >>> 7
            if v = 0UL then
                buf.Add(b)
                loop <- false
            else
                buf.Add(b ||| 0x80uy)

    /// Write signed LEB128 (variable-length encoding)
    member _.WriteLEB128S(value: int64) =
        if bitPos > 0 then buf.Add(currentByte); currentByte <- 0uy; bitPos <- 0
        let mutable v = value
        let mutable loop = true
        while loop do
            let b = byte (v &&& 0x7FL)
            v <- v >>> 7  // arithmetic shift for signed
            // Check if we're done: remaining bits are all sign extension
            let signBit = (b &&& 0x40uy) <> 0uy
            if (v = 0L && not signBit) || (v = -1L && signBit) then
                buf.Add(b)
                loop <- false
            else
                buf.Add(b ||| 0x80uy)

    member _.Flush() =
        if bitPos > 0 then buf.Add(currentByte); currentByte <- 0uy; bitPos <- 0

    member _.ToArray() =
        if bitPos > 0 then Array.append (buf.ToArray()) [| currentByte |]
        else buf.ToArray()

// A virtual field has zero width and is computed on both read and write
let private isVirtual (f: FieldSpec) =
    match f.Width with
    | Bits 0 -> true
    | _ -> false

// Unwrap one level of Conditional to get the inner source
let private innerSource (s: Source) =
    match s with
    | Conditional (_, inner) -> inner
    | s -> s

/// Read a format from bytes, returning field name → value bindings.
/// Wire fields are read in definition order; virtual fields are resolved
/// from bindings after the scan.
let read (fmt: Format) (data: byte[]) : Map<string, uint64> =
    let reader = BitReader(data)
    let mutable bindings = Map.empty

    // Pass 1: read wire fields
    for field in fmt.Fields do
        if not (isVirtual field) then
            let active =
                match field.Source with
                | Conditional (pred, _) -> pred bindings
                | _ -> true
            if active then
                let value =
                    match field.Width with
                    | Bits n -> reader.ReadBits(n)
                    | Bytes (n, LE) -> reader.ReadBytesLE(n)
                    | Bytes (n, BE) -> reader.ReadBytesBE(n)
                    | LEB128U -> reader.ReadLEB128U()
                    | LEB128S -> uint64 (reader.ReadLEB128S())
                // Verify literal value
                match innerSource field.Source with
                | Literal expected when value <> expected ->
                    failwithf "'%s' field '%s': expected 0x%X, got 0x%X"
                        fmt.Name field.Name expected value
                | _ -> ()
                bindings <- Map.add field.Name value bindings

    // Pass 2: resolve virtual fields from bindings
    let mutable changed = true
    while changed do
        changed <- false
        for field in fmt.Fields do
            if isVirtual field && not (Map.containsKey field.Name bindings) then
                match innerSource field.Source with
                | Computed (deps, compute) ->
                    if deps |> List.forall (fun d -> Map.containsKey d bindings) then
                        bindings <- Map.add field.Name (compute bindings) bindings
                        changed <- true
                | _ -> ()

    bindings

/// Write a format to bytes from user-provided field values.
/// Phase 1 resolves the dependency graph; phase 2 emits in definition order.
let write (fmt: Format) (given: Map<string, uint64>) : byte[] =
    let writer = BitWriter()

    // Phase 1: resolve all field values via fixed-point iteration
    let mutable resolved = given

    // Seed with literal values
    for field in fmt.Fields do
        match innerSource field.Source with
        | Literal v -> resolved <- Map.add field.Name v resolved
        | _ -> ()

    // Resolve computed fields until fixed point
    let mutable changed = true
    while changed do
        changed <- false
        for field in fmt.Fields do
            if not (Map.containsKey field.Name resolved) then
                match innerSource field.Source with
                | Computed (deps, compute) ->
                    if deps |> List.forall (fun d -> Map.containsKey d resolved) then
                        resolved <- Map.add field.Name (compute resolved) resolved
                        changed <- true
                | _ -> ()

    // Phase 2: emit wire fields in definition order
    for field in fmt.Fields do
        if not (isVirtual field) then
            let active =
                match field.Source with
                | Conditional (pred, _) -> pred resolved
                | _ -> true
            if active then
                match Map.tryFind field.Name resolved with
                | None ->
                    failwithf "'%s': unresolved field '%s'" fmt.Name field.Name
                | Some value ->
                    match field.Width with
                    | Bits n -> writer.WriteBits(value, n)
                    | Bytes (n, LE) -> writer.WriteBytesLE(value, n)
                    | Bytes (n, BE) -> writer.WriteBytesBE(value, n)
                    | LEB128U -> writer.WriteLEB128U(value)
                    | LEB128S -> writer.WriteLEB128S(int64 value)

    writer.Flush()
    writer.ToArray()

/// Print a format's decoded bindings
let printFormat (fmt: Format) (bindings: Map<string, uint64>) =
    for field in fmt.Fields do
        match Map.tryFind field.Name bindings with
        | Some v ->
            let tag = if isVirtual field then " [virtual]" else ""
            let valStr =
                match field.Width with
                | Bits 0 -> sprintf "%d" v
                | Bits n -> sprintf "%d (0b%s)" v (Convert.ToString(int64 v, 2).PadLeft(n, '0'))
                | Bytes _ -> sprintf "0x%X" v
                | LEB128U -> sprintf "%d (leb128u)" v
                | LEB128S -> sprintf "%d (leb128s)" (int64 v)
            printfn "    %-12s = %s%s" field.Name valStr tag
        | None -> ()

/// DSL field constructors
module F =
    let bit name : FieldSpec = { Name = name; Width = Bits 1; Source = Given }
    let bits n name : FieldSpec = { Name = name; Width = Bits n; Source = Given }
    let bytesLE n name : FieldSpec = { Name = name; Width = Bytes(n, LE); Source = Given }
    let bytesBE n name : FieldSpec = { Name = name; Width = Bytes(n, BE); Source = Given }
    let leb128u name : FieldSpec = { Name = name; Width = LEB128U; Source = Given }
    let leb128s name : FieldSpec = { Name = name; Width = LEB128S; Source = Given }

    /// Set field to a literal constant
    let lit v (f: FieldSpec) = { f with Source = Literal v }
    /// Set field as computed from named dependencies
    let computed deps fn (f: FieldSpec) = { f with Source = Computed(deps, fn) }
    /// Make field conditional on a predicate
    let when' pred (f: FieldSpec) = { f with Source = Conditional(pred, f.Source) }

/// Create a named format from a field list
let format name fields : Format = { Name = name; Fields = fields }
