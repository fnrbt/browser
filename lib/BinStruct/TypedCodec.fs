/// Typed record-based binary codec with attributes
///
/// Records with field attributes define both wire layout and value type:
///
///   [<Format("mov r64, [r64+disp32]")>]
///   type MovRegMem = {
///       [<Virtual>]              Dst: uint64
///       [<Bits(1)>]              RexR: uint64
///       ...
///   }
///
///   type MovRegMem with
///       static member Encode = [ compute <@ fun v -> v.RexR @> <@ fun v -> v.Dst >>> 3 @> ]
///       static member Decode = [ compute <@ fun v -> v.Dst @> <@ fun v -> (v.RexR <<< 3) ||| v.Reg @> ]
///
/// API:
///   let bytes = encode<MovRegMem> { Dst = 8UL; Src = 3UL; ... }
///   let decoded : MovRegMem = decode<MovRegMem> bytes
module Js.BinStruct.TypedCodec

open System
open System.Reflection
open Microsoft.FSharp.Quotations
open Microsoft.FSharp.Quotations.Patterns
open Microsoft.FSharp.Quotations.ExprShape
open Js.BinStruct.Codec

/// Format name attribute (goes on the type)
[<AttributeUsage(AttributeTargets.Class ||| AttributeTargets.Struct)>]
type FormatAttribute(name: string) =
    inherit Attribute()
    member _.Name = name

/// Virtual field: zero width, user provides on write, computed on read
[<AttributeUsage(AttributeTargets.Property)>]
type VirtualAttribute() =
    inherit Attribute()

/// Bit field (MSB first)
[<AttributeUsage(AttributeTargets.Property)>]
type BitsAttribute(n: int) =
    inherit Attribute()
    member _.Width = n

/// Little-endian byte field
[<AttributeUsage(AttributeTargets.Property)>]
type BytesLEAttribute(n: int) =
    inherit Attribute()
    member _.Width = n

/// Big-endian byte field
[<AttributeUsage(AttributeTargets.Property)>]
type BytesBEAttribute(n: int) =
    inherit Attribute()
    member _.Width = n

/// Unsigned LEB128 (variable-length encoding)
[<AttributeUsage(AttributeTargets.Property)>]
type LEB128UAttribute() =
    inherit Attribute()

/// Signed LEB128 (variable-length encoding)
[<AttributeUsage(AttributeTargets.Property)>]
type LEB128SAttribute() =
    inherit Attribute()

/// Literal value (verified on read, emitted on write)
[<AttributeUsage(AttributeTargets.Property)>]
type LitAttribute(value: uint64) =
    inherit Attribute()
    member _.Value = value

/// Extract field name from quotation <@ fun v -> v.Field @>
let private getFieldName (expr: Expr) : string =
    match expr with
    | Lambda (_, PropertyGet (_, prop, _)) -> prop.Name
    | _ -> failwithf "Expected lambda selecting a property: %A" expr

/// Extract field references from quotation body
let private extractDeps (expr: Expr) : string list =
    let rec walk acc = function
        | PropertyGet (Some _, prop, _) -> prop.Name :: acc
        | ShapeCombination (_, exprs) -> List.fold walk acc exprs
        | ShapeVar _ -> acc
        | ShapeLambda (_, body) -> walk acc body
    walk [] expr |> List.distinct

/// Compiled compute rule
type ComputeRule<'T> = {
    Target: string
    Deps: string list
    Compute: 'T -> uint64
}

