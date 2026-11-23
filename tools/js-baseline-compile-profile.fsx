// Run after building app/App.fsproj. No page execution; parsing and lowering are timed.
// JS_BASELINE_V4_DEFER_BODIES=1 tools/heavy.sh -t 180 -m 4 dotnet fsi tools/js-baseline-compile-profile.fsx tests/comparison/pages/react-dom.production.min.js
#r "../app/bin/Debug/net10.0/Asm.dll"
#r "../app/bin/Debug/net10.0/Compiler.dll"
#r "../app/bin/Debug/net10.0/Js.dll"
open System
open System.IO
open System.Diagnostics
open Js.Compile

let source = File.ReadAllText(fsi.CommandLineArgs.[1])
Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
let jit = Js.Program.ensureJitInitialized()
for sample in 0 .. 9 do
    let allocated = GC.GetAllocatedBytesForCurrentThread()
    let start = Stopwatch.GetTimestamp()
    let entry = Compile.compileWithFunctions jit source
    let ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds
    let bytes = GC.GetAllocatedBytesForCurrentThread() - allocated
    if isNull entry then failwith "Missing compiled entry"
    printfn "sample=%d ms=%.3f allocated_bytes=%d" sample ms bytes
