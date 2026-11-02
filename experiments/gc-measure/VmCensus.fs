/// Census of the rendering engine's live data for docs/GC-RENDERING-MEASUREMENT.md.
///
/// Walks the .NET object graph the engine holds after a page load (BROWSE_GC_CENSUS=<file>
/// on --browse) and prices every object in the VM's representation, as the FCS path lays
/// it out (experiments/fcs-renderer/FSharpLayoutCompiler/LayoutEmit.fs, compiler/CodeGen/
/// LowCodeGen.fs fsharpAggregateAllocSize). The price list is a model of what the typed
/// front-end does today; a real run of it on a page is not possible yet.
///   record / class   8 + 4 per slot; float and int64 two slots, everything else one
///   union case      8 + 4 per slot + 1 tag slot; a case without fields is immediate: 0
///   option Some     16; None is immediate
///   list cons       16; [] is immediate
///   tuple           like a record
///   Map             per tree node 32 (the VM's map is a sorted list: a cons and a pair)
///   string          4 + 2 per UTF-16 unit
///   array           8 + 4 per reference or int, 8 per float, 1 per byte
/// All sizes round up to 8 bytes. Objects are counted once (by identity), under the first
/// root that reaches them, so the order of the roots is the attribution order.
module GcMeasure.VmCensus

open System
open System.Collections.Generic
open System.Reflection
open Microsoft.FSharp.Reflection

let private align8 (n: int64) = (n + 7L) &&& ~~~7L

type private TypeInfo =
    { Fields: FieldInfo[]          // reference-carrying fields to follow
      Slots: int
      Follow: bool
      IsNullaryUnionCase: bool
      Name: string }

let private allFields (t: Type) =
    let rec go (t: Type) acc =
        if isNull t || t = typeof<obj> then acc
        else go t.BaseType (Array.append (t.GetFields(BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic ||| BindingFlags.DeclaredOnly)) acc)
    go t [||]

let rec private slotsOfField (t: Type) : int =
    if t = typeof<float> || t = typeof<int64> || t = typeof<uint64> || t = typeof<DateTime> || t = typeof<TimeSpan> then 2
    elif t.IsPrimitive || t.IsEnum then 1
    elif t.IsValueType then
        allFields t |> Array.sumBy (fun f -> slotsOfField f.FieldType) |> max 1
    else 1

let private follows (t: Type) =
    let n = if isNull t.Namespace then "" else t.Namespace
    if typeof<Delegate>.IsAssignableFrom t then false
    elif t.IsGenericType && t.GetGenericTypeDefinition().Name.StartsWith "FSharpFunc" then false
    elif t.BaseType <> null && t.BaseType.IsGenericType && t.BaseType.GetGenericTypeDefinition().Name.StartsWith "FSharpFunc" then false
    elif n.StartsWith "System.Collections" || t.Name.StartsWith "Tuple`" || t.Name.StartsWith "ValueTuple`" then true
    elif n.StartsWith "System" || n.StartsWith "Microsoft.Win32" then false
    // Font tables are read-only buffers outside the VM (docs/ARCHITECTURE-BOUNDARY.md).
    elif n.StartsWith "Rbt.OpenType" || n.StartsWith "Rbt.Shaper" then false
    else true

let private friendly (t: Type) =
    let rec go (t: Type) =
        if t.IsNested && not (isNull t.DeclaringType) && FSharpType.IsUnion(t.DeclaringType, BindingFlags.Public ||| BindingFlags.NonPublic) then
            t.DeclaringType.Name + "." + t.Name
        elif t.IsGenericType then t.Name.Split('`').[0]
        else t.Name
    go t

let private typeInfoOf =
    let cache = Dictionary<Type, TypeInfo>()
    fun (t: Type) ->
        match cache.TryGetValue t with
        | true, i -> i
        | _ ->
            let fields = allFields t
            let isUnion = FSharpType.IsUnion(t, BindingFlags.Public ||| BindingFlags.NonPublic)
            let dataFields = fields |> Array.filter (fun f -> f.Name <> "_tag")
            let slots = dataFields |> Array.sumBy (fun f -> slotsOfField f.FieldType)
            let refFields =
                fields |> Array.filter (fun f ->
                    let ft = f.FieldType
                    not ft.IsPrimitive && not ft.IsEnum && ft <> typeof<DateTime> && ft <> typeof<TimeSpan>)
            let info =
                { Fields = refFields
                  Slots = if isUnion then slots + 1 else slots
                  Follow = follows t
                  IsNullaryUnionCase = isUnion && dataFields.Length = 0
                  Name = friendly t }
            cache.[t] <- info
            info

type Row = { mutable Count: int64; mutable Bytes: int64 }

