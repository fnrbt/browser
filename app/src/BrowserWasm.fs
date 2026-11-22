module App.BrowserWasm

open System
open System.Runtime.InteropServices
open Js.Compile.Compile
open Js.Value.Tagged
open WasmEngine.Compile
open WasmEngine.Validation

/// Kept in the existing browser world checkpoint, never in JS or a process-wide handle table.
type Realm(serial: int) =
    let moduleLimit = 64
    let modules = ResizeArray<CompiledModule>(moduleLimit)
    let instanceLimit = 32
    let instances = ResizeArray<ValidatedInstance>(instanceLimit)
    let mutable byteBudget = 262144
    let mutable highResult = 0
    let mutable disposed = false

    let decodeByteString (text: string) =
        let bytes = Array.zeroCreate<byte> text.Length
        let mutable valid = true
        for i in 0 .. text.Length - 1 do
            let code = int text.[i]
            if code > 255 then valid <- false
            bytes.[i] <- byte code
        if valid then Some bytes else None

    member _.Serial = serial

    member _.Validate(text: string) =
        match decodeByteString text with
        | Some bytes -> Result.isOk (validate bytes)
        | None -> false

    member _.Compile(text: string) =
        if disposed || modules.Count >= moduleLimit || text.Length > byteBudget then -1
        else
            match decodeByteString text with
            | None -> 0
            | Some bytes ->
                match validate bytes with
                | Error _ -> 0
                | Ok wasm ->
                    let compiled = new CompiledModule(wasm)
                    try modules.Add compiled
                    with _ ->
                        (compiled :> IDisposable).Dispose()
                        reraise()
                    byteBudget <- byteBudget - bytes.Length
                    modules.Count

    member _.Instantiate(id: int) =
        if disposed || id <= 0 || id > modules.Count || instances.Count >= instanceLimit then 0
        else
            let instance = modules.[id - 1].Instantiate()
            instances.Add instance
            instances.Count

    member _.ExportCount(id: int) =
        if disposed || id <= 0 || id > modules.Count then -1
        else modules.[id - 1].ExportCount

    member _.ExportField(id: int, packed: int) =
        if disposed || id <= 0 || id > modules.Count || packed < 0 then -1
        else
            let compiled = modules.[id - 1]
            let index, field = packed >>> 16, packed &&& 65535
            if index >= compiled.ExportCount then -1
            else
                let name, fn, arity, result = compiled.ExportAt index
                match field with
                | 0 -> fn
                | 1 -> arity
                | 2 -> if result then 1 else 0
                | 3 -> name.Length
                | n when n - 4 < name.Length -> int name.[n - 4]
                | _ -> -1

    member _.Invoke(id: int, arguments: string) =
        if disposed || id <= 0 || id > instances.Count || arguments.Length < 1 || arguments.Length % 2 <> 1 then -1
        else
            let fn = int arguments.[0]
            let argc = (arguments.Length - 1) / 2
            let argv = Array.zeroCreate<int32> argc
            for i in 0 .. argc - 1 do
                argv.[i] <- int32 arguments.[1 + 2 * i] ||| (int32 arguments.[2 + 2 * i] <<< 16)
            let result = instances.[id - 1].Invoke(fn, argv)
            highResult <- int (uint32 result >>> 16)
            int (result &&& 65535)

    member _.HighResult = highResult

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                for instance in instances do (instance :> IDisposable).Dispose()
                instances.Clear()
                for compiled in modules do (compiled :> IDisposable).Dispose()
                modules.Clear()

let mutable private active: Realm option = None
let capture () = active
let restore realm = active <- realm

let dispose realm = realm |> Option.iter (fun (value: Realm) -> (value :> IDisposable).Dispose())

let disposeActive () =
    dispose active
    active <- None

let private smi bits =
    let value = int32 bits
    if value &&& 7 = 1 then value >>> 3 else -1

// Inputs are ordinary JS strings, not pointers supplied by the page. Read their length
// before copying; neither this read nor native execution allocates or collects in JS.
let private boundedString maxLength bits =
    let value = int32 bits
    if not (isHeap value) || readHeapTagVal value <> HeapTag.String then None
    else
        let address = nativeint (heapAbsolute value)
        let length = Marshal.ReadInt32(address) >>> 8
        if length > maxLength then None
        else Js.Runtime.Builtins.tryDecodeTaggedString bits

let private command (op: int64) (a: int64) (b: int64) : int64 =
    // A managed exception must never unwind across the native JS callback frame.
    try
        let request = smi op
        match active with
        | Some realm when request >= 0 && (request >>> 3) = realm.Serial ->
            match request &&& 7 with
            | 0 -> match boundedString 65536 a with Some text when realm.Validate text -> 1L | _ -> 0L
            | 1 -> match boundedString 65536 a with Some text -> int64 (realm.Compile text) | _ -> 0L
            | 2 -> int64 (realm.Instantiate(smi a))
            | 3 -> int64 (realm.ExportCount(smi a))
            | 4 -> int64 (realm.ExportField(smi a, smi b))
            | 5 -> match boundedString 129 b with Some text -> int64 (realm.Invoke(smi a, text)) | _ -> -1L
            | 6 -> int64 realm.HighResult
            | _ -> -1L
        | _ -> -1L
    with
    | WasmTrap Trap.OutOfBounds -> -2L
    | WasmTrap Trap.FuelExhausted -> -3L
    | WasmTrap Trap.Unreachable -> -4L
    | WasmTrap Trap.DivideByZero -> -5L
    | WasmTrap Trap.IntegerOverflow -> -6L
    | WasmTrap Trap.TableBounds -> -7L
    | WasmTrap Trap.NullElement -> -8L
    | WasmTrap Trap.SignatureMismatch -> -9L
    | _ -> -1L

let private callback = DomTernaryDelegate(command)

let private source = lazy (
    use stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Browser.WebAssembly.js")
    use reader = new IO.StreamReader(stream)
    reader.ReadToEnd())

let mutable private nextSerial = 0
let mutable private registeredJit: Js.Asm.Jit.JitCompiler option = None

let install (jit: Js.Asm.Jit.JitCompiler) =
    disposeActive ()
    let serial = System.Threading.Interlocked.Increment(&nextSerial)
    if serial >= (1 <<< 25) then invalidOp "Wasm realm limit exceeded"
    let realm = new Realm(serial)
    active <- Some realm
    if not (registeredJit |> Option.exists (fun owner -> obj.ReferenceEquals(owner, jit))) then
        registerManagedHostBuiltin jit "browser_wasm_command" [ HostArg.Raw; HostArg.Raw; HostArg.Raw ] HostResult.Smi callback
        registeredJit <- Some jit
    try
        let entry = compileWithBuiltinAccess true jit (source.Value + "(" + string (serial <<< 3) + ");")
        runWithHeapNamed "browser-wasm-install" entry |> ignore
        Js.Compile.BridgeClass.syncAllocPtr()
    with _ ->
        (realm :> IDisposable).Dispose()
        active <- None
        reraise()
