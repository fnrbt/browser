#nowarn "9"
#nowarn "51"
module App.EngineProcessSupervisor

open System
open System.Buffers.Binary
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.FSharp.NativeInterop
open App.EngineProcessTransport
open App.ShmRingTransport

[<Literal>]
let private LogLimit = 64 * 1024
let private validateTimeout name (timeout: TimeSpan) =
    if timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMilliseconds(float Int32.MaxValue) then
        invalidArg name "Timeout must be positive and at most Int32.MaxValue milliseconds"


// One tail shared by both redirected streams; neither stream can block the child.
type private LogTail() =
    let gate = obj()
    let bytes = Array.zeroCreate<byte> LogLimit
    let mutable position = 0
    let mutable count = 0
    let mutable truncated = false
    member _.Append(buffer: byte[], length: int) =
        lock gate (fun () ->
            for i = 0 to length - 1 do
                bytes[position] <- buffer[i]
                position <- (position + 1) % LogLimit
                if count < LogLimit then count <- count + 1 else truncated <- true)
    member _.Text =
        lock gate (fun () ->
            let result = Array.zeroCreate<byte> count
            let start = (position - count + LogLimit) % LogLimit
            let first = min count (LogLimit - start)
            Array.Copy(bytes, start, result, 0, first)
            Array.Copy(bytes, 0, result, first, count - first)
            (if truncated then "[output truncated]\n" else "") + Encoding.UTF8.GetString(result))

let private drain (stream: Stream) (tail: LogTail) =
    task {
        let buffer = Array.zeroCreate<byte> 4096
        try
            let mutable reading = true
            while reading do
                let! n = stream.ReadAsync(buffer, 0, buffer.Length)
                if n = 0 then reading <- false else tail.Append(buffer, n)
        with _ -> ()
    } :> Task

/// The document process's own stderr is normally kept in the bounded tail and
/// shown only on failure. When `WASM_TIER_TRACE=1`, three prefixes are also
/// forwarded to the parent's stderr: the supervised Wasm run has to prove to
/// the launching harness that the prepared artifact was used and on which tier.
/// The scanner is a fixed-size byte buffer: a line longer than the buffer is
/// discarded up to its LF, and the ordinary path (trace off) keeps the plain
/// bounded drain with no parsing.
let private forwardedPrefixes : byte[][] =
    [| Encoding.ASCII.GetBytes "[wasm-tier] "
       Encoding.ASCII.GetBytes "[wasm-page] "
       Encoding.ASCII.GetBytes "[wasm-compile] "
       Encoding.ASCII.GetBytes "[engine-vm] consuming prepared "
       Encoding.ASCII.GetBytes "[wasm-cold] "
       Encoding.ASCII.GetBytes "[compile-baseline-v4] "
       Encoding.ASCII.GetBytes "[cps-precfg] "
       Encoding.ASCII.GetBytes "[cps-opt] "
       Encoding.ASCII.GetBytes "[lowir-opt] "
       Encoding.ASCII.GetBytes "[js-iv] "
       Encoding.ASCII.GetBytes "[tier-error] "
       Encoding.ASCII.GetBytes "[tier-enter] "
       Encoding.ASCII.GetBytes "[tier-up] "
       Encoding.ASCII.GetBytes "[tier-skip] " |]

[<Literal>]
let private ForwardedLineLimit = 2048

// WASM_PAGE_TRACE=3 forwards every line of the worker (diagnosing a worker crash).
let private forwardAll = Environment.GetEnvironmentVariable "WASM_PAGE_TRACE" = "3"

let private matchesForwardedPrefix (line: byte[]) (length: int) =
    forwardAll ||
    forwardedPrefixes
    |> Array.exists (fun prefix ->
        length >= prefix.Length
        && (let mutable same = true
            let mutable i = 0
            while same && i < prefix.Length do
                if line.[i] <> prefix.[i] then same <- false
                i <- i + 1
            same))

let private drainForwarded (stream: Stream) (tail: LogTail) =
    task {
        let chunk = Array.zeroCreate<byte> 4096
        let line = Array.zeroCreate<byte> ForwardedLineLimit
        let mutable lineLength = 0
        // A line that does not fit is dropped until its LF: no growing buffer.
        let mutable overflow = false
        let forward () =
            let length = if lineLength > 0 && line.[lineLength - 1] = 13uy then lineLength - 1 else lineLength
            if not overflow && length > 0 && matchesForwardedPrefix line length then
                eprintfn "%s" (Encoding.UTF8.GetString(line, 0, length))
            lineLength <- 0
            overflow <- false
        try
            let mutable reading = true
            while reading do
                let! n = stream.ReadAsync(chunk, 0, chunk.Length)
                if n = 0 then reading <- false
                else
                    tail.Append(chunk, n)
                    for i = 0 to n - 1 do
                        let value = chunk.[i]
                        if value = 10uy then forward ()
                        elif not overflow then
                            if lineLength < line.Length then
                                line.[lineLength] <- value
                                lineLength <- lineLength + 1
                            else overflow <- true
            forward ()
        with _ -> ()
    } :> Task

let private boundedMessage (ex: exn) =
    let text = ex.ToString()
    // UTF-8 can use up to four bytes per UTF-16 code unit. Keep diagnostics small.
    let text = if text.Length > 4096 then text.Substring(0, 4096) else text
    Encoding.UTF8.GetBytes(text)

let private terminate (process: Process) =
    try
        if not process.HasExited then process.Kill(true)
    with _ -> ()

// Linux PR_SET_PDEATHSIG delivers SIGKILL when the spawning *thread* exits, not
// when the parent process exits. Starting workers on a ThreadPool thread causes
// the kernel to SIGKILL live workers whenever .NET retires an idle pool thread.
let private spawnQueue = new BlockingCollection<Process * TaskCompletionSource<bool>>()
let private spawnerThread =
    let t = Thread(ThreadStart(fun () ->
        for proc, tcs in spawnQueue.GetConsumingEnumerable() do
            try tcs.TrySetResult(proc.Start()) |> ignore
            with ex -> tcs.TrySetException(ex) |> ignore),
        IsBackground = true, Name = "engine-worker-spawner")
    t.Start()
    t

let private startOnPermanentThread (proc: Process) : bool =
    let tcs = TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
    spawnQueue.Add((proc, tcs))
    tcs.Task.GetAwaiter().GetResult()

let private reap (process: Process) =
    task {
        try
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2.0))
            do! process.WaitForExitAsync(timeout.Token)
        with _ -> ()
    }

