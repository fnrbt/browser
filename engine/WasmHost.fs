/// WASM Host - manages WASM instance lifecycle
/// Handles streaming compilation and instance management
module Browser.WasmHost

open System
open System.Collections.Generic
open System.Net.Http
open System.Runtime.InteropServices
open System.Threading.Tasks
open Browser.SharedMemory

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
    let httpClient = new HttpClient()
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

            // Translate to IR
            let irProgram = WasmEngine.ToIR.translateModule wasmModule

            // Compile to native via proper pipeline: HL → ANF → CPS → Linearity → LowIR
            let anfProg = Js.IR.ANF.anfModule irProgram
            let cpsProg = Js.IR.CpsConvert.convertModule anfProg
            let linearProg = Js.IR.Linearity.linearizeProgram cpsProg
            let lowProg = Js.IR.LowerToLowIR.lowerProgram linearProg
            let code = Js.IR.LowCodeGen.compileProgramToBytes backend Js.IR.Types.BuiltinRegistry.empty lowProg
            let mainAddr = jit.WriteCode(code)

            // Build function table
            // For now, just main entry point
            // TODO: Build proper table with all exported functions
            let funcTable = [| mainAddr |]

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

    /// Instantiate WASM from URL (async, streams bytes)
    member this.InstantiateFromUrl(url: string) : Task<int * CompileResult> =
        task {
            let instanceId = nextInstanceId
            nextInstanceId <- nextInstanceId + 1

            try
                // Download WASM bytes
                let! response = httpClient.GetAsync(url)
                response.EnsureSuccessStatusCode() |> ignore
                let! wasmBytes = response.Content.ReadAsByteArrayAsync()

                // Compile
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
                let! response = httpClient.GetAsync(url)
                response.EnsureSuccessStatusCode() |> ignore
                let! wasmBytes = response.Content.ReadAsByteArrayAsync()

                let result = this.CompileWasm(wasmBytes, instanceId)

                match result with
                | Success instance ->
                    instances.[instanceId] <- instance
                    // Return func table pointer and memory pointer
                    let funcTablePtr =
                        if instance.FuncTable.Length > 0 then instance.FuncTable.[0]
                        else 0n
                    return Ok (funcTablePtr, instance.MemoryPtr)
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
            httpClient.Dispose()
