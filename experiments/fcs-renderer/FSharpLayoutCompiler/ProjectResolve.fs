/// Resolve an MSBuild project the way the real F# compiler sees it.
///
/// Two facts about a `.fsproj` cannot be recovered by scraping its XML, and both of them
/// broke the typed front-end on the real engine corpus:
///
///   1. `<Compile>` items live inside CONDITIONAL ItemGroups. `engine/Engine.fsproj` puts
///      `InteractiveWindow.fs` in a `'$(TargetFramework)' == 'net10.0-windows'` group, so on
///      Linux the real build does not compile it. Scraping every `<Compile>` descendant picks
///      it up anyway, and it then fails to check against a `System.Windows.Forms` that is not
///      -- and should not be -- on the reference list.
///
///   2. The reference closure does not exist in the XML at all. `<ProjectReference>` names a
///      project, not an assembly; package references name a package, not a path. The engine
///      corpus binds against `Js`, `Wasm`, `Renderer`, `Platform` and 180-odd framework/package
///      assemblies. The legacy front-end never type-checks, so it silently ignores every type it
///      cannot see; the typed one cannot proceed without them.
///
/// So we ask MSBuild, which is the only thing that knows. `-getItem:Compile` returns the
/// EVALUATED compile list (conditions honoured, in order) and `-t:ResolveReferences
/// -getItem:ReferencePath` returns the resolved reference closure -- exactly the two lists the
/// real build hands to fsc.
///
/// `TargetPath` is the project's OWN output assembly. It is captured so that it can be kept OFF
/// the reference list: referencing `Engine.dll` while compiling `engine/*.fs` from source would
/// give every corpus type a second definition. This is the hazard that rules out the tempting
/// shortcut of wildcarding the harness's output directory.
module FSharpLayoutCompiler.ProjectResolve

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text.Json

/// The compile list and reference closure of one project, as MSBuild evaluates it.
type ResolvedProject =
    { /// Absolute path of the .fsproj.
      ProjectPath: string
      /// This project's own output assembly. NEVER referenced when it is built from source.
      TargetPath: string
      /// Absolute source paths, in compile order. Excludes AppEntryPoint (see below).
      Sources: string list
      /// An Exe project's application entry-point file, if it has an implicit module.
      AppEntryPoint: string option
      /// Absolute assembly paths: project references, package references, framework ref pack.
      References: string list }

[<Literal>]
let private Configuration = "Debug"

[<Literal>]
let private TargetFramework = "net10.0"

let private cache = Dictionary<string, ResolvedProject>(StringComparer.OrdinalIgnoreCase)

/// Projects the CURRENT compilation is building FROM SOURCE, in input order.
let private inputProjects = ResizeArray<ResolvedProject>()

let private runMsbuild (projectPath: string) =
    let resultFile = Path.GetTempFileName()
    try
        let psi = ProcessStartInfo("dotnet")
        // -p:BuildProjectReferences=false: the referenced projects are already built (the harness
        // itself project-references them), and we only want the LISTS, not a rebuild.
        for a in
            [ "msbuild"
              projectPath
              "-t:ResolveReferences"
              "-getItem:Compile"
              "-getItem:ReferencePath"
              "-getProperty:TargetPath"
              "-getProperty:OutputType"
              "-getResultOutputFile:" + resultFile
              "-p:Configuration=" + Configuration
              "-p:TargetFramework=" + TargetFramework
              "-p:BuildProjectReferences=false"
              "-nologo"
              "-v:quiet" ] do
            psi.ArgumentList.Add a
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        use proc = Process.Start psi
        let stdout = proc.StandardOutput.ReadToEnd()
        let stderr = proc.StandardError.ReadToEnd()
        proc.WaitForExit()
        if proc.ExitCode <> 0 then
            eprintfn "[project-resolve] msbuild failed for %s (exit %d)" projectPath proc.ExitCode
            eprintfn "%s" stdout
            eprintfn "%s" stderr
            failwithf "project-resolve: msbuild could not evaluate %s" projectPath
        File.ReadAllText resultFile
    finally
        try File.Delete resultFile with _ -> ()

let private itemIdentities (doc: JsonDocument) (name: string) =
    match doc.RootElement.TryGetProperty "Items" with
    | true, items ->
        match items.TryGetProperty name with
        | true, arr ->
            arr.EnumerateArray()
            |> Seq.map (fun e -> e.GetProperty("Identity").GetString())
            |> List.ofSeq
        | _ -> []
    | _ -> []