/// Ephemeral host preparation. A page can supply neither a native-image path
/// nor its digest. The compiler creates a new file in a private directory,
/// and sends the hash of the stream it wrote over its own stdout pipe.
module ColdWasm =
    type Prepared(directory: DirectoryInfo, path: string, digest: string) =
        member _.Descriptor = path, digest
        interface IDisposable with member _.Dispose() = directory.Delete(true)

    /// Compile the module at `sourcePath` into a new file; returns the hex SHA-256 of what was written.
    let private writeUnits (sourcePath: string) (outputPath: string) =
        use input = File.OpenRead(sourcePath)
        if input.Length > int64 WasmEngine.Validation.MaxModuleBytes then invalidOp "Oversized Wasm source"
        let source = Array.zeroCreate<byte> (int input.Length)
        input.ReadExactly(source)
        if input.ReadByte() <> -1 then invalidOp "Wasm input changed while reading"
        use file = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
        use sha = Security.Cryptography.SHA256.Create()
        use stream = new Security.Cryptography.CryptoStream(file, sha, Security.Cryptography.CryptoStreamMode.Write)
        WasmEngine.Compile.writeColdModule source stream
        stream.FlushFinalBlock()
        Convert.ToHexString(sha.Hash)

    let compile (sourcePath: string) (outputPath: string) =
        let reply = Console.Out
        Console.SetOut(Console.Error)
        reply.WriteLine(writeUnits sourcePath outputPath)

    let private preparedLine path =
        eprintfn "[engine-vm] prepared checked Wasm artifact tier=%s bytes=%d"
            (match Environment.GetEnvironmentVariable "WASM_TIER" with
             | "baseline" -> "baseline"
             | _ -> "cps")
            (FileInfo(path).Length)

    /// Development measurement (`--vm-inproc-wasm`): the compile `prepare` runs in
    /// its bounded job, here in this process with this process's own runtime settings
    /// (the browser's runtimeconfig, no environment from a parent), as a browser
    /// that compiled the module itself would. WASM_INPROC_REPEAT=n compiles it n
    /// times in a row (a warm compile after the first).
    let prepareInProcess (sourcePath: string) =
        let dir = Directory.CreateTempSubdirectory("browser-checked-wasm-")
        try
            let path = Path.Combine(dir.FullName, "units")
            let repeat =
                match Int32.TryParse(Environment.GetEnvironmentVariable "WASM_INPROC_REPEAT") with
                | true, n when n >= 1 -> n
                | _ -> 1
            eprintfn "[engine-vm] preparing checked Wasm in this process (server_gc=%b repeat=%d)" Runtime.GCSettings.IsServerGC repeat
            let mutable digest = null
            for i = 1 to repeat do
                if File.Exists path then File.Delete path
                let mutable failure = null
                // A compile thread has the stack of a JIT execution thread, as the compile workers do.
                let thread = Thread((fun () ->
                    try digest <- writeUnits sourcePath path
                    with ex -> failure <- Runtime.ExceptionServices.ExceptionDispatchInfo.Capture ex), 256 * 1024 * 1024)
                thread.Start()
                thread.Join()
                if not (isNull failure) then failure.Throw()
            preparedLine path
            new Prepared(dir, path, digest)
        with _ ->
            dir.Delete(true)
            reraise()

    let prepare (sourcePath: string) =
        // The packaged launcher reuses the caller's admitted cgroup or acquires
        // a machine-wide 4 GiB slot. The owner PID and deadline cover admission
        // and compilation, even if this browser is killed.
        let dir = Directory.CreateTempSubdirectory("browser-checked-wasm-")
        try
            let path = Path.Combine(dir.FullName, "units")
            let info = ProcessStartInfo("bash", UseShellExecute = false, RedirectStandardOutput = true)
            let seconds = 720
            let app = Assembly.GetExecutingAssembly().Location
            for arg in [ Path.Combine(Path.GetDirectoryName(app), "tools", "heavy.sh"); "--owned"
                         string Environment.ProcessId; string seconds; "-m"; "4"; "--"; "env"
                         "DOTNET_gcServer=1"; sprintf "DOTNET_GCHeapCount=%x" (WasmEngine.Compile.compileWorkerCount true)
                         "DOTNET_TieredCompilation=0"; "dotnet"; app
                         "--engine-compile-cold-wasm"; Path.GetFullPath(sourcePath); path ] do
                info.ArgumentList.Add(arg)
            eprintfn "[engine-vm] preparing checked Wasm in bounded compiler job"
            use child = Process.Start(info)
            try
                // Bound the *whole* reply, not just WaitForExit. A launcher
                // failure or an inherited pipe must not block a read forever.
                use deadline = new CancellationTokenSource(TimeSpan.FromSeconds(float (seconds + 5)))
                let reply = Array.zeroCreate<byte> 66 // 64 hex digits, LF, then EOF
                let n =
                    child.StandardOutput.BaseStream.ReadAtLeastAsync(reply.AsMemory(), reply.Length, false, deadline.Token)
                        .AsTask().GetAwaiter().GetResult()
                if n = reply.Length then invalidOp "Oversized cold Wasm compiler reply"
                child.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult()
                if child.ExitCode <> 0 then failwithf "Cold Wasm admission or compile failed: exit %d" child.ExitCode
                let digest = Encoding.ASCII.GetString(reply, 0, 64)
                if n <> 65 || reply[64] <> 10uy || not (Seq.forall Uri.IsHexDigit digest) then
                    invalidOp "Invalid cold Wasm compiler reply"
                preparedLine path
                new Prepared(dir, path, digest)
            finally
                terminate child
                reap(child).GetAwaiter().GetResult()
        with _ ->
            dir.Delete(true)
            reraise()

/// Parent-side timestamps of the last completed call (App.EngineAttribution); calls are serial.
[<Struct>]
type CallTiming =
    { SendStart: int64; SendEnd: int64; Received: int64; Resumed: int64; RequestBytes: int; ResponseBytes: int }

[<AllowNullLiteral>]
type private OutgoingFdBox() =
    member val Fds: int[] = [||] with get, set

let private outgoingFdBox = AsyncLocal<OutgoingFdBox>()

/// True when executing inside a remote NativeRequest dispatch from an isolated document worker.
let isRemoteNativeCall () = not (isNull outgoingFdBox.Value)

/// Attach file descriptors to be transferred via SCM_RIGHTS on the current NativeResponse.
let attachOutgoingFds (fds: int[]) =
    let box = outgoingFdBox.Value
    if isNull box then invalidOp "No active remote native call context"
    for fd in box.Fds do
        Js.Asm.LinuxIpc.closeFd fd
    box.Fds <- if isNull fds then [||] else fds

