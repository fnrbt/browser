// Run after building app/App.fsproj. Times source -> native entry, without page execution.
// For steady-state comparisons use identical Release builds/runtime options on both revisions:
// DOTNET_TieredCompilation=0 JS_BASELINE_V4_DEFER_BODIES=1 tools/heavy.sh -t 180 -m 2 dotnet fsi --define:RELEASE tools/js-baseline-compile-profile.fsx tests/comparison/pages/react-dom.production.min.js
// JS_BASELINE_V4_PROFILE=1 adds per-stage timings and a full IR size census.
#if RELEASE
#r "../app/bin/Release/net10.0/Asm.dll"
#r "../app/bin/Release/net10.0/Compiler.dll"
#r "../app/bin/Release/net10.0/Js.dll"
#else
#r "../app/bin/Debug/net10.0/Asm.dll"
#r "../app/bin/Debug/net10.0/Compiler.dll"
#r "../app/bin/Debug/net10.0/Js.dll"
#endif
open System
open System.IO
open System.Diagnostics
open Js.Compile

let source = File.ReadAllText(fsi.CommandLineArgs.[1])
Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
let jit = Js.Program.ensureJitInitialized()
let warmup = 6
let samples = Array.zeroCreate<float> 12
for sample in 0 .. warmup + samples.Length - 1 do
    // Includes any compiler workers, also when comparing with older revisions.
    let allocated = GC.GetTotalAllocatedBytes(true)
    let start = Stopwatch.GetTimestamp()
    let entry = Compile.compileWithFunctions jit source
    let ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds
    let bytes = GC.GetTotalAllocatedBytes(true) - allocated
    if isNull entry then failwith "Missing compiled entry"
    printfn "sample=%d ms=%.3f allocated_bytes=%d" sample ms bytes
    if sample >= warmup then samples.[sample - warmup] <- ms
Array.sortInPlace samples
let middle = samples.Length / 2
printfn "warm_median_ms=%.3f" ((samples.[middle - 1] + samples.[middle]) / 2.0)
