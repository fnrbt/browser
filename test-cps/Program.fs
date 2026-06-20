/// CPS Pipeline Test Runner
module TestCps.Program

[<EntryPoint>]
let main args =
    let pipelineFailures = Js.IR.CpsPipelineTest.runAllTests ()
    let gcBitmapFailures = TestCps.LowCodeGenGcBitmapTests.runAll ()
    let stringBuiltinFailures = TestCps.LowCodeGenStringBuiltinTests.runAll ()
    let fsharpAggregateFailures = TestCps.LowCodeGenFSharpAggregateTests.runAll ()
    let arrayBuiltinFailures = TestCps.LowCodeGenArrayBuiltinTests.runAll ()
    let localRaFailures = TestCps.LowCodeGenLocalRaTests.runAll ()
    let highLangScopeFailures = TestCps.HighLangScopeTests.runAll ()
    let highLangOptimizeFailures = TestCps.HighLangOptimizeTests.runAll ()
    let lowIROptimizeFailures = TestCps.LowIROptimizeTests.runAll ()
    let cpsOptimizeFailures = TestCps.CpsOptimizeTests.runAll ()
    let linearCpsOptimizeFailures = TestCps.LinearCpsOptimizeTests.runAll ()
    let blockCpsFailures = TestCps.BlockCpsTests.runAll ()
    let contificationFailures = TestCps.ContificationTests.runAll ()
    let ssaFailures = TestCps.SsaDeadPhiTests.runAll ()
    if pipelineFailures = 0 && gcBitmapFailures = 0 && stringBuiltinFailures = 0 && fsharpAggregateFailures = 0 && arrayBuiltinFailures = 0 && localRaFailures = 0 && highLangScopeFailures = 0 && highLangOptimizeFailures = 0 && lowIROptimizeFailures = 0 && cpsOptimizeFailures = 0 && linearCpsOptimizeFailures = 0 && blockCpsFailures = 0 && contificationFailures = 0 && ssaFailures = 0 then 0 else 1