let private cgroupMemoryLimitBytes () : int64 option =
    if not (OperatingSystem.IsLinux()) then None
    else
        let readLimit path =
            try
                if File.Exists path then
                    let text = File.ReadAllText(path).Trim()
                    if text = "max" || String.IsNullOrEmpty text then None
                    else
                        match Int64.TryParse(text, Globalization.NumberStyles.Integer, Globalization.CultureInfo.InvariantCulture) with
                        | true, bytes when bytes > 0L && bytes < (1L <<< 50) -> Some bytes
                        | _ -> None
                else None
            with _ -> None
        match readLimit "/sys/fs/cgroup/memory.max" with
        | Some _ as limit -> limit
        | None -> readLimit "/sys/fs/cgroup/memory/memory.limit_in_bytes"

let private constrainedMemory =
    match cgroupMemoryLimitBytes () with
    | Some bytes -> bytes < 2L * 1024L * 1024L * 1024L
    | None -> false

let mutable private activeDocWorkers = 0
let mutable private activeDedicatedWorkers = 0

let private hasActiveWorkers () =
    Volatile.Read(&activeDocWorkers) > 0 || Volatile.Read(&activeDedicatedWorkers) > 0

let isConstrainedMemory () = constrainedMemory
let beginDedicatedWorker () = Interlocked.Increment(&activeDedicatedWorkers) |> ignore
let endDedicatedWorker () = Interlocked.Decrement(&activeDedicatedWorkers) |> ignore

let private writeShmMessage (ch: ShmRingChannel) (kind: MessageKind) (requestId: int64) (payload: byte[]) (fds: int[]) =
    let prefix = NativePtr.stackalloc<byte> 8
    let prefixSpan = Span<byte>((NativePtr.toNativeInt prefix).ToPointer(), 8)
    BinaryPrimitives.WriteInt64LittleEndian(prefixSpan, requestId)
    let ok =
        ch.WriteVectored(
            byte kind,
            ReadOnlySpan<byte>((NativePtr.toNativeInt prefix).ToPointer(), 8),
            ReadOnlySpan<byte>(payload),
            ReadOnlySpan<byte>.Empty,
            fds,
            -1)
    if not ok then raise (EndOfStreamException("Worker shm ring closed"))

let private readShmMessage (ch: ShmRingChannel) : Message option =
    ch.ReadScoped(-1, ScopedReadHandler(fun kindByte span fds ->
        if not (isNull fds) then
            for fd in fds do Js.Asm.LinuxIpc.closeFd fd
        if span.Length < 8 then raise (InvalidDataException("Truncated worker shm ring header"))
        let k = int kindByte
        if k < 1 || k > 5 then raise (InvalidDataException("Invalid worker shm ring message kind"))
        let requestId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(0, 8))
        if requestId <= 0L then raise (InvalidDataException("Invalid worker shm ring request ID"))
        let body = span.Slice(8)
        let payload = if body.Length = 0 then [||] else body.ToArray()
        { Kind = enum<MessageKind> k; RequestId = requestId; Payload = payload }))