/// True when a file opens with a `namespace`/`module` declaration. A file that does NOT is an
/// IMPLICIT-module file, which F# permits only as the last source of an application (FS0222).
let private hasModuleDeclaration (path: string) =
    let mutable inBlockComment = false
    let mutable verdict = ValueNone
    let lines = File.ReadLines path
    use e = lines.GetEnumerator()
    while verdict.IsNone && e.MoveNext() do
        let line = e.Current.Trim()
        if inBlockComment then
            if line.Contains "*)" then inBlockComment <- false
        elif line.StartsWith "(*" then
            if not (line.Contains "*)") then inBlockComment <- true
        elif line = "" || line.StartsWith "//" || line.StartsWith "#" || line.StartsWith "[<" then
            ()
        else
            verdict <- ValueSome(line.StartsWith "namespace " || line.StartsWith "module ")
    match verdict with
    | ValueSome v -> v
    | ValueNone -> false

/// Resolve a project through MSBuild. Cached per process: the sweep's project-backed rows
/// pay this once (~1.8s), not once per source file.
let resolve (projectPath: string) : ResolvedProject =
    let full = Path.GetFullPath projectPath
    match cache.TryGetValue full with
    | true, cached -> cached
    | _ ->
        let projectDir =
            Path.GetDirectoryName full |> Option.ofObj |> Option.defaultValue "."
        use doc = JsonDocument.Parse(runMsbuild full)
        let property name =
            match doc.RootElement.TryGetProperty "Properties" with
            | true, props ->
                match props.TryGetProperty(name: string) with
                | true, v -> v.GetString()
                | _ -> ""
            | _ -> ""
        let targetPath = property "TargetPath"
        let outputType = property "OutputType"
        // Compile identities are relative to the project directory; references are absolute.
        let absolute (p: string) =
            if Path.IsPathRooted p then Path.GetFullPath p
            else Path.GetFullPath(Path.Combine(projectDir, p))
        let allSources = itemIdentities doc "Compile" |> List.map absolute
        let references = itemIdentities doc "ReferencePath" |> List.map absolute
        if List.isEmpty allSources then
            failwithf "project-resolve: %s evaluated to zero Compile items" full
        if List.isEmpty references then
            failwithf "project-resolve: %s evaluated to zero ReferencePath items" full
        // An application's LAST source may omit its module declaration - that is its entry point
        // (`[<EntryPoint>] let main`). We are not building that application: the harness compiles
        // a NAMED entry out of a library corpus, and it always splices its own bench sources
        // after the project's. Spliced after, an implicit-module file is FS0222 - and it defines
        // nothing the corpus can reference anyway. Drop it, and only it: a last file that DOES
        // declare a module is ordinary code and is kept.
        let last = List.last allSources
        let isAppEntryPoint =
            String.Equals(outputType, "Exe", StringComparison.OrdinalIgnoreCase)
            && not (hasModuleDeclaration last)
        let sources, appEntryPoint =
            if isAppEntryPoint then allSources |> List.take (allSources.Length - 1), Some last
            else allSources, None
        let resolved =
            { ProjectPath = full
              TargetPath = (if String.IsNullOrWhiteSpace targetPath then "" else Path.GetFullPath targetPath)
              Sources = sources
              AppEntryPoint = appEntryPoint
              References = references }
        cache[full] <- resolved
        resolved

/// Called by the input expansion for every .fsproj on the command line.
let recordInputProject (resolved: ResolvedProject) =
    if inputProjects |> Seq.forall (fun p -> not (String.Equals(p.ProjectPath, resolved.ProjectPath, StringComparison.OrdinalIgnoreCase))) then
        inputProjects.Add resolved

let hasInputProjects () = inputProjects.Count > 0

/// The reference set for the corpus currently being compiled: the union of every input
/// project's resolved closure, MINUS the output assembly of every project we are compiling from
/// source. Without that subtraction a project that references another project we ALSO build from
/// source (e.g. Bidi.Core.fsproj -> Unicode.Core.fsproj, both passed to the text rows) would
/// supply a binary second definition of every type in it.
let corpusReferences () : string list =
    let selfOutputs =
        inputProjects
        |> Seq.map (fun p -> p.TargetPath)
        |> Seq.filter (String.IsNullOrWhiteSpace >> not)
        |> fun xs -> HashSet<string>(xs, StringComparer.OrdinalIgnoreCase)
    inputProjects
    |> Seq.collect (fun p -> p.References)
    |> Seq.filter (fun r -> not (selfOutputs.Contains r))
    |> Seq.distinctBy (fun r -> r.ToLowerInvariant())
    |> List.ofSeq