type Census() =
    let visited = HashSet<obj>(ReferenceEqualityComparer.Instance)
    let table = Dictionary<struct (string * string), Row>()
    let stack = Stack<obj>()
    let bump root name (bytes: int64) =
        let key = struct (root, name)
        match table.TryGetValue key with
        | true, r -> r.Count <- r.Count + 1L; r.Bytes <- r.Bytes + bytes
        | _ -> table.[key] <- { Count = 1L; Bytes = bytes }
    member _.Table = table
    /// Value-typed fields can carry references: they are flattened in place.
    member private this.PushFieldsOf (o: obj) (fields: FieldInfo[]) =
        for f in fields do
            let v = f.GetValue o
            if not (isNull v) then
                let ft = v.GetType()
                if ft.IsValueType then
                    let fi = typeInfoOf ft
                    if fi.Fields.Length > 0 then this.PushFieldsOf v fi.Fields
                else stack.Push v
    member this.Walk (root: string) (start: obj) =
        if not (isNull start) then stack.Push start
        while stack.Count > 0 do
            let o = stack.Pop()
            if visited.Add o then
                let t = o.GetType()
                match o with
                | :? string as s -> bump root "string" (align8 (4L + 2L * int64 s.Length))
                | :? Array as a ->
                    let et = t.GetElementType()
                    if et.IsPrimitive then
                        let unit = if et = typeof<byte> || et = typeof<sbyte> then 1L elif et = typeof<float> || et = typeof<int64> then 8L else 4L
                        bump root (sprintf "array<%s>" et.Name) (align8 (8L + unit * int64 a.Length))
                    else
                        let unit = if et.IsValueType then 4L * int64 (slotsOfField et) else 4L
                        bump root (sprintf "array<%s>" (friendly et)) (align8 (8L + unit * int64 a.Length))
                        if not et.IsEnum then
                            for item in a do
                                if not (isNull item) then
                                    let it = item.GetType()
                                    if it.IsValueType then
                                        let fi = typeInfoOf it
                                        if fi.Fields.Length > 0 then this.PushFieldsOf item fi.Fields
                                    else stack.Push item
                | _ ->
                    let info = typeInfoOf t
                    let isMapNode = t.Name.StartsWith "MapTree"
                    let isList = t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<list<_>>
                    let isMapWrapper = t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Map<_, _>>
                    let isSetWrapper = t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Set<_>>
                    if isList then
                        // A cons cell; the empty list is the shared immediate.
                        let tailField = t.GetProperty("TailOrNull", BindingFlags.Instance ||| BindingFlags.Public ||| BindingFlags.NonPublic)
                        let isEmpty = isNull (tailField.GetValue o)
                        if not isEmpty then bump root "list-cons" 16L
                        if info.Follow && not isEmpty then this.PushFieldsOf o info.Fields
                    elif isMapWrapper || isSetWrapper then this.PushFieldsOf o info.Fields
                    elif isMapNode || t.Name.StartsWith "SetTree" then
                        bump root (if isMapNode then "map-entry" else "set-entry") 32L
                        this.PushFieldsOf o info.Fields
                    elif t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<option<_>> then
                        bump root "option-some" 16L
                        this.PushFieldsOf o info.Fields
                    elif info.IsNullaryUnionCase then ()
                    else
                        bump root info.Name (align8 (8L + 4L * int64 info.Slots))
                        if info.Follow then this.PushFieldsOf o info.Fields

let private timeMs (f: unit -> unit) =
    let before = GC.GetAllocatedBytesForCurrentThread()
    let sw = Diagnostics.Stopwatch.StartNew()
    f ()
    sw.Stop()
    sw.Elapsed.TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - before

/// `roots`: name and object, in attribution order. `passes`: name, repetitions, one
/// repetition; each prints the .NET bytes allocated on this thread and the time.
let report (path: string) (url: string) (roots: (string * obj) list) (extra: (string * int64) list) (passes: (string * int * (int -> unit)) list) (jsLive: unit -> int64 * int64) =
    use out = new IO.StreamWriter(path)
    out.WriteLine(sprintf "# url\t%s" url)
    for (name, v) in extra do out.WriteLine(sprintf "count\t-\t%s\t%d\t0" name v)
    out.Flush()
    let sw = Diagnostics.Stopwatch.StartNew()
    let census = Census()
    for (name, o) in roots do census.Walk name o
    out.WriteLine(sprintf "# walk_ms\t%d" sw.ElapsedMilliseconds)
    out.WriteLine "kind\troot\ttype\tcount\tvm_bytes"
    for KeyValue(struct (root, name), row) in census.Table do
        out.WriteLine(sprintf "census\t%s\t%s\t%d\t%d" root name row.Count row.Bytes)
    out.Flush()
    for (name, reps, pass) in passes do
        for i in 1 .. reps do
            let ms, bytes = timeMs (fun () -> pass i)
            out.WriteLine(sprintf "pass\t%s\t%d\t%.2f\t%d" name i ms bytes)
        out.Flush()
    // Last: a forced collection, for the JS live set after the load (it moves JS objects,
    // and the census no longer needs any of them).
    let fromUsed, live = jsLive ()
    out.WriteLine(sprintf "jsheap\t-\tfrom_used\t%d\t0" fromUsed)
    out.WriteLine(sprintf "jsheap\t-\tlive\t%d\t0" live)