type Worker private (process: Process, connection: Connection, shmChannel: ShmRingChannel option, nativeHandler: byte[] -> CancellationToken -> Task<byte[]>, operationTimeout: TimeSpan, tail: LogTail, stdoutDrain: Task, stderrDrain: Task, sharedCanvas: SharedCanvasShm option, trackActiveDoc: bool) =
    let processId = process.Id
    let gate = obj()
    let lifetime = new CancellationTokenSource()
    let completion = TaskCompletionSource<Result<unit, string>>(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable terminal = false
    let mutable closing = false
    let mutable busy = false
    let mutable nextId = 2L
    let mutable lastNativeId = 0L
    let mutable activeNative = 0
    let mutable pending: (int64 * TaskCompletionSource<Message>) option = None
    let mutable lastReceived = 0L
    let mutable lastCall = Unchecked.defaultof<CallTiming>

    let sendTransport (kind: MessageKind) (requestId: int64) (payload: byte[]) (fds: int[]) =
        match shmChannel with
        | Some ch -> writeShmMessage ch kind requestId payload fds
        | None ->
            let msg = { Kind = kind; RequestId = requestId; Payload = payload }
            if isNull fds || fds.Length = 0 then connection.Send(msg)
            else connection.SendWithFds(msg, fds)

    let recvTransport () : Message option =
        match shmChannel with
        | Some ch -> readShmMessage ch
        | None -> connection.Receive()

    let finish (result: Result<unit, string>) =
        let won, waiter =
            lock gate (fun () ->
                if terminal then false, None
                else
                    terminal <- true
                    let waiter = pending
                    pending <- None
                    true, waiter)
        if won then
            let reason = match result with Ok () -> "Worker closed" | Error message -> message
            match waiter with
            | Some (_, promise) -> promise.TrySetException(IOException(reason)) |> ignore
            | None -> ()
            try
                lifetime.CancelAsync().ContinueWith(Action<Task>(fun t -> if t.IsFaulted then t.Exception |> ignore)) |> ignore
            with _ -> ()
            match result with
            | Error msg when msg.Contains("Worker pipe closed") ->
                try process.WaitForExit(500) |> ignore with _ -> ()
            | _ -> ()
            terminate process
            shmChannel |> Option.iter (fun ch -> try ch.Close() with _ -> ())
            try (connection :> IDisposable).Dispose() with _ -> ()
            let cleanup = task {
                do! reap process
                try process.StandardOutput.BaseStream.Dispose() with _ -> ()
                try process.StandardError.BaseStream.Dispose() with _ -> ()
                try do! Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(TimeSpan.FromSeconds(1.0)) with _ -> ()
                match result with
                | Error msg when msg.Contains("Worker pipe closed") ->
                    let code = try if process.HasExited then sprintf "exit=%d" process.ExitCode else "running" with _ -> "unknown"
                    let diag = tail.Text
                    let excerpt = if diag.Length > 2000 then diag.Substring(diag.Length - 2000) else diag
                    if not (String.IsNullOrWhiteSpace excerpt) then
                        eprintfn "[engine-vm] worker terminated (%s); tail:\n%s" code excerpt
                | _ -> ()
                try process.Dispose() with _ -> ()
                sharedCanvas |> Option.iter (fun shm -> (shm :> IDisposable).Dispose())
                if trackActiveDoc then Interlocked.Decrement(&activeDocWorkers) |> ignore
                completion.TrySetResult(result) |> ignore
            }
            cleanup |> ignore

    let fail (ex: exn) = finish (Error ex.Message)

    let sendNative (message: Message) =
        let work = task {
            let box = OutgoingFdBox()
            try
                try
                    outgoingFdBox.Value <- box
                    let handlerStart = App.EngineAttribution.now ()
                    let! kind, payload = task {
                        try
                            let! payload = nativeHandler message.Payload lifetime.Token
                            App.EngineAttribution.parent.Interval("detail.native-parent.handler", handlerStart, App.EngineAttribution.now ())
                            if isNull payload then invalidOp "Native handler returned a null payload"
                            if payload.Length > MaxPayloadBytes then invalidOp "Native handler response exceeds transport limit"
                            return MessageKind.NativeResponse, payload
                        with ex ->
                            return MessageKind.Failure, boundedMessage ex
                    }
                    if not lifetime.IsCancellationRequested then
                        let fds = if kind = MessageKind.NativeResponse then box.Fds else [||]
                        sendTransport kind message.RequestId payload fds
                with ex ->
                    if not lifetime.IsCancellationRequested then fail ex
            finally
                outgoingFdBox.Value <- null
                for fd in box.Fds do
                    Js.Asm.LinuxIpc.closeFd fd
                box.Fds <- [||]
                lock gate (fun () -> activeNative <- activeNative - 1)
        }
        work :> Task

    // Keep the bootstrap AF_UNIX connection open as an EOF sentinel when SHM ring is active.
    let watchEof () =
        try
            while not lifetime.IsCancellationRequested do
                match connection.Receive() with
                | None -> raise (EndOfStreamException("Worker pipe closed"))
                | Some _ -> ()
        with ex ->
            if not lifetime.IsCancellationRequested then
                shmChannel |> Option.iter (fun ch -> try ch.Close() with _ -> ())
                fail ex

    // A thread of its own, blocking on the ring/pipe: a response completes the caller's promise on
    // this thread (the caller's continuation runs here up to its next wait), with no hop through
    // the socket engine or the pool.
    let receiveLoop () =
        try
            let mutable running = true
            while running do
                match recvTransport () with
                | None -> raise (EndOfStreamException("Worker pipe closed"))
                | Some message ->
                    let received = App.EngineAttribution.now ()
                    match message.Kind with
                    | MessageKind.Response | MessageKind.Failure ->
                        lastReceived <- received
                        let promise, stop =
                            lock gate (fun () ->
                                match pending with
                                | Some (id, promise) when id = message.RequestId ->
                                    pending <- None
                                    promise, closing
                                | _ -> raise (InvalidDataException("Unexpected worker response ID")))
                        if stop then running <- false
                        promise.TrySetResult(message) |> ignore
                    | MessageKind.NativeRequest ->
                        lock gate (fun () ->
                            if message.RequestId <= lastNativeId then
                                raise (InvalidDataException("Duplicate or out-of-order native request ID"))
                            if activeNative >= 16 then
                                raise (InvalidDataException("Too many concurrent native requests"))
                            lastNativeId <- message.RequestId
                            activeNative <- activeNative + 1)
                        // Run user code away from the receive loop, including its synchronous prefix.
                        Task.Run(Func<Task>(fun () ->
                            App.EngineAttribution.parent.Interval("detail.native-parent.dispatch", received, App.EngineAttribution.now ())
                            sendNative message)) |> ignore
                    | _ -> raise (InvalidDataException("Unexpected worker message kind"))
        with ex ->
            if not lifetime.IsCancellationRequested then fail ex

    let call (payload: byte[]) (fds: int[]) (token: CancellationToken) (isClose: bool) (timeout: TimeSpan) =
        task {
            if isNull payload then nullArg "payload"
            if payload.Length > MaxPayloadBytes then invalidArg "payload" "Payload exceeds transport limit"
            token.ThrowIfCancellationRequested()
            use deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token)
            deadline.CancelAfter(timeout)
            let id, promise =
                lock gate (fun () ->
                    if terminal || (closing && not isClose) then invalidOp "Worker is closed"
                    if busy then invalidOp "Concurrent document calls are not allowed"
                    if nextId = Int64.MaxValue then invalidOp "Worker request IDs exhausted"
                    let id = nextId
                    nextId <- nextId + 1L
                    let promise = TaskCompletionSource<Message>()
                    promise.Task.ContinueWith(Action<Task<Message>>(fun t -> if t.IsFaulted then t.Exception |> ignore)) |> ignore
                    pending <- Some (id, promise)
                    busy <- true
                    id, promise)
            try
                try
                    // Kill from the deadline callback itself: Send can still be
                    // blocked in the pipe, before the caller awaits the promise.
                    use _expiry = deadline.Token.Register(fun () ->
                        if promise.TrySetException(OperationCanceledException(deadline.Token)) then
                            terminate process)
                    let sendStart = App.EngineAttribution.now ()
                    sendTransport MessageKind.Request id payload fds
                    let sendEnd = App.EngineAttribution.now ()
                    let! response = promise.Task
                    lastCall <- { SendStart = sendStart; SendEnd = sendEnd; Received = lastReceived
                                  Resumed = App.EngineAttribution.now ()
                                  RequestBytes = payload.Length; ResponseBytes = response.Payload.Length }
                    match response.Kind with
                    | MessageKind.Response -> return response.Payload
                    | _ -> return raise (IOException("Worker request failed: " + Encoding.UTF8.GetString(response.Payload)))
                with ex ->
                    fail ex
                    return raise ex
            finally
                lock gate (fun () -> busy <- false)
        }

    do
        let receiver = Thread(ThreadStart(receiveLoop), IsBackground = true, Name = "engine-worker-receive")
        receiver.Start()
        if shmChannel.IsSome then
            let watcher = Thread(ThreadStart(watchEof), IsBackground = true, Name = "engine-worker-eof-watch")
            watcher.Start()

    member _.CallAsync(payload: byte[], cancellationToken: CancellationToken) : Task<byte[]> =
        call payload [||] cancellationToken false operationTimeout

    member _.CallWithFdsAsync(payload: byte[], fds: int[], cancellationToken: CancellationToken) : Task<byte[]> =
        call payload fds cancellationToken false operationTimeout

    member _.CloseAsync(closePayload: byte[], timeout: TimeSpan) : Task<byte[] option> =
        task {
            if isNull closePayload then nullArg "closePayload"
            if closePayload.Length > MaxPayloadBytes then invalidArg "closePayload" "Payload exceeds transport limit"
            validateTimeout "timeout" timeout
            let elapsed = Stopwatch.StartNew()
            let remaining () = max TimeSpan.Zero (timeout - elapsed.Elapsed)
            let mutable responsePayload = None
            let attempt, terminateNow =
                lock gate (fun () ->
                    if terminal || closing then false, false
                    else
                        closing <- true
                        not busy, busy)
            if attempt then
                try
                    let! payload = call closePayload [||] CancellationToken.None true (remaining ())
                    responsePayload <- Some payload
                    finish (Ok ())
                with ex ->
                    fail ex
            elif terminateNow then
                finish (Ok ())
            try
                do! completion.Task.WaitAsync(remaining ()) :> Task
            with :? TimeoutException ->
                finish (Ok ())
                // Reaping and draining have their own fixed bound (2 s + 1 s);
                // allow one additional second for scheduling, beyond the close deadline.
                try
                    do! completion.Task.WaitAsync(TimeSpan.FromSeconds(4.0)) :> Task
                with :? TimeoutException -> ()
            return responsePayload
        }

    member _.LastCall = lastCall
    member _.Completion : Task<Result<unit, string>> = completion.Task
    member _.Diagnostics = tail.Text
    member _.ProcessId = processId
    member _.SharedCanvas = sharedCanvas

    interface IDisposable with
        member _.Dispose() = finish (Ok ())

    static member StartAsync(nativeHandler: byte[] -> CancellationToken -> Task<byte[]>, startupTimeout: TimeSpan, operationTimeout: TimeSpan) : Task<Worker> =
        Worker.StartCore(nativeHandler, startupTimeout, operationTimeout, false, false, CancellationToken.None)

    static member internal StartSpareAsync(nativeHandler: byte[] -> CancellationToken -> Task<byte[]>, startupTimeout: TimeSpan, operationTimeout: TimeSpan, ?token: CancellationToken) : Task<Worker> =
        Worker.StartCore(nativeHandler, startupTimeout, operationTimeout, false, true, defaultArg token CancellationToken.None)

    /// A dedicated script has no canvas and can only publish events to its owner.
    static member StartScriptAsync(publish: byte[] -> CancellationToken -> Task<byte[]>, token: CancellationToken) =
        Worker.StartCore(publish, TimeSpan.FromSeconds(30.), TimeSpan.FromSeconds(60.), true, false, token)

    static member private StartCore(nativeHandler: byte[] -> CancellationToken -> Task<byte[]>, startupTimeout: TimeSpan,
                                    operationTimeout: TimeSpan, script: bool, isSpare: bool, token: CancellationToken) : Task<Worker> =
        task {
            if isNull (box nativeHandler) then nullArg "nativeHandler"
            validateTimeout "startupTimeout" startupTimeout
            // BROWSER_WORKER_TIMEOUT_S / BROWSER_DOCUMENT_TIMEOUT_S overrides a worker operation's timeout.
            let timeoutEnv =
                if script then
                    match Environment.GetEnvironmentVariable "BROWSER_WORKER_TIMEOUT_S" with
                    | null | "" -> Environment.GetEnvironmentVariable "BROWSER_DOCUMENT_TIMEOUT_S"
                    | v -> v
                else
                    Environment.GetEnvironmentVariable "BROWSER_DOCUMENT_TIMEOUT_S"
            let operationTimeout =
                match timeoutEnv with
                | null | "" -> operationTimeout
                | text ->
                    match Double.TryParse(text, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
                    | true, seconds when seconds > 0.0 -> TimeSpan.FromSeconds seconds
                    | _ -> operationTimeout
            validateTimeout "operationTimeout" operationTimeout
            let trackActiveDoc = not script && not isSpare
            if trackActiveDoc then Interlocked.Increment(&activeDocWorkers) |> ignore
            let session = Guid.NewGuid()
            token.ThrowIfCancellationRequested()
            // Lazy memfd SharedCanvasShm: zero /dev/shm file, fd, or mmap on non-canvas workers.
            // Broker op 12 allocates and transfers it via SCM_RIGHTS on demand.
            let sharedCanvas : SharedCanvasShm option = None
            let useShmRing =
                not script
                && OperatingSystem.IsLinux()
                && Environment.GetEnvironmentVariable("BROWSER_ENGINE_SHM_RING") <> "0"
            let mutable shmChannel : ShmRingChannel option = None
            let mutable peerMemfd = -1
            let mutable peerSock = -1
            let closePeerFds () =
                let m = Interlocked.Exchange(&peerMemfd, -1)
                if m >= 0 then try Js.Asm.LinuxIpc.closeFd m with _ -> ()
                let s = Interlocked.Exchange(&peerSock, -1)
                if s >= 0 then try Js.Asm.LinuxIpc.closeFd s with _ -> ()
            if useShmRing then
                try
                    let ch, pm, ps = ShmRingChannel.CreatePair()
                    shmChannel <- Some ch
                    peerMemfd <- pm
                    peerSock <- ps
                with _ ->
                    shmChannel <- None
                    closePeerFds ()
            let server = EngineProcessTransport.createServer ()
            let mutable process: Process = null
            let mutable connection: Connection option = None
            let mutable stdoutDrain: Task = Task.CompletedTask
            let mutable stderrDrain: Task = Task.CompletedTask
            let tail = LogTail()
            try
                let assemblyPath = Assembly.GetExecutingAssembly().Location
                let isNativeElfApphost (path: string) =
                    if String.IsNullOrEmpty path || not (File.Exists path) then false
                    else
                        try
                            use fs = File.OpenRead path
                            let magic = Array.zeroCreate<byte> 4
                            fs.Read(magic, 0, 4) = 4
                            && magic.[0] = 0x7Fuy && magic.[1] = 0x45uy && magic.[2] = 0x4Cuy && magic.[3] = 0x46uy
                        with _ -> false
                let apphostPath =
                    if OperatingSystem.IsLinux() then Path.ChangeExtension(assemblyPath, null)
                    else ""
                let runtimeRoot =
                    match Environment.GetEnvironmentVariable "DOTNET_ROOT" with
                    | v when not (String.IsNullOrEmpty v) && Directory.Exists v -> v
                    | _ ->
                        let coreDir = Path.GetDirectoryName(typeof<obj>.Assembly.Location)
                        if String.IsNullOrEmpty coreDir then ""
                        else
                            let d1 = Path.GetDirectoryName coreDir
                            let d2 = if String.IsNullOrEmpty d1 then "" else Path.GetDirectoryName d1
                            let d3 = if String.IsNullOrEmpty d2 then "" else Path.GetDirectoryName d2
                            if not (String.IsNullOrEmpty d3) && File.Exists(Path.Combine(d3, "dotnet")) then d3 else ""
                let info =
                    if isNativeElfApphost apphostPath && not (String.IsNullOrEmpty runtimeRoot) then
                        let psi = ProcessStartInfo(apphostPath)
                        psi.Environment.["DOTNET_ROOT"] <- runtimeRoot
                        psi
                    else
                        let psi = ProcessStartInfo("dotnet")
                        psi.ArgumentList.Add(assemblyPath)
                        psi
                info.UseShellExecute <- false
                info.RedirectStandardOutput <- true
                info.RedirectStandardError <- true
                info.CreateNoWindow <- true
                info.ArgumentList.Add(if script then "--engine-script-worker" else "--engine-document-worker")
                if Environment.GetEnvironmentVariable "BROWSER_WORKER_DIAGNOSTICS" <> "1" then
                    info.Environment.["DOTNET_EnableDiagnostics"] <- "0"
                info.Environment.["DOTNET_TieredCompilationQuickJit"] <- "1"
                if not script then
                    info.Environment.["JS_SNAPSHOT_READONLY"] <- "1"
                if shmChannel.IsSome then
                    info.Environment.["BROWSER_ENGINE_SHM_RING_ACTIVE"] <- "1"
                let verifiedKey = Environment.GetEnvironmentVariable "JS_SNAPSHOT_VERIFIED_KEY"
                if not (String.IsNullOrEmpty verifiedKey) then
                    info.Environment.["JS_SNAPSHOT_VERIFIED_KEY"] <- verifiedKey
                info.Environment.["DOTNET_gcServer"] <- "0"
                if script then
                    let gcLimit =
                        match Environment.GetEnvironmentVariable "BROWSER_WORKER_GC_LIMIT" with
                        | null | "" -> if constrainedMemory then "18000000" else "60000000"
                        | v -> v
                    info.Environment.["DOTNET_GCHeapHardLimit"] <- gcLimit
                info.ArgumentList.Add(server.Endpoint)
                info.ArgumentList.Add(session.ToString())
                process <- new Process(StartInfo = info)
                App.EngineAttribution.StartLog.mark "parent" "worker-spawn"
                if not (startOnPermanentThread process) then invalidOp "Could not start engine worker"
                use _cancel = token.Register(fun () -> terminate process; server.Dispose())
                App.EngineAttribution.StartLog.mark "parent" "worker-spawned"
                stdoutDrain <- drain process.StandardOutput.BaseStream tail
                // Trace mode parses lines for the forwarded witnesses;
                // every other run keeps the plain bounded byte drain.
                stderrDrain <-
                    if Environment.GetEnvironmentVariable "WASM_TIER_TRACE" = "1"
                       || Environment.GetEnvironmentVariable "JS_TIER_TRACE" = "1"
                       || not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable "WASM_PAGE_TRACE")) then
                        drainForwarded process.StandardError.BaseStream tail
                    else drain process.StandardError.BaseStream tail
                // Blocking accept, optional RingInit fd handoff, and readiness read on a pool thread;
                // past the deadline the server is disposed, which ends them.
                let accepted = Task.Run(fun () ->
                    let transport = server.AcceptConnection(session)
                    if shmChannel.IsSome then
                        try
                            if peerMemfd >= 0 && peerSock >= 0 then
                                transport.SendWithFds({ Kind = MessageKind.RingInit; RequestId = 1L; Payload = [||] }, [| peerMemfd; peerSock |])
                        finally
                            closePeerFds ()
                    transport, transport.Receive())
                accepted.ContinueWith(Action<Task<Connection * Message option>>(fun t ->
                    if t.IsFaulted then t.Exception |> ignore), TaskScheduler.Default) |> ignore
                let! transport, ready = task {
                    try return! accepted.WaitAsync(startupTimeout)
                    with :? TimeoutException as ex ->
                        server.Dispose()
                        return raise ex
                }
                connection <- Some transport
                App.EngineAttribution.StartLog.mark "parent" "worker-ready"
                match ready with
                | Some message when message.Kind = MessageKind.Response && message.RequestId = 1L && message.Payload.Length = 1 && message.Payload.[0] = 1uy && shmChannel.IsSome ->
                    return new Worker(process, transport, shmChannel, nativeHandler, operationTimeout, tail, stdoutDrain, stderrDrain, sharedCanvas, trackActiveDoc)
                | Some message when message.Kind = MessageKind.Response && message.RequestId = 1L && message.Payload.Length = 0 ->
                    shmChannel |> Option.iter (fun ch -> try ch.Close() with _ -> ())
                    shmChannel <- None
                    return new Worker(process, transport, None, nativeHandler, operationTimeout, tail, stdoutDrain, stderrDrain, sharedCanvas, trackActiveDoc)
                | _ -> return raise (InvalidDataException("Invalid engine worker readiness message"))
            with ex ->
                if trackActiveDoc then Interlocked.Decrement(&activeDocWorkers) |> ignore
                closePeerFds ()
                shmChannel |> Option.iter (fun ch -> try ch.Close() with _ -> ())
                sharedCanvas |> Option.iter (fun shm -> (shm :> IDisposable).Dispose())
                match connection with
                | Some transport -> try (transport :> IDisposable).Dispose() with _ -> ()
                | None -> server.Dispose()
                if not (isNull process) then
                    terminate process
                    do! reap process
                    try process.StandardOutput.BaseStream.Dispose() with _ -> ()
                    try process.StandardError.BaseStream.Dispose() with _ -> ()
                    try do! Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(TimeSpan.FromSeconds(1.0)) with _ -> ()
                    process.Dispose()
                return raise ex
        }

