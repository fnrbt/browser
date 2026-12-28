/// One persistent Linux MemPipe connection to the page compiler. The worker
/// retains compilation state, so a dead worker is not interchangeable with a
/// new process partway through a document.
module App.RjsWorkerClient

open System
open System.Diagnostics
open System.IO

let private resolveWorkerPath () =
    match Environment.GetEnvironmentVariable "RBT_RJS_WORKER_PATH" with
    | null | "" -> Path.Combine(AppContext.BaseDirectory, "Js.CompilerWorker")
    | path -> Path.GetFullPath path

type private WorkerTransport(workerPath: string) =
    let pipe, childFd =
        if not (File.Exists workerPath) then
            failwithf "RJS worker not found at '%s' (build with -p:PublishRjsWorker=true or set RBT_RJS_WORKER_PATH)" workerPath
        match Rbt.Ipc.LinuxMemPipe.createPair "rjs-mempipe" 65536 64 with
        | Error e -> failwithf "Failed to create RJS MemPipe: %s" e
        | Ok pair -> pair

    let proc =
        try
            try
                let managed = workerPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                let psi = ProcessStartInfo(if managed then "dotnet" else workerPath)
                psi.UseShellExecute <- false
                psi.RedirectStandardInput <- true
                psi.Environment.["RBT_RJS_PARENT_PIPE"] <- "1"
                if managed then psi.ArgumentList.Add workerPath
                psi.ArgumentList.Add "--mempipe-fd"
                psi.ArgumentList.Add(string childFd)
                let child = Process.Start psi
                if isNull child then failwithf "Failed to start RJS worker '%s'" workerPath
                child
            finally
                Rbt.Ipc.LinuxMemPipe.closeChildFd childFd
        with _ ->
            pipe.Dispose()
            reraise ()

    let lifetime = obj()
    let mutable disposed = false
    do
        proc.Exited.Add(fun _ ->
            lock lifetime (fun () ->
                if not disposed then Rbt.Ipc.MemPipe.close pipe.Endpoint))
        proc.EnableRaisingEvents <- true

    member _.Exchange(request: byte[]) =
        if proc.HasExited then
            failwithf "RJS worker '%s' exited unexpectedly with code %d" workerPath proc.ExitCode
        match Rbt.Ipc.MemPipe.writeMessageBytes pipe.Endpoint 1u request with
        | Error e -> failwithf "RJS worker MemPipe write failed: %s" e
        | Ok _ ->
            match Rbt.Ipc.MemPipe.readMessageBytes pipe.Endpoint -1 with
            | Error e -> failwithf "RJS worker MemPipe read failed: %s" e
            | Ok None -> failwithf "RJS worker '%s' closed MemPipe while reading response" workerPath
            | Ok (Some (_, response)) -> response

    member _.Shutdown() =
        try
            if not proc.HasExited then
                Rbt.Ipc.MemPipe.writeMessageBytes pipe.Endpoint 0u Array.empty |> ignore
                if not (proc.WaitForExit 1500) then
                    proc.Kill(true)
                    proc.WaitForExit 1000 |> ignore
        finally
            lock lifetime (fun () ->
                disposed <- true
                pipe.Dispose())
            proc.Dispose()

let private syncRoot = obj()
let mutable private activeTransport : WorkerTransport option = None

let shutdown () =
    lock syncRoot (fun () ->
        match activeTransport with
        | Some transport ->
            activeTransport <- None
            transport.Shutdown()
        | None -> ())

do AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> shutdown ())

let exchangeBytes (request: byte[]) =
    lock syncRoot (fun () ->
        let transport =
            match activeTransport with
            | Some transport -> transport
            | None ->
                let transport = WorkerTransport(resolveWorkerPath ())
                activeTransport <- Some transport
                transport
        transport.Exchange request)
