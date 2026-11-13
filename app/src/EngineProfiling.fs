/// Process-local diagnostics installed where page JavaScript actually executes.
module App.EngineProfiling

open System
open System.Threading

[<Runtime.InteropServices.DllImport("libc", EntryPoint = "prctl", SetLastError = true)>]
extern int private prctl(int option, unativeint arg2, unativeint arg3, unativeint arg4, unativeint arg5)

let mutable private installed = 0

let install () =
    if Interlocked.CompareExchange(&installed, 1, 0) = 0 then
        if Environment.GetEnvironmentVariable("JS_ALLOW_PTRACE") = "1" then
            try prctl(0x59616d61, unativeint UInt64.MaxValue, 0un, 0un, 0un) |> ignore
            with _ -> ()
        if Environment.GetEnvironmentVariable("JS_PERFMAP") = "1" then
            Js.Runtime.BuiltinRegistry.extraPerfMapSymbols <- Js.Compile.Compile.perfMapSymbols
            Js.Compile.BaselineV4.recordCodeBlockForPerfMap <- Some Js.Compile.Compile.recordExternalCodeBlock
            let stop = new CancellationTokenSource()
            AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
                stop.Cancel()
                try Js.Runtime.BuiltinRegistry.dumpPerfMap() with _ -> ())
            match Int32.TryParse(Environment.GetEnvironmentVariable("JS_PERFMAP_INTERVAL_MS")) with
            | true, ms when ms > 0 ->
                let dumper = Thread(ThreadStart(fun () ->
                    while not (stop.Token.WaitHandle.WaitOne ms) do
                        try Js.Runtime.BuiltinRegistry.dumpPerfMap() with _ -> ()
                        try eprintfn "[gc-minor-count] %d" (Js.Runtime.Builtins.gcMinorCount()) with _ -> ()))
                dumper.IsBackground <- true
                dumper.Name <- "js-perfmap-dumper"
                dumper.Start()
            | _ -> ()
        if Environment.GetEnvironmentVariable("JS_BUILTIN_COUNTERS") = "1" then
            Js.Runtime.Builtins.resetBuiltinPerfCounters()
            Js.Runtime.Builtins.setBuiltinPerfCountersEnabled true
            AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
                try
                    let counters = Js.Runtime.Builtins.readBuiltinPerfCounters()
                    eprintfn "[builtin-counters] icSlowGet=%d objGetByName=%d objSetProp=%d"
                        counters.IcSlowGet counters.ObjGetByName counters.ObjSetProp
                with _ -> ())
