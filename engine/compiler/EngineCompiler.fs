module Browser.EngineCompiler

let compileEntryForSnapshot (inputs: string[]) (entryName: string) : int64 =
    Rbt.Compiler.FSharpFrontend.SnapshotEntry.compileEntryForSnapshot inputs entryName