/// The native handler of a worker started before its document exists (Spare): requests are
/// refused until a session attaches its broker. A worker makes none before its open request.
type NativeForward() =
    let mutable target: (byte[] -> CancellationToken -> Task<byte[]>) option = None
    member _.Attach(handler: byte[] -> CancellationToken -> Task<byte[]>) = Volatile.Write(&target, Some handler)
    member _.Handle (payload: byte[]) (token: CancellationToken) : Task<byte[]> =
        match Volatile.Read(&target) with
        | Some handler -> handler payload token
        | None -> Task.FromException<byte[]>(InvalidOperationException("No document is attached to this worker"))

type SpareWorker =
    { Started: Task<Worker>
      Forward: NativeForward
      Launched: int64
      Cancel: CancellationTokenSource
      EnvFingerprint: string
      VerifiedKey: string }

/// Pre-warmed pool of 1-2 `--engine-script-worker` processes (DOTNET_gcServer=0,
/// DOTNET_GCHeapHardLimit=18000000) so `new Worker(...)` skips cold CLR + snapshot startup.
module ScriptSpare =
    let private targetCount () =
        if not constrainedMemory then 2
        elif hasActiveWorkers () then 0
        else 1
    let private gate = obj()
    let mutable private wanted = false
    let mutable private hooked = false
    let private slots = Queue<SpareWorker>()

    let private discard (spare: SpareWorker) =
        try spare.Cancel.Cancel() with _ -> ()
        spare.Started.ContinueWith(Action<Task<Worker>>(fun started ->
            if started.IsCompletedSuccessfully then (started.Result :> IDisposable).Dispose()
            elif started.IsFaulted then started.Exception |> ignore
            try spare.Cancel.Dispose() with _ -> ()), TaskScheduler.Default) |> ignore

    let private launch () =
        let forward = NativeForward()
        let launched = App.EngineAttribution.now ()
        let cts = new CancellationTokenSource()
        let started =
            try Worker.StartScriptAsync(forward.Handle, cts.Token)
            with ex -> Task.FromException<Worker>(ex)
        started.ContinueWith(Action<Task<Worker>>(fun t -> if t.IsFaulted then t.Exception |> ignore), TaskScheduler.Default) |> ignore
        slots.Enqueue({ Started = started; Forward = forward; Launched = launched; Cancel = cts; EnvFingerprint = ""; VerifiedKey = "" })

    let private fill () =
        let limit = targetCount ()
        while wanted && slots.Count < limit do
            launch ()

    let private removeAll () =
        let drained =
            lock gate (fun () ->
                wanted <- false
                let arr = slots.ToArray()
                slots.Clear()
                arr)
        for spare in drained do discard spare

    let enable () =
        lock gate (fun () ->
            wanted <- true
            if not hooked then
                hooked <- true
                AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> removeAll ())
            fill ())

    let disable () = removeAll ()
    let isEnabled () = lock gate (fun () -> wanted)

    let take () : SpareWorker option =
        lock gate (fun () ->
            if slots.Count = 0 then None
            else Some (slots.Dequeue()))

    let replenish () =
        lock gate (fun () -> fill ())

    let takeOrStartAsync (nativeHandler: byte[] -> CancellationToken -> Task<byte[]>) (token: CancellationToken) : Task<Worker> = task {
        let taken = take ()
        if isEnabled () then replenish ()
        match taken with
        | Some spare ->
            try
                let! worker = spare.Started.WaitAsync(token)
                if worker.Completion.IsCompleted then
                    (worker :> IDisposable).Dispose()
                    return! Worker.StartScriptAsync(nativeHandler, token)
                else
                    spare.Forward.Attach nativeHandler
                    return worker
            with
            | :? OperationCanceledException ->
                discard spare
                return raise (OperationCanceledException(token))
            | _ ->
                discard spare
                return! Worker.StartScriptAsync(nativeHandler, token)
        | None ->
            return! Worker.StartScriptAsync(nativeHandler, token)
    }

