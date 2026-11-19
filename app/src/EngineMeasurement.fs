/// Recorded, deterministic production-path interactions shared by the managed and VM drivers.
module App.EngineMeasurement

open System
open System.IO
open System.Text

type PointerAction = Move | Down | Up | Leave

type Step =
    | Resize of label: string * width: int * height: int
    | Key of label: string * key: string
    | Pointer of label: string * action: PointerAction * x: float * y: float
    | Advance of label: string * timeMs: int64
    | Complete of label: string * url: string
    | Repaint of label: string

type Scenario =
    { Name: string
      Url: string
      Html: string
      Width: int
      Height: int
      StartTimeMs: int64
      Resources: (string * App.EngineVmInputs.ResourceResponse) array
      Steps: Step array }

type Checkpoint =
    { Display: string
      Pixels: string
      Title: string
      ContentWidth: float
      ContentHeight: float
      Background: string
      ShellEffects: string array }

type Sample =
    { Phase: string
      ElapsedMs: float
      ParentManagedAllocatedBytes: int64
      ChildManagedAllocatedBytes: int64
      MinorCollections: int64
      FullCollections: int64
      /// Cost attribution of ElapsedMs (App.EngineAttribution); not part of correctness.
      Buckets: App.EngineAttribution.Bucket array
      Checkpoint: Checkpoint }

type RunResult =
    { Engine: string
      Scenario: string
      Samples: Sample array
      Diagnostics: string array }

/// ENGINE_MEASURE_SPARE (App.BrowserApp.runInteractiveMeasurement): launch (default), configure,
/// ready or off.
let spareMode () =
    match Environment.GetEnvironmentVariable "ENGINE_MEASURE_SPARE" with
    | null | "" -> "launch"
    | ("launch" | "configure" | "ready" | "off") as mode -> mode
    | other -> invalidArg "ENGINE_MEASURE_SPARE" (sprintf "Expected launch, configure, ready or off, got %s" other)

/// Printed by the measurement child when the open sample's first frame is there: the parent
/// times the child's spawn to it (a launch's whole open, process start-up included).
[<Literal>]
let FirstFrameMarker = "ENGINE_INTERACTIVE_FIRST_FRAME"

let stepLabel = function
    | Resize(label, _, _) | Key(label, _) | Pointer(label, _, _, _)
    | Advance(label, _) | Complete(label, _) | Repaint label -> label


let private utf8 (content: string) = Encoding.UTF8.GetBytes content

/// Fixture bytes come from the checked-in repository, never from a live URL or a synthetic decoder payload.
let scenarios () : Scenario array =
    let root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."))
    let fixture relative =
        let path = Path.Combine(root, relative)
        if not (File.Exists path) then failwithf "Interactive measurement requires repository fixture %s" path
        File.ReadAllBytes path
    let page = "https://measure.invalid/interactive/page.html"
    let url (suffix: string) = Uri(Uri(page), suffix).AbsoluteUri
    let response contentType resourceUrl bytes : App.EngineVmInputs.ResourceResponse =
        { Status = 200; Bytes = bytes; ContentType = Some contentType; EffectiveUrl = resourceUrl }
    let script =
        """(function(){
            var keys = 0, clicks = 0, timers = 0;
            var panel = document.getElementById('panel');
            document.title = 'loaded';
            document.addEventListener('keydown', function(e) {
                if (e.key === 'x') {
                    keys++;
                    panel.textContent = 'Key ' + keys;
                    panel.style.backgroundColor = keys % 2 ? '#ccddff' : '#ddffcc';
                    document.title = 'key:' + keys;
                    setTimeout(function() {
                        timers++;
                        panel.textContent = 'Timer ' + timers;
                        document.title = 'timer:' + timers;
                    }, 16);
                }
            });
            document.getElementById('button').addEventListener('click', function() {
                clicks++;
                panel.textContent = 'Click ' + clicks;
                document.title = 'click:' + clicks;
            });
            fetch('data.txt').then(function(r) { return r.text(); }).then(function(text) {
                panel.textContent = text;
                document.title = 'resource:' + text;
            });
        })();"""
    let css =
        """@font-face { font-family: 'RecordedUI'; src: url('fonts/ui.ttf'); }
        body { margin: 0; background: #f4f4f4; font-family: 'RecordedUI', sans-serif; }
        #panel { margin: 12px; padding: 12px; min-height: 36px; width: 70%; background: #ddffcc; }
        #button { position: absolute; left: 20px; top: 80px; width: 130px; height: 35px; background: #ddeeff; }
        #picture { position: absolute; left: 170px; top: 80px; width: 32px; height: 32px; }
        @media(max-width:500px) { #panel { width: 180px; } }"""
    let html =
        """<!doctype html><html><head><title>pending</title>
        <link rel="stylesheet" href="style.css"></head><body>
        <div id="panel">Initial panel</div><button id="button">Click</button>
        <img id="picture" src="images/red.png" width="32" height="32" alt="red">
        <script src="main.js"></script></body></html>"""
    let fetchUrl = url "data.txt"
    let resources =
        [| let add suffix kind bytes =
               let resourceUrl = url suffix
               resourceUrl, response kind resourceUrl bytes
           add "main.js" "application/javascript" (utf8 script)
           add "style.css" "text/css" (utf8 css)
           add "fonts/ui.ttf" "font/ttf" (fixture "app/assets/NotoSans-Regular.ttf")
           add "images/red.png" "image/png" (fixture "tests/rendering/picture-srcset/red-1x.png")
           add "data.txt" "text/plain" (utf8 "ready") |]
    // ENGINE_MEASURE_ITERATIONS: more rounds of the same steps (default 10), for a long-lived document.
    let iterations =
        match System.Int32.TryParse(System.Environment.GetEnvironmentVariable "ENGINE_MEASURE_ITERATIONS") with
        | true, n when n > 0 -> n
        | _ -> 10
    let steps =
        [| for iteration in 0 .. iterations - 1 do
               let n = iteration.ToString(System.Globalization.CultureInfo.InvariantCulture)
               yield Repaint("cached-" + n)
               yield Resize("narrow-" + n, 360, 360)
               yield Resize("wide-" + n, 720, 360)
               yield Key("key-" + n, "x")
               yield Pointer("move-" + n, Move, 30.0, 90.0)
               yield Pointer("down-" + n, Down, 30.0, 90.0)
               yield Pointer("up-" + n, Up, 30.0, 90.0)
               yield Advance("timer-" + n, 1000L + int64 (iteration + 1) * 16L)
               if iteration = 0 then
                   yield Complete("resource-0", fetchUrl)
                   yield Repaint("cached-resource-0") |]
    [| { Name = "interactive-panel"; Url = page; Html = html; Width = 720; Height = 360
         StartTimeMs = 1000L; Resources = resources; Steps = steps } |]

