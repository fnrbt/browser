// Run under tools/heavy.sh after building app/App.fsproj. Exercise the deployed launcher.
#I "../../app/bin/Debug/net10.0"
#r "App.dll"
open System
open System.IO
open System.Security.Cryptography

let input = Path.GetTempFileName()
try
    // (module (func (export "add") (param i32 i32) (result i32) local.get 0 local.get 1 i32.add))
    File.WriteAllBytes(input, Convert.FromHexString "0061736D0100000001070160027F7F017F030201000707010361646400000A09010700200020016A0B")
    let path =
        use prepared = App.EngineProcessSupervisor.ColdWasm.prepare input
        let path,digest = prepared.Descriptor
        use stream = File.OpenRead path
        if stream.Length = 0L || Convert.ToHexString(SHA256.HashData stream) <> digest then failwith "bad compiler reply or artifact"
        path
    if Directory.Exists(Path.GetDirectoryName path) then failwith "private compiler directory was not removed"
    printfn "PASS real cold compiler reply, digest, private directory cleanup"
finally File.Delete input
