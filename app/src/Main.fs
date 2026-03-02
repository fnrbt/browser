module App.Main

[<EntryPoint>]
let main argv =
    if argv.Length > 0 && argv.[0] = "--test" then
        let simPassed = App.Sim.SimTests.runAll()
        let chromePassed = App.Sim.ChromeTests.runAll()
        let storagePassed = Storage.StorageTests.runAll()
        if simPassed && chromePassed && storagePassed then 0 else 1
    else
        App.BrowserApp.run argv
