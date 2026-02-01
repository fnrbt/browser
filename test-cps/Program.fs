/// CPS Pipeline Test Runner
module TestCps.Program

[<EntryPoint>]
let main args =
    Js.IR.CpsPipelineTest.runAllTests ()
