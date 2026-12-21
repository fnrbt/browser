/// WASM Host - manages WASM instance lifecycle
/// Handles streaming compilation and instance management
module Browser.WasmHost

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Browser.SharedMemory
open Rbt.Http

/// WASM instance state
type WasmInstance = {
    Id: int
    /// Function table: array of native function pointers
    FuncTable: nativeint[]
    /// Memory base pointer
    MemoryPtr: nativeint
    /// Memory size in pages
    mutable MemoryPages: int
    /// Pinned memory handle
    MemoryHandle: GCHandle
    /// Exports: name -> function index
    Exports: Map<string, int>
}

/// WASM compilation result
type CompileResult =
    | Success of instance: WasmInstance
    | Error of message: string

/// WASM host manages all instances
type WasmHost() =
    let instances = Dictionary<int, WasmInstance>()
    let httpClient = Platform.BrowserHttp.createSimpleClient SystemEnvironment false []
    let mutable nextInstanceId = 1

    /// Reserve 4GB virtual memory for WASM linear memory (guard page technique)
    let reserveMemory (initialPages: int) : byte[] * GCHandle * nativeint =
        // For now, just allocate what we need
        // TODO: Use VirtualAlloc to reserve 4GB and commit incrementally
        let size = initialPages * 65536
        let memory = Array.zeroCreate<byte> size
        let handle = GCHandle.Alloc(memory, GCHandleType.Pinned)
        let ptr = handle.AddrOfPinnedObject()
        (memory, handle, ptr)

    /// Compile WASM bytes to native code
    member private _.CompileWasm(wasmBytes: byte[], instanceId: int) : CompileResult =
        try
            // Use the WASM engine to compile
            let wasmModule = WasmEngine.Parser.parse wasmBytes

            // Get memory requirements
            let initialPages =
                match wasmModule.Memories with
                | [] -> 1  // Default 1 page
                | mem :: _ -> mem.Min

            // Allocate memory
            let (_memory, handle, memPtr) = reserveMemory initialPages

            // Compile all functions
            use jit = new Js.Asm.Jit.JitCompiler(1024 * 1024)
            let backend = Js.Asm.Backend.X64Backend() :> Js.Asm.BackendInterface.IBackend

            // Translate to IR with baked-in memory pointer
            let irProgram = WasmEngine.ToIR.translateModuleWithArgs wasmModule [] (int64 memPtr)

            // Compile to native via proper pipeline: HL → CPS → Linearity → LowIR
            let addr = WasmEngine.Compile.compileProgramToMachineCode backend jit irProgram

            // Build function table
            // For now, just main entry point
            let funcTable = [| addr |]

            // Build exports map
            let exports =
                wasmModule.Exports
                |> List.choose (fun exp ->
                    match exp.Desc with
                    | WasmEngine.Ast.ExportFunc idx -> Some (exp.Name, idx)
                    | _ -> None)
                |> Map.ofList

            let instance = {
                Id = instanceId
                FuncTable = funcTable
                MemoryPtr = memPtr
                MemoryPages = initialPages
                MemoryHandle = handle
                Exports = exports
            }

            Success instance
        with ex ->
            Error ex.Message

    member private this.DownloadWasmAsync(url: string) : Task<Result<byte[], string>> =
        task {
            match! httpClient.SendAsync(Request.get (Uri url), CancellationToken.None) with
            | Result.Error err -> return Result.Error (err.ToString())
            | Result.Ok response ->
                use response = response
                if not response.IsSuccess then
                    return Result.Error $"HTTP {response.Status} {response.Reason.ToAsciiString()} for {url}"
                else
                    match! Body.readBytesAsync url Int64.MaxValue response.Body CancellationToken.None with
                    | Result.Error err -> return Result.Error (err.ToString())
                    | Result.Ok bytes -> return Result.Ok bytes
        }

    /// Instantiate WASM from URL (async, streams bytes)
    member this.InstantiateFromUrl(url: string) : Task<int * CompileResult> =
        task {
            let instanceId = nextInstanceId
            nextInstanceId <- nextInstanceId + 1

            try
                match! this.DownloadWasmAsync(url) with
                | Result.Error msg -> return (instanceId, Error msg)
                | Result.Ok wasmBytes ->
                    let result = this.CompileWasm(wasmBytes, instanceId)
                    match result with
                    | Success instance ->
                        instances.[instanceId] <- instance
                    | Error _ -> ()
                    return (instanceId, result)
            with ex ->
                return (instanceId, Error ex.Message)
        }

    /// Instantiate WASM from bytes (async compilation)
    member this.InstantiateFromBytes(wasmBytes: byte[]) : Task<int * CompileResult> =
        task {
            let instanceId = nextInstanceId
            nextInstanceId <- nextInstanceId + 1

            // Compile (could parallelize function bodies here)
            let result = this.CompileWasm(wasmBytes, instanceId)

            match result with
            | Success instance ->
                instances.[instanceId] <- instance
            | Error _ -> ()

            return (instanceId, result)
        }

    /// Get instance by ID
    member _.GetInstance(instanceId: int) : WasmInstance option =
        match instances.TryGetValue(instanceId) with
        | true, inst -> Some inst
        | false, _ -> None

    /// Grow memory, returns previous size in pages (-1 on failure)
    member _.MemoryGrow(instanceId: int, deltaPages: int) : int =
        match instances.TryGetValue(instanceId) with
        | true, inst ->
            let oldPages = inst.MemoryPages
            // TODO: Actually grow memory (commit more pages from reserved region)
            // For now, just fail
            -1
        | false, _ -> -1

    /// Get memory size in pages
    member _.MemorySize(instanceId: int) : int =
        match instances.TryGetValue(instanceId) with
        | true, inst -> inst.MemoryPages
        | false, _ -> 0

    /// Free instance
    member _.FreeInstance(instanceId: int) =
        match instances.TryGetValue(instanceId) with
        | true, inst ->
            inst.MemoryHandle.Free()
            instances.Remove(instanceId) |> ignore
        | false, _ -> ()

    /// Instantiate WASM from URL with external instance ID
    member this.InstantiateFromUrlWithId(instanceId: int, url: string) : Task<Result<nativeint * nativeint, string>> =
        task {
            try
                match! this.DownloadWasmAsync(url) with
                | Result.Error msg -> return Result.Error msg
                | Result.Ok wasmBytes ->
                    let result = this.CompileWasm(wasmBytes, instanceId)
                    match result with
                    | Success instance ->
                        instances.[instanceId] <- instance
                        let funcTablePtr =
                            if instance.FuncTable.Length > 0 then instance.FuncTable.[0]
                            else 0n
                        return Result.Ok (funcTablePtr, instance.MemoryPtr)
                    | Error msg ->
                        return Result.Error msg
            with ex ->
                return Result.Error ex.Message
        }

    /// Instantiate WASM from bytes with external instance ID
    member this.InstantiateFromBytesWithId(instanceId: int, wasmBytes: byte[]) : Task<Result<nativeint * nativeint, string>> =
        task {
            try
                let result = this.CompileWasm(wasmBytes, instanceId)

                match result with
                | Success instance ->
                    instances.[instanceId] <- instance
                    let funcTablePtr =
                        if instance.FuncTable.Length > 0 then instance.FuncTable.[0]
                        else 0n
                    return Ok (funcTablePtr, instance.MemoryPtr)
                | Error msg ->
                    return Result.Error msg
            with ex ->
                return Result.Error ex.Message
        }

    /// Create callback for URL-based instantiation (for NativeBridge integration)
    member this.CreateUrlCallback() : NativeBridge.WasmInstantiateCallback =
        fun (instanceId, url) -> this.InstantiateFromUrlWithId(instanceId, url)

    /// Create callback for inline instantiation (for NativeBridge integration)
    member this.CreateInlineCallback() : NativeBridge.WasmInstantiateInlineCallback =
        fun (instanceId, bytes) -> this.InstantiateFromBytesWithId(instanceId, bytes)

    interface IDisposable with
        member this.Dispose() =
            for kvp in instances do
                kvp.Value.MemoryHandle.Free()
            instances.Clear()
            (httpClient :> IDisposable).Dispose()