/// Build a compute rule from quotations
let compute (target: Expr<'T -> 'a>) (body: Expr<'T -> uint64>) : ComputeRule<'T> =
    let targetField = getFieldName target
    let deps = extractDeps body
    // Use F#'s built-in quotation evaluator instead of LINQ conversion
    let evaluator = Microsoft.FSharp.Linq.RuntimeHelpers.LeafExpressionConverter.EvaluateQuotation body :?> ('T -> uint64)
    { Target = targetField; Deps = deps; Compute = evaluator }

/// Build Format from record type with attributes
let private buildFormat<'T> () : Format =
    let ty = typeof<'T>

    let formatName =
        ty.GetCustomAttribute<FormatAttribute>()
        |> Option.ofObj
        |> Option.map (fun attr -> attr.Name)
        |> Option.defaultValue ty.Name

    let fields =
        ty.GetProperties(BindingFlags.Public ||| BindingFlags.Instance)
        |> Array.map (fun prop ->
            let name = prop.Name

            // Determine width
            let width =
                match prop.GetCustomAttribute<VirtualAttribute>() |> Option.ofObj with
                | Some _ -> Bits 0
                | None ->
                    match prop.GetCustomAttribute<BitsAttribute>() |> Option.ofObj with
                    | Some attr -> Bits attr.Width
                    | None ->
                        match prop.GetCustomAttribute<BytesLEAttribute>() |> Option.ofObj with
                        | Some attr -> Bytes (attr.Width, LE)
                        | None ->
                            match prop.GetCustomAttribute<BytesBEAttribute>() |> Option.ofObj with
                            | Some attr -> Bytes (attr.Width, BE)
                            | None ->
                                match prop.GetCustomAttribute<LEB128UAttribute>() |> Option.ofObj with
                                | Some _ -> LEB128U
                                | None ->
                                    match prop.GetCustomAttribute<LEB128SAttribute>() |> Option.ofObj with
                                    | Some _ -> LEB128S
                                    | None ->
                                        failwithf "Field '%s' missing width attribute (Virtual, Bits, BytesLE, BytesBE, LEB128U, LEB128S)" name

            // Check for literal
            let source =
                prop.GetCustomAttribute<LitAttribute>()
                |> Option.ofObj
                |> Option.map (fun attr -> Literal attr.Value)
                |> Option.defaultValue Given

            { Name = name; Width = width; Source = source })
        |> Array.toList

    { Name = formatName; Fields = fields }

/// Get Encode compute rules from static member
let private getEncodeRules<'T> () : ComputeRule<'T> list =
    let ty = typeof<'T>
    ty.GetProperty("Encode", BindingFlags.Public ||| BindingFlags.Static)
    |> Option.ofObj
    |> Option.bind (fun prop ->
        try
            match prop.GetValue(null) with
            | :? (ComputeRule<'T> list) as rules -> Some rules
            | _ -> None
        with _ -> None)
    |> Option.defaultValue []

/// Get Decode compute rules from static member
let private getDecodeRules<'T> () : ComputeRule<'T> list =
    let ty = typeof<'T>
    ty.GetProperty("Decode", BindingFlags.Public ||| BindingFlags.Static)
    |> Option.ofObj
    |> Option.bind (fun prop ->
        match prop.GetValue(null) with
        | :? (ComputeRule<'T> list) as rules -> Some rules
        | _ -> None)
    |> Option.defaultValue []

/// Convert record to Map<string, uint64>
let private recordToMap<'T> (value: 'T) : Map<string, uint64> =
    typeof<'T>.GetProperties(BindingFlags.Public ||| BindingFlags.Instance)
    |> Array.fold (fun m prop ->
        let v = prop.GetValue(value)
        match v with
        | :? uint64 as u -> Map.add prop.Name u m
        | _ -> m) Map.empty

/// Convert Map<string, uint64> to record
let private mapToRecord<'T> (bindings: Map<string, uint64>) : 'T =
    let ty = typeof<'T>
    let fields =
        ty.GetProperties(BindingFlags.Public ||| BindingFlags.Instance)
        |> Array.map (fun prop ->
            let value =
                match Map.tryFind prop.Name bindings with
                | Some v -> box v
                | None -> box 0UL  // default to 0
            (prop.Name, value))
    Microsoft.FSharp.Reflection.FSharpValue.MakeRecord(ty, fields |> Array.map snd) :?> 'T

/// Apply compute rules to resolve derived fields
let private applyComputes<'T> (rules: ComputeRule<'T> list) (initial: Map<string, uint64>) : Map<string, uint64> =
    let mutable resolved = initial
    let mutable changed = true

    while changed do
        changed <- false
        for rule in rules do
            if not (Map.containsKey rule.Target resolved) then
                if rule.Deps |> List.forall (fun d -> Map.containsKey d resolved) then
                    // Reconstruct a record from current bindings to pass to compute function
                    let partial = mapToRecord<'T> resolved
                    let value = rule.Compute partial
                    resolved <- Map.add rule.Target value resolved
                    changed <- true

    resolved

/// Cached per-type encoding data (computed once, reused for all calls)
type private CachedEncodeData<'T> = {
    Format: Format
    EncodeRules: ComputeRule<'T> list
    PropNames: string[]
    /// Pre-compiled property getters (avoids prop.GetValue reflection)
    Getters: ('T -> uint64)[]
    ComputedTargets: Set<string>
    LitFields: Set<string>
    /// True if all compute rules depend only on given (non-computed) fields
    AllSimple: bool
    /// Pre-compiled record constructor (faster than FSharpValue.MakeRecord)
    RecordCtor: obj[] -> obj
}

/// Static generic cache — one instance per type 'T, lazily initialized
[<AbstractClass; Sealed>]
type private EncoderCache<'T>() =
    static let data = lazy (
        let fmt = buildFormat<'T>()
        let encodeRules = getEncodeRules<'T>()
        let props = typeof<'T>.GetProperties(BindingFlags.Public ||| BindingFlags.Instance)
        let propNames = props |> Array.map (fun p -> p.Name)
        // Pre-compile property getters via delegates (avoids boxing from MethodInfo.Invoke)
        let getters =
            props |> Array.map (fun p ->
                let del = Delegate.CreateDelegate(typeof<Func<'T, uint64>>, p.GetGetMethod()) :?> Func<'T, uint64>
                fun (v: 'T) -> del.Invoke(v))
        let computedTargets = encodeRules |> List.map (fun r -> r.Target) |> Set.ofList
        let litFields =
            fmt.Fields
            |> List.choose (fun f -> match f.Source with | Literal _ -> Some f.Name | _ -> None)
            |> Set.ofList
        // Check if all compute rules depend only on non-computed fields (common case for x86)
        let allSimple =
            encodeRules |> List.forall (fun rule ->
                rule.Deps |> List.forall (fun d -> not (Set.contains d computedTargets)))
        let ctor = Microsoft.FSharp.Reflection.FSharpValue.PreComputeRecordConstructor(typeof<'T>)
        {
            Format = fmt
            EncodeRules = encodeRules
            PropNames = propNames
            Getters = getters
            ComputedTargets = computedTargets
            LitFields = litFields
            AllSimple = allSimple
            RecordCtor = ctor
        })
    static member Data = data.Value

/// Cached per-type decoding data
[<AbstractClass; Sealed>]
type private DecoderCache<'T>() =
    static let data = lazy (
        let fmt = buildFormat<'T>()
        let decodeRules = getDecodeRules<'T>()
        let props = typeof<'T>.GetProperties(BindingFlags.Public ||| BindingFlags.Instance)
        let propNames = props |> Array.map (fun p -> p.Name)
        let ctor = Microsoft.FSharp.Reflection.FSharpValue.PreComputeRecordConstructor(typeof<'T>)
        (fmt, decodeRules, propNames, ctor))
    static member Data = data.Value

/// Encode a typed record to bytes (cached, fast path)
let encode<'T> (value: 'T) : byte[] =
    let c = EncoderCache<'T>.Data

    // Build initial bindings using pre-compiled getters (no reflection per call)
    let mutable resolved = Map.empty
    for i = 0 to c.PropNames.Length - 1 do
        let name = c.PropNames.[i]
        if not (Set.contains name c.ComputedTargets) && not (Set.contains name c.LitFields) then
            resolved <- Map.add name (c.Getters.[i] value) resolved

    // Apply compute rules
    if c.AllSimple then
        // Fast path: all rules depend only on given/virtual fields,
        // so we can evaluate them directly on the original record
        for rule in c.EncodeRules do
            resolved <- Map.add rule.Target (rule.Compute value) resolved
    else
        // General path with dependency resolution
        let mutable changed = true
        while changed do
            changed <- false
            for rule in c.EncodeRules do
                if not (Map.containsKey rule.Target resolved) then
                    if rule.Deps |> List.forall (fun d -> Map.containsKey d resolved) then
                        // Use pre-compiled constructor instead of FSharpValue.MakeRecord
                        let args = c.PropNames |> Array.map (fun n ->
                            match Map.tryFind n resolved with
                            | Some v -> box v
                            | None -> box 0UL)
                        let partial = c.RecordCtor args :?> 'T
                        let v = rule.Compute partial
                        resolved <- Map.add rule.Target v resolved
                        changed <- true

    write c.Format resolved

/// Decode bytes to a typed record
let decode<'T> (data: byte[]) : 'T =
    let (fmt, decodeRules, propNames, ctor) = DecoderCache<'T>.Data
    let wireBindings = read fmt data
    // Apply decode compute rules
    let mutable resolved = wireBindings
    let mutable changed = true
    while changed do
        changed <- false
        for rule in decodeRules do
            if not (Map.containsKey rule.Target resolved) then
                if rule.Deps |> List.forall (fun d -> Map.containsKey d resolved) then
                    let args = propNames |> Array.map (fun n ->
                        match Map.tryFind n resolved with
                        | Some v -> box v
                        | None -> box 0UL)
                    let partial = ctor args :?> 'T
                    let v = rule.Compute partial
                    resolved <- Map.add rule.Target v resolved
                    changed <- true
    // Build record from resolved bindings
    let args = propNames |> Array.map (fun n ->
        match Map.tryFind n resolved with
        | Some v -> box v
        | None -> box 0UL)
    ctor args :?> 'T