/// Pre-warmed pool of up to 2 document workers started ahead of navigation. Starting a worker
/// (process, runtime, engine image) is most of what opening a VM tab costs; a navigation takes
/// the oldest compatible spare that is already running or starting, and missing spares are
/// replenished after the document opens. Off until a browser run asks for it (`enable`): tests
/// and tools start their workers themselves.
module Spare =
    let private gate = obj()
    let mutable private wanted = false
    let mutable private hooked = false
    let private slots = Queue<SpareWorker>()
    let mutable private consecutiveFailures = 0
    let mutable private replenishCts: CancellationTokenSource = null
    let private configuredMaxSlots =
        match Int32.TryParse(Environment.GetEnvironmentVariable "BROWSER_VM_SPARE_SLOTS") with
        | true, n -> max 0 (min 2 n)
        | _ -> 2
    let private targetCount () =
        if not constrainedMemory then configuredMaxSlots
        elif hasActiveWorkers () then 0
        else min 1 configuredMaxSlots
    // JS_SNAPSHOT_VERIFIED_KEY is intentionally NOT in envVars: Main.fs starts slot 0
    // before configureVm() sets it, so including it unconditionally discards the launch spare.
    let private envVars =
        [| "BROWSER_DOCUMENT_TIMEOUT_S"; "BROWSER_OVERLAY_SCROLLBARS"; "BROWSER_PAGE_CONSOLE"
           "BROWSER_REPLAY_DATE_MS"; "BROWSER_HTTP_CACHE_MODE"; "JS_SNAPSHOT_LOAD"
           "JS_SNAPSHOT_AUTO"; "JS_SNAPSHOT_REQUIRED"; "JS_SNAPSHOT_ALLOW_STALE"
           "JS_HEAP_SIZE_MB"; "JS_GC_NURSERY_KB"; "JS_PERFMAP"; "JS_BUILTIN_COUNTERS"
           "JS_GC_PAUSE_LOG"; "WASM_TIER_TRACE"; "JS_TIER_TRACE"; "WASM_PAGE_TRACE"
           "ENGINE_START_LOG" |]
    let private currentVerifiedKey () =
        match Environment.GetEnvironmentVariable "JS_SNAPSHOT_VERIFIED_KEY" with
        | null -> ""
        | v -> v
    let private currentEnvFingerprint () =
        let sb = System.Text.StringBuilder(256)
        sb.Append(Environment.CurrentDirectory).Append('\u0000') |> ignore
        for name in envVars do
            let v = Environment.GetEnvironmentVariable name
            sb.Append(name).Append('=').Append(if isNull v then "" else v).Append('\u0000') |> ignore
        sb.ToString()
    let private isCompatible (spare: SpareWorker) (fp: string) (verifiedKey: string) =
        spare.EnvFingerprint = fp
        && (String.IsNullOrEmpty spare.VerifiedKey || spare.VerifiedKey = verifiedKey)
    let private discard (spare: SpareWorker) =
        try spare.Cancel.Cancel() with _ -> ()
        if spare.Started.IsCompletedSuccessfully then
            try (spare.Started.Result :> IDisposable).Dispose() with _ -> ()
            try spare.Cancel.Dispose() with _ -> ()
        else
            spare.Started.ContinueWith(Action<Task<Worker>>(fun started ->
                if started.IsCompletedSuccessfully then (started.Result :> IDisposable).Dispose()
                elif started.IsFaulted then started.Exception |> ignore
                try spare.Cancel.Dispose() with _ -> ()), TaskScheduler.Default) |> ignore
    let private cancelReplenish () =
        if not (isNull replenishCts) then
            try replenishCts.Cancel() with _ -> ()
            try replenishCts.Dispose() with _ -> ()
            replenishCts <- null
    let private removeFromQueue (target: SpareWorker) =
        if slots.Count > 0 then
            let mutable removed = false
            let keep = slots.Count
            for _ = 1 to keep do
                let item = slots.Dequeue()
                if not removed && Object.ReferenceEquals(item, target) then
                    removed <- true
                else
                    slots.Enqueue(item)
            removed
        else false
    let private launch () =
        let forward = NativeForward()
        let launched = App.EngineAttribution.now ()
        let cts = new CancellationTokenSource()
        let fp = currentEnvFingerprint ()
        let vkey = currentVerifiedKey ()
        let started =
            try Worker.StartSpareAsync(forward.Handle, TimeSpan.FromSeconds(30.0), TimeSpan.FromSeconds(30.0), cts.Token)
            with ex -> Task.FromException<Worker>(ex)
        let spare = { Started = started; Forward = forward; Launched = launched; Cancel = cts; EnvFingerprint = fp; VerifiedKey = vkey }
        started.ContinueWith(Action<Task<Worker>>(fun t ->
            if t.IsFaulted then
                t.Exception |> ignore
                let evict = lock gate (fun () ->
                    if removeFromQueue spare then
                        consecutiveFailures <- consecutiveFailures + 1
                        true
                    else false)
                if evict then try cts.Dispose() with _ -> ()
            elif t.IsCompletedSuccessfully then
                let w = t.Result
                w.Completion.ContinueWith(Action<Task<Result<unit, string>>>(fun _ ->
                    let evict = lock gate (fun () ->
                        if removeFromQueue spare then
                            consecutiveFailures <- consecutiveFailures + 1
                            true
                        else false)
                    if evict then
                        try (w :> IDisposable).Dispose() with _ -> ()
                        try cts.Dispose() with _ -> ()), TaskScheduler.Default) |> ignore), TaskScheduler.Default) |> ignore
        slots.Enqueue(spare)
    let private fillLocked () =
        let limit = targetCount ()
        while wanted && consecutiveFailures < 3 && slots.Count < limit do
            launch ()
    let private removeAll (waitMs: int) =
        let drained = lock gate (fun () ->
            wanted <- false
            cancelReplenish ()
            let arr = slots.ToArray()
            slots.Clear()
            arr)
        for spare in drained do discard spare
        if waitMs > 0 && drained.Length > 0 then
            let sw = Stopwatch.StartNew()
            for spare in drained do
                if spare.Started.IsCompletedSuccessfully then
                    let rem = waitMs - int sw.ElapsedMilliseconds
                    if rem > 0 then
                        try spare.Started.Result.Completion.Wait(rem) |> ignore with _ -> ()
        ScriptSpare.disable ()
    /// Start keeping up to `targetCount ()` spares (now, if below target).
    let enable () =
        lock gate (fun () ->
            wanted <- true
            consecutiveFailures <- 0
            if not hooked then
                hooked <- true
                AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> removeAll 500)
            fillLocked ())
    /// Stop keeping spares and close all queued ones.
    let disable () = removeAll 500
    let isEnabled () = lock gate (fun () -> wanted)
    /// Completes when all currently queued spares have started or failed to.
    let started () : Task =
        let tasks = lock gate (fun () ->
            slots |> Seq.map (fun s -> s.Started.ContinueWith(Action<Task<Worker>>(fun _ -> ()), TaskScheduler.Default)) |> Seq.toArray)
        if tasks.Length = 0 then Task.CompletedTask else Task.WhenAll(tasks)
    /// True if a queued spare is already started, live, and env-compatible.
    let hasReady () =
        let fp = currentEnvFingerprint ()
        let vkey = currentVerifiedKey ()
        lock gate (fun () ->
            slots |> Seq.exists (fun s ->
                isCompatible s fp vkey
                && s.Started.IsCompletedSuccessfully
                && not s.Started.Result.Completion.IsCompleted))
    /// Start spares up to target if wanted.
    let replenish () =
        lock gate (fun () -> fillLocked ())
    /// How long after a navigation took a spare the next one starts (BROWSER_VM_SPARE_DELAY_MS,
    /// default 500).
    let replenishDelay =
        match Int32.TryParse(Environment.GetEnvironmentVariable "BROWSER_VM_SPARE_DELAY_MS") with
        | true, ms when ms >= 0 -> TimeSpan.FromMilliseconds(float ms)
        | _ -> TimeSpan.FromMilliseconds(500.0)
    /// Start missing spares after `replenishDelay`.
    let replenishLater () =
        let token =
            lock gate (fun () ->
                let limit = targetCount ()
                if not wanted || consecutiveFailures >= 3 || slots.Count >= limit then
                    None
                else
                    cancelReplenish ()
                    let cts = new CancellationTokenSource()
                    replenishCts <- cts
                    Some cts.Token)
        match token with
        | Some tok ->
            Task.Delay(replenishDelay, tok).ContinueWith(Action<Task>(fun t ->
                if not t.IsCanceled then replenish ()), TaskScheduler.Default) |> ignore
        | None -> ()
    /// The oldest spare matching current env/cwd; the caller owns it.
    let take () =
        let fp = currentEnvFingerprint ()
        let vkey = currentVerifiedKey ()
        let mismatched = ResizeArray<SpareWorker>()
        let taken =
            lock gate (fun () ->
                let mutable found = None
                while found.IsNone && slots.Count > 0 do
                    let spare = slots.Dequeue()
                    if not (isCompatible spare fp vkey) then
                        mismatched.Add(spare)
                    else
                        consecutiveFailures <- 0
                        Interlocked.Increment(&activeDocWorkers) |> ignore
                        let onDone () =
                            if Interlocked.Decrement(&activeDocWorkers) = 0 && isEnabled () then
                                replenishLater ()
                        spare.Started.ContinueWith(Action<Task<Worker>>(fun t ->
                            if t.IsCompletedSuccessfully then
                                t.Result.Completion.ContinueWith(Action<Task<Result<unit, string>>>(fun _ -> onDone ()), TaskScheduler.Default) |> ignore
                            else
                                onDone ()), TaskScheduler.Default) |> ignore
                        found <- Some spare
                found)
        for s in mismatched do discard s
        taken