let private visible (checkpoint: Checkpoint) =
    checkpoint.Display, checkpoint.Pixels, checkpoint.Title,
    checkpoint.ContentWidth, checkpoint.ContentHeight, checkpoint.Background

/// Fail on inert workload phases as well as on VM/.NET differences.
let validateWorkload (scenario: Scenario) (result: RunResult) =
    if result.Engine <> "dotnet" && result.Engine <> "vm" then failwithf "Unknown engine %s" result.Engine
    if result.Scenario <> scenario.Name then failwithf "Wrong scenario: %s" result.Scenario
    let expected = Array.append [| "open-to-first-frame" |] (scenario.Steps |> Array.map stepLabel)
    if result.Samples.Length <> expected.Length then
        failwithf "%s/%s: expected %d samples, got %d" result.Engine scenario.Name expected.Length result.Samples.Length
    for index in 0 .. expected.Length - 1 do
        let sample = result.Samples.[index]
        if sample.Phase <> expected.[index] then
            failwithf "%s/%s: expected sample %s at %d, got %s" result.Engine scenario.Name expected.[index] index sample.Phase
        if Double.IsNaN sample.ElapsedMs || Double.IsInfinity sample.ElapsedMs || sample.ElapsedMs < 0.0 then
            failwithf "Invalid elapsed time at %s/%s" result.Engine sample.Phase
        if sample.ParentManagedAllocatedBytes < 0L || sample.ChildManagedAllocatedBytes < 0L
           || sample.MinorCollections < 0L || sample.FullCollections < 0L then
            failwithf "Invalid counter at %s/%s" result.Engine sample.Phase
        if isNull sample.Checkpoint.Display || sample.Checkpoint.Display.Length = 0
           || isNull sample.Checkpoint.Pixels || sample.Checkpoint.Pixels.Length = 0
           || isNull sample.Checkpoint.Title || isNull sample.Checkpoint.Background
           || isNull sample.Checkpoint.ShellEffects then
            failwithf "Incomplete checkpoint at %s/%s" result.Engine sample.Phase
        if index > 0 then
            let prior = result.Samples.[index - 1].Checkpoint
            let current = sample.Checkpoint
            match scenario.Steps.[index - 1] with
            | Repaint _ when visible prior <> visible current ->
                failwithf "Cached repaint altered the frame at %s/%s" result.Engine sample.Phase
            | Resize _ when prior.ContentWidth = current.ContentWidth && prior.Display = current.Display
                            && prior.Pixels = current.Pixels ->
                failwithf "Resize did not change layout/frame at %s/%s" result.Engine sample.Phase
            | Key _ | Advance _ | Complete _
                when prior.Title = current.Title
                     || (prior.Display = current.Display && prior.Pixels = current.Pixels) ->
                failwithf "Expected visible scripted mutation at %s/%s" result.Engine sample.Phase
            | Pointer(_, Up, _, _) ->
                if index < 2 then failwith "Pointer Up requires preceding Down and Move samples"
                let beforeClick = result.Samples.[index - 2].Checkpoint
                if beforeClick.Title = current.Title
                   || (beforeClick.Display = current.Display && beforeClick.Pixels = current.Pixels) then
                    failwithf "Pointer click did not visibly mutate the page at %s/%s" result.Engine sample.Phase
            | _ -> ()

let compare (scenario: Scenario) (dotnet: RunResult) (vm: RunResult) =
    validateWorkload scenario dotnet
    validateWorkload scenario vm
    if dotnet.Engine <> "dotnet" || vm.Engine <> "vm" then failwith "Worker engine identities do not match requested engines"
    for index in 0 .. dotnet.Samples.Length - 1 do
        let a = dotnet.Samples.[index]
        let b = vm.Samples.[index]
        if a.Checkpoint <> b.Checkpoint then
            failwithf "Checkpoint mismatch %s/%s (sample %d): display=%b pixels=%b title=%b geometry=%b background=%b shell=%b"
                scenario.Name a.Phase index (a.Checkpoint.Display = b.Checkpoint.Display)
                (a.Checkpoint.Pixels = b.Checkpoint.Pixels) (a.Checkpoint.Title = b.Checkpoint.Title)
                (a.Checkpoint.ContentWidth = b.Checkpoint.ContentWidth && a.Checkpoint.ContentHeight = b.Checkpoint.ContentHeight)
                (a.Checkpoint.Background = b.Checkpoint.Background)
                (a.Checkpoint.ShellEffects = b.Checkpoint.ShellEffects)
