#load "../../rbt-compiler/stdlib/Trig.fs"
#load "src/SnapshotLoader.fs"

open System
open System.IO
open System.Text
open Platform.SnapshotLoader

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq name expected actual =
    if expected = actual then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A actual=%A)" name expected actual

let checkNear name (expected: float) (actual: float) (tol: float) =
    if abs (expected - actual) <= tol || (Double.IsNaN expected && Double.IsNaN actual) then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%.12g actual=%.12g tol=%.3g)" name expected actual tol

let private writeStr (w: BinaryWriter) (s: string) =
    let b = Encoding.UTF8.GetBytes s
    w.Write(uint32 b.Length)
    w.Write b

let private writeBytes (w: BinaryWriter) (b: byte[]) =
    w.Write(uint32 b.Length)
    if b.Length > 0 then w.Write b

let private buildSyntheticSnap (version: uint32) (withExt: bool) (segBase: uint64) (code: byte[]) : byte[] =
    use ms = new MemoryStream()
    use w = new BinaryWriter(ms)
    w.Write(Encoding.ASCII.GetBytes "BLV4SNAP")
    w.Write version
    w.Write 1797717424L
    w.Write(Array.create 32 0xA5uy)
    // 1 segment
    w.Write 1u
    w.Write segBase
    w.Write(uint64 code.Length)
    w.Flush()
    let aligned = ((ms.Position + 4095L) &&& ~~~4095L)
    if aligned > ms.Position then w.Write(Array.zeroCreate<byte> (int (aligned - ms.Position)))
    w.Write code
    let tail = ((int64 code.Length + 4095L) &&& ~~~4095L) - int64 code.Length
    if tail > 0L then w.Write(Array.create (int tail) 0xCCuy)
    // 1 relocation (Imm64 at offset 0 -> offset 16 in seg 0)
    w.Write 1u
    w.Write 1uy // Kind = recorded site
    w.Write 3uy // SiteKind = Imm64
    w.Write 0u  // SourceSeg
    w.Write 0UL // SourceOff
    w.Write 0   // TargetSeg
    w.Write 16UL // TargetOff
    // 3 import slots
    w.Write 3u
    writeStr w "libm:sin"; w.Write 0u
    writeStr w "managed:browser_engine_query"; w.Write 1u
    writeStr w "managed:browser_host_now_ms"; w.Write 2u
    // 6 compile-time addresses
    for i = 0 to 5 do w.Write(int64 segBase + int64 (i * 8))
    // 1 builtin
    w.Write 1u
    writeStr w "test_builtin"
    w.Write 2u
    w.Write 0uy
    w.Write 1uy
    w.Write 0u
    w.Write 16UL
    if withExt then
        w.Write 1uy
        // funcTable (2 entries = 16 bytes)
        w.Write 2
        writeBytes w (Array.create 16 0x11uy)
        // RuntimeImage
        w.Write 100L; w.Write 200L; w.Write 300L
        // NameSymbols
        w.Write 16; w.Write 4; w.Write 32; w.Write 5
        writeBytes w [| 1uy; 2uy; 3uy |]
        writeBytes w [| 4uy; 5uy |]
        // PropNameStringCache
        w.Write 1u; writeStr w "id"; w.Write 7
        // ContextBytes
        writeBytes w [| 9uy; 8uy; 7uy; 6uy |]
        // HeapBytesOffset + HeapBytes
        w.Write 4096L; writeBytes w [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
        // ObjectBits, ObjectCover
        writeBytes w [| 1uy |]; writeBytes w [| 2uy |]
        // OldUsedBytes, PermanentBytesOffset, PermanentBytes, ShapeBytes, ValidityBytes
        w.Write 12L; w.Write 8192L; writeBytes w [| 3uy |]; writeBytes w [| 4uy |]; writeBytes w [| 5uy |]
        // NativeTables (1)
        w.Write 1u
        w.Write 3L
        writeBytes w [| 0xAAuy |]
        w.Write 2u; w.Write 11L; w.Write 22L
        // Thunks (2)
        w.Write 2u
        writeStr w "engine-document-dispatch"; w.Write 0u; w.Write 16UL
        writeStr w "quotelang-timer-install"; w.Write 0u; w.Write 24UL
    else
        w.Write 0uy
    w.Flush()
    ms.ToArray()

// ============================================================================
// 1. Synthetic BLV4SNAP round-trip & negative tests
// ============================================================================
printfn "[test] 1. Synthetic BLV4SNAP parsing & validation..."
let synthCode = Array.zeroCreate<byte> 64
synthCode.[0] <- 0x48uy
synthCode.[1] <- 0xB8uy // movabs rax, imm64
let synthBase = 0x460000000000UL
let valid15 = buildSyntheticSnap 15u true synthBase synthCode
match parseSnapshot valid15 with
| SnapErr e -> check ("valid v15 parsed: " + e) false
| SnapOk img ->
    checkEq "v15 version" 15u img.Header.Version
    checkEq "v15 seg count" 1 img.Header.SegmentCount
    checkEq "v15 seg execBase" synthBase img.Segments.[0].ExecBase
    checkEq "v15 seg code len" 64 img.Segments.[0].Code.Length
    checkEq "v15 reloc count" 1 img.Relocations.Length
    checkEq "v15 import slot count" 3 img.ImportSlots.Length
    checkEq "v15 builtin count" 1 img.Builtins.Length
    checkEq "v15 builtin name" "test_builtin" img.Builtins.[0].Name
    check "v15 has runtime extension" img.RuntimeExtension.IsSome
    match findThunk img engineDispatchLabel with
    | Some t -> checkEq "v15 dispatch thunk VA" (synthBase + 16UL) t.EntryValue
    | None -> check "v15 dispatch thunk found" false
    match findImportSlot img "managed:browser_engine_query" with
    | Some s -> checkEq "v15 engine_query slot" 1 s.Slot
    | None -> check "v15 engine_query slot found" false

let valid14 = buildSyntheticSnap 14u false synthBase synthCode
match parseSnapshot valid14 with
| SnapErr e -> check ("valid v14 parsed: " + e) false
| SnapOk img ->
    checkEq "v14 version" 14u img.Header.Version
    check "v14 no runtime extension" img.RuntimeExtension.IsNone

// Bad magic
let badMagic = Array.copy valid15
badMagic.[0] <- byte 'X'
match parseSnapshot badMagic with
| SnapErr _ -> check "bad magic rejected" true
| SnapOk _ -> check "bad magic rejected" false

// Bad version (16) reports exact version
let badVer16 = buildSyntheticSnap 16u false synthBase synthCode
match parseSnapshot badVer16 with
| SnapErr msg -> check ("bad version 16 reports 16: " + msg) (msg.Contains "16")
| SnapOk _ -> check "bad version 16 rejected" false

// Bad version (13) reports exact version
let badVer13 = buildSyntheticSnap 13u false synthBase synthCode
match parseSnapshot badVer13 with
| SnapErr msg -> check ("bad version 13 reports 13: " + msg) (msg.Contains "13")
| SnapOk _ -> check "bad version 13 rejected" false

// Truncated at various points
for truncLen in [ 0; 7; 12; 55; 100; 4096; valid15.Length - 1 ] do
    let sub = Array.zeroCreate<byte> truncLen
    Buffer.BlockCopy(valid15, 0, sub, 0, truncLen)
    match parseSnapshot sub with
    | SnapErr _ -> check (sprintf "truncated len=%d rejected" truncLen) true
    | SnapOk _ -> check (sprintf "truncated len=%d rejected" truncLen) false

// ============================================================================
// 2. Real snapshot files
// ============================================================================
printfn "[test] 2. Real .snap files..."
let realSnaps = [
    "/home/dave/Dev/browser/app/bin/Debug/net10.0/js-runtime-blv4.fsharp+javascript.snap", true
    "/home/dave/Dev/browser/app/bin/Debug/net10.0/js-runtime-blv4.snap", false
]
for (path, expectDispatch) in realSnaps do
    if File.Exists path then
        let sw = System.Diagnostics.Stopwatch.StartNew()
        let bytes = File.ReadAllBytes path
        match parseSnapshot bytes with
        | SnapErr e ->
            check (sprintf "real snap %s parsed (%s)" (Path.GetFileName path) e) false
        | SnapOk img ->
            sw.Stop()
            let s = summarizeImage img
            printfn "  [snap] %s (%.1f MB) parsed in %dms: %s (funcTable=%d)"
                (Path.GetFileName path) (float bytes.Length / 1048576.0) sw.ElapsedMilliseconds
                (formatSummary s) s.FuncTableCount
            check (Path.GetFileName path + " version 15") (s.Version = 15u)
            check (Path.GetFileName path + " has segments") (s.SegmentCount >= 1)
            check (Path.GetFileName path + " has code bytes") (s.TotalCodeBytes > 0L)
            check (Path.GetFileName path + " has relocs") (s.RelocCount > 0)
            check (Path.GetFileName path + " has import slots") (s.ImportSlotCount > 0)
            check (Path.GetFileName path + " has builtins") (s.BuiltinCount > 0)
            check (Path.GetFileName path + " has runtime ext") s.HasRuntimeExtension
            if expectDispatch then
                match findThunk img engineDispatchLabel with
                | Some t ->
                    printfn "  [snap]   found %s @ 0x%X" t.Label t.EntryValue
                    check "fsharp+javascript has engine-document-dispatch" (t.EntryValue > 0UL)
                | None ->
                    check "fsharp+javascript has engine-document-dispatch" false
                check "fsharp+javascript has browser_engine_query slot"
                    (findImportSlot img "managed:browser_engine_query" |> Option.isSome)
            else
                check "plain snap thunk count > 0" (s.ThunkCount > 0)
    else
        printfn "  [skip] missing %s" path

// ============================================================================
// 3. Relocation patcher
// ============================================================================
printfn "[test] 3. Relocation patcher..."
// ShortBranch: site at 0x1000+1, next instr at 0x1000+2, target at 0x1000+12 -> rel8 = +10
let sbCode = Array.zeroCreate<byte> 16
sbCode.[0] <- 0xEBuy // jmp rel8
let sbReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindShortBranch; SourceSeg = 0u; SourceOff = 1UL; TargetSeg = 0; TargetOff = 12UL }
checkEq "ShortBranch ok" (SnapOk ()) (patchRelocation sbReloc sbCode 0x1000UL [| 0x1000UL |])
checkEq "ShortBranch rel8 byte" 10uy sbCode.[1]

// ShortBranch negative: target at 0x1000, site at 0x1008 -> rel = 0x1000 - 0x1009 = -9
let sbNeg = { sbReloc with SourceOff = 8UL; TargetOff = 0UL }
checkEq "ShortBranch neg ok" (SnapOk ()) (patchRelocation sbNeg sbCode 0x1000UL [| 0x1000UL |])
checkEq "ShortBranch neg rel8" (byte (sbyte -9)) sbCode.[8]

// ShortBranch out of range
let sbOor = { sbReloc with SourceOff = 1UL; TargetOff = 200UL }
match patchRelocation sbOor sbCode 0x1000UL [| 0x1000UL |] with
| SnapErr _ -> check "ShortBranch OOR rejected" true
| SnapOk () -> check "ShortBranch OOR rejected" false

// LongBranch: site at 0x470000000001, target seg1 at 0x470000100020 -> rel32 = 0x100020 - 0x5 = 0x10001B
let lbCode = Array.zeroCreate<byte> 16
lbCode.[0] <- 0xE8uy
let lbReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindLongBranch; SourceSeg = 0u; SourceOff = 1UL; TargetSeg = 1; TargetOff = 0x20UL }
checkEq "LongBranch ok" (SnapOk ()) (patchRelocation lbReloc lbCode 0x470000000000UL [| 0x470000000000UL; 0x470000100000UL |])
checkEq "LongBranch rel32" 0x0010001B (BitConverter.ToInt32(lbCode, 1))

// AddressOf (RIP-relative disp32)
let aoCode = Array.zeroCreate<byte> 16
let aoReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindAddressOf; SourceSeg = 0u; SourceOff = 3UL; TargetSeg = 0; TargetOff = 0x100UL }
checkEq "AddressOf ok" (SnapOk ()) (patchRelocation aoReloc aoCode 0x2000UL [| 0x2000UL |])
checkEq "AddressOf disp32" (0x100 - 7) (BitConverter.ToInt32(aoCode, 3))

// Imm64 (writes at SourceOff + 2)
let immCode = Array.zeroCreate<byte> 16
immCode.[0] <- 0x48uy; immCode.[1] <- 0xB8uy
let immReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindImm64; SourceSeg = 0u; SourceOff = 0UL; TargetSeg = 0; TargetOff = 0x40UL }
checkEq "Imm64 ok" (SnapOk ()) (patchRelocation immReloc immCode 0x480000000000UL [| 0x480000000000UL |])
checkEq "Imm64 value at +2" 0x480000000040UL (BitConverter.ToUInt64(immCode, 2))

// Legacy movabs (writes at SourceOff)
let legCode = Array.zeroCreate<byte> 16
let legReloc = { Kind = relocKindLegacyMovabs; SiteKind = siteKindImm64; SourceSeg = 0u; SourceOff = 2UL; TargetSeg = 0; TargetOff = 0x80UL }
checkEq "Legacy movabs ok" (SnapOk ()) (patchRelocation legReloc legCode 0x490000000000UL [| 0x490000000000UL |])
checkEq "Legacy movabs value at +0" 0x490000000080UL (BitConverter.ToUInt64(legCode, 2))

// Absolute target (TargetSeg = -1)
let absCode = Array.zeroCreate<byte> 16
let absReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindImm64; SourceSeg = 0u; SourceOff = 0UL; TargetSeg = -1; TargetOff = 0x530000400000UL }
checkEq "Absolute Imm64 ok" (SnapOk ()) (patchRelocation absReloc absCode 0x480000000000UL [| 0x480000000000UL |])
checkEq "Absolute Imm64 value" 0x530000400000UL (BitConverter.ToUInt64(absCode, 2))

// ============================================================================
// 4. Syscall trampoline generator
// ============================================================================
printfn "[test] 4. x86-64 syscall trampoline generator..."
let stub0 = emitSyscallTrampoline 0
checkEq "stub len" 8 stub0.Length
checkEq "stub0 bytes" [| 0xB8uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x0Fuy; 0x05uy; 0xC3uy |] stub0

let stub133 = emitSyscallTrampoline 133
checkEq "stub133 bytes" [| 0xB8uy; 0x85uy; 0x00uy; 0x00uy; 0x00uy; 0x0Fuy; 0x05uy; 0xC3uy |] stub133

let stubBig = emitSyscallTrampoline 0x12345678
checkEq "stubBig bytes" [| 0xB8uy; 0x78uy; 0x56uy; 0x34uy; 0x12uy; 0x0Fuy; 0x05uy; 0xC3uy |] stubBig

let libmStub4 = emitLibmSyscallTrampoline 4
checkEq "libm stub len" 23 libmStub4.Length
checkEq "libm stub4 bytes"
    [| 0x66uy; 0x48uy; 0x0Fuy; 0x7Euy; 0xC7uy
       0x66uy; 0x48uy; 0x0Fuy; 0x7Euy; 0xCEuy
       0xB8uy; 0x04uy; 0x00uy; 0x00uy; 0x00uy
       0x0Fuy; 0x05uy
       0x66uy; 0x48uy; 0x0Fuy; 0x6Euy; 0xC0uy
       0xC3uy |]
    libmStub4

let testSlots = [|
    { Key = "os:mprotect"; Slot = 0 }
    { Key = "libm:sin"; Slot = 4 }
    { Key = "managed:browser_engine_query"; Slot = 133 }
|]
let trampBase = 0x530000800000L
let page, mappings = buildTrampolinePage testSlots trampBase
checkEq "trampoline page aligned to 4096" 4096 page.Length
checkEq "trampoline mapping count" 3 mappings.Length
checkEq "mapping[0]" (0, trampBase) mappings.[0]
checkEq "mapping[1]" (4, trampBase + 8L) mappings.[1]
checkEq "mapping[2]" (133, trampBase + 32L) mappings.[2]
checkEq "libm stub embedded in page" libmStub4 page.[8..30]
checkEq "libm pad byte is INT3" 0xCCuy page.[31]
checkEq "page tail is INT3" 0xCCuy page.[40]
checkEq "page last byte is INT3" 0xCCuy page.[4095]

let emptyPage, emptyMappings = buildTrampolinePage [||] trampBase
checkEq "empty trampoline page 4096" 4096 emptyPage.Length
checkEq "empty trampoline mappings" 0 emptyMappings.Length
checkEq "empty page byte 0 INT3" 0xCCuy emptyPage.[0]

// ============================================================================
// 5. VmDispatcher routing
// ============================================================================
printfn "[test] 5. VmDispatcher routing..."
let mutable querySeen = (0L, 0L, 0L, 0L)
let mutable unimplSeen = []
let hooks = {
    EngineQuery = fun a0 a1 a2 a3 -> querySeen <- (a0, a1, a2, a3); 42L
    NowMs = fun () -> 123456789L
    FetchMessageChain = fun a0 a1 a2 a3 -> a0 + a1 + a2 + a3
    FetchBodyRetain = fun h -> h * 10L
    FetchBodyRelease = fun h -> h + 1L
    ReadGuestString = fun p -> if p = 777L then Some (Encoding.UTF8.GetBytes "hello") else None
    OnUnimplemented = fun sid k -> unimplSeen <- (sid, k) :: unimplSeen
}
let dispSlots = [|
    { Key = "managed:browser_engine_query"; Slot = 0 }
    { Key = "managed:browser_host_now_ms"; Slot = 1 }
    { Key = "managed:browser_buffer_from_string"; Slot = 2 }
    { Key = "managed:browser_buffer_length"; Slot = 3 }
    { Key = "managed:browser_buffer_u8"; Slot = 4 }
    { Key = "managed:browser_buffer_retain"; Slot = 5 }
    { Key = "managed:browser_buffer_slice"; Slot = 6 }
    { Key = "managed:browser_buffer_append"; Slot = 7 }
    { Key = "managed:browser_buffer_release"; Slot = 8 }
    { Key = "managed:browser_buffer_builder_begin"; Slot = 9 }
    { Key = "managed:browser_buffer_builder_code_unit"; Slot = 10 }
    { Key = "managed:browser_buffer_builder_byte"; Slot = 11 }
    { Key = "managed:browser_buffer_builder_commit"; Slot = 12 }
    { Key = "managed:browser_buffer_builder_abort"; Slot = 13 }
    { Key = "managed:browser_fetch_message_chain"; Slot = 14 }
    { Key = "managed:browser_fetch_body_retain"; Slot = 15 }
    { Key = "managed:browser_fetch_body_release"; Slot = 16 }
    { Key = "libm:sin"; Slot = 17 }
    { Key = "libm:cos"; Slot = 18 }
    { Key = "libm:tan"; Slot = 19 }
    { Key = "libm:atan2"; Slot = 20 }
    { Key = "libm:exp"; Slot = 21 }
    { Key = "libm:log"; Slot = 22 }
    { Key = "libm:pow"; Slot = 23 }
    { Key = "libm:sqrt"; Slot = 24 }
    { Key = "libm:floor"; Slot = 25 }
    { Key = "libm:ceil"; Slot = 26 }
    { Key = "libm:round"; Slot = 27 }
    { Key = "libm:fmod"; Slot = 28 }
    { Key = "managed:browser_rtc_create_peer_connection"; Slot = 29 }
|]
let d = createDispatcher hooks dispSlots

// Engine query
checkEq "engine_query ret" 42L (dispatchSyscall d 0 1L 2L 3L 4L)
checkEq "engine_query args" (1L, 2L, 3L, 4L) querySeen

// Clock
checkEq "now_ms" 123456789L (dispatchSyscall d 1 0L 0L 0L 0L)

// Buffer from string, length, u8, retain, slice, append, release
let h1 = dispatchSyscall d 2 777L 0L 0L 0L
check "from_string valid handle" (h1 > 0L)
checkEq "from_string invalid ptr" 0L (dispatchSyscall d 2 999L 0L 0L 0L)
checkEq "buffer_length" 5L (dispatchSyscall d 3 h1 0L 0L 0L)
checkEq "buffer_u8[0]='h'" (int64 'h') (dispatchSyscall d 4 h1 0L 0L 0L)
checkEq "buffer_u8[4]='o'" (int64 'o') (dispatchSyscall d 4 h1 4L 0L 0L)
checkEq "buffer_u8 oob" 0L (dispatchSyscall d 4 h1 99L 0L 0L)
checkEq "buffer_retain" 1L (dispatchSyscall d 5 h1 0L 0L 0L)
checkEq "buffer_release #1" 1L (dispatchSyscall d 8 h1 0L 0L 0L)
checkEq "buffer still alive after 1 release" 5L (dispatchSyscall d 3 h1 0L 0L 0L)

let hSlice = dispatchSyscall d 6 h1 1L 3L 0L // "ell"
checkEq "slice length" 3L (dispatchSyscall d 3 hSlice 0L 0L 0L)
checkEq "slice[0]='e'" (int64 'e') (dispatchSyscall d 4 hSlice 0L 0L 0L)

let hApp = dispatchSyscall d 7 h1 hSlice 0L 0L // "helloell"
checkEq "append length" 8L (dispatchSyscall d 3 hApp 0L 0L 0L)
checkEq "append[5]='e'" (int64 'e') (dispatchSyscall d 4 hApp 5L 0L 0L)

checkEq "buffer_release #2" 1L (dispatchSyscall d 8 h1 0L 0L 0L)
checkEq "buffer dead after 2nd release" 0L (dispatchSyscall d 3 h1 0L 0L 0L)
checkEq "double release returns 0" 0L (dispatchSyscall d 8 h1 0L 0L 0L)

// Buffer builder: ASCII + 2-byte UTF-8 (é = 0xE9) + raw byte + commit
let b1 = dispatchSyscall d 9 0L 0L 0L 0L
checkEq "builder code_unit 'A'" 1L (dispatchSyscall d 10 b1 (int64 'A') 0L 0L)
checkEq "builder code_unit 'é'" 1L (dispatchSyscall d 10 b1 0xE9L 0L 0L)
checkEq "builder byte 0xFF" 1L (dispatchSyscall d 11 b1 0xFFL 0L 0L)
let hBuilt = dispatchSyscall d 12 b1 0L 0L 0L
checkEq "built len (1 + 2 + 1)" 4L (dispatchSyscall d 3 hBuilt 0L 0L 0L)
checkEq "built[0]='A'" 65L (dispatchSyscall d 4 hBuilt 0L 0L 0L)
checkEq "built[1]=0xC3" 0xC3L (dispatchSyscall d 4 hBuilt 1L 0L 0L)
checkEq "built[2]=0xA9" 0xA9L (dispatchSyscall d 4 hBuilt 2L 0L 0L)
checkEq "built[3]=0xFF" 0xFFL (dispatchSyscall d 4 hBuilt 3L 0L 0L)
checkEq "builder double commit returns 0" 0L (dispatchSyscall d 12 b1 0L 0L 0L)

// Builder abort
let b2 = dispatchSyscall d 9 0L 0L 0L 0L
checkEq "builder abort ok" 1L (dispatchSyscall d 13 b2 0L 0L 0L)
checkEq "builder commit after abort = 0" 0L (dispatchSyscall d 12 b2 0L 0L 0L)

// Fetch hooks
checkEq "fetch_message_chain" 10L (dispatchSyscall d 14 1L 2L 3L 4L)
checkEq "fetch_body_retain" 70L (dispatchSyscall d 15 7L 0L 0L 0L)
checkEq "fetch_body_release" 8L (dispatchSyscall d 16 7L 0L 0L 0L)

// libm math
let d2b x = BitConverter.DoubleToInt64Bits x
let b2d b = BitConverter.Int64BitsToDouble b
checkNear "libm:sin(0.5)" (Math.Sin 0.5) (b2d (dispatchSyscall d 17 (d2b 0.5) 0L 0L 0L)) 1e-12
checkNear "libm:cos(0.5)" (Math.Cos 0.5) (b2d (dispatchSyscall d 18 (d2b 0.5) 0L 0L 0L)) 1e-12
checkNear "libm:tan(0.5)" (Math.Tan 0.5) (b2d (dispatchSyscall d 19 (d2b 0.5) 0L 0L 0L)) 1e-12
checkNear "libm:atan2(1,2)" (Math.Atan2(1.0, 2.0)) (b2d (dispatchSyscall d 20 (d2b 1.0) (d2b 2.0) 0L 0L)) 1e-12
checkNear "libm:exp(1.5)" (Math.Exp 1.5) (b2d (dispatchSyscall d 21 (d2b 1.5) 0L 0L 0L)) 1e-10
checkNear "libm:log(2.5)" (Math.Log 2.5) (b2d (dispatchSyscall d 22 (d2b 2.5) 0L 0L 0L)) 1e-10
checkNear "libm:pow(2,3.5)" (Math.Pow(2.0, 3.5)) (b2d (dispatchSyscall d 23 (d2b 2.0) (d2b 3.5) 0L 0L)) 1e-10
checkNear "libm:pow(-5,2)" 25.0 (b2d (dispatchSyscall d 23 (d2b -5.0) (d2b 2.0) 0L 0L)) 1e-12
checkNear "libm:pow(-2,3)" -8.0 (b2d (dispatchSyscall d 23 (d2b -2.0) (d2b 3.0) 0L 0L)) 1e-10
checkNear "libm:pow(-2,-2)" 0.25 (b2d (dispatchSyscall d 23 (d2b -2.0) (d2b -2.0) 0L 0L)) 1e-10
check "libm:pow(-2,0.5) is NaN" (Double.IsNaN (b2d (dispatchSyscall d 23 (d2b -2.0) (d2b 0.5) 0L 0L)))
checkNear "libm:pow(NaN,0)" 1.0 (b2d (dispatchSyscall d 23 (d2b Double.NaN) (d2b 0.0) 0L 0L)) 1e-12
checkNear "libm:sqrt(9.0)" (Math.Sqrt 9.0) (b2d (dispatchSyscall d 24 (d2b 9.0) 0L 0L 0L)) 1e-12
checkNear "libm:floor(-2.3)" (Math.Floor -2.3) (b2d (dispatchSyscall d 25 (d2b -2.3) 0L 0L 0L)) 1e-12
checkNear "libm:ceil(2.1)" (Math.Ceiling 2.1) (b2d (dispatchSyscall d 26 (d2b 2.1) 0L 0L 0L)) 1e-12
checkNear "libm:round(2.6)" (Math.Round 2.6) (b2d (dispatchSyscall d 27 (d2b 2.6) 0L 0L 0L)) 1e-12
checkNear "libm:fmod(5.5,2)" (5.5 % 2.0) (b2d (dispatchSyscall d 28 (d2b 5.5) (d2b 2.0) 0L 0L)) 1e-12

// Unimplemented & out-of-range slots fail safely
checkEq "unimpl RTC returns -1" -1L (dispatchSyscall d 29 0L 0L 0L 0L)
checkEq "unimpl count = 1" 1 d.UnimplementedCount
checkEq "oob slot returns -1" -1L (dispatchSyscall d 999 0L 0L 0L 0L)
checkEq "neg slot returns -1" -1L (dispatchSyscall d -1 0L 0L 0L 0L)
checkEq "unimpl count = 3" 3 d.UnimplementedCount
check "unimpl recorded last error" (d.LastError.Length > 0)
checkEq "unimpl callback count" 3 unimplSeen.Length

// ============================================================================
// 6. bootWithOps end-to-end (relocated base)
// ============================================================================
printfn "[test] 6. bootWithOps over mock VmHostOps..."
let mutable mappedRx = []
let mutable installedSlots = []
let mutable writtenBytes = []
let relocatedBase = 0x470000000000UL
let mockOps = {
    MapCodeRx = fun _pref code -> mappedRx <- (relocatedBase, code) :: mappedRx; SnapOk relocatedBase
    MapDataRw = fun pref _data -> SnapOk pref
    AllocTrampolinePage = fun _page -> SnapOk 0x530000900000UL
    InstallImportSlot = fun idx va -> installedSlots <- (idx, va) :: installedSlots; SnapOk ()
    ReadGuestBytes = fun _va _len -> SnapOk [||]
    WriteGuestBytes = fun va data -> writtenBytes <- (va, data) :: writtenBytes; SnapOk ()
    RunEntry = fun _entry a0 _a1 _a2 _a3 -> SnapOk a0
}
match bootWithOps mockOps valid15 0x530000800000L with
| SnapErr e -> check ("bootWithOps ok: " + e) false
| SnapOk booted ->
    checkEq "booted dispatchEntryVa relocated" (relocatedBase + 16UL) booted.DispatchEntryVa
    checkEq "booted trampolinePageVa" 0x530000900000UL booted.TrampolinePageVa
    checkEq "booted installed slots count" 3 installedSlots.Length
    checkEq "booted patched imm64 written" 1 writtenBytes.Length
    let (wva, wdata) = writtenBytes.[0]
    checkEq "patched write VA" relocatedBase wva
    checkEq "patched imm64 target" (relocatedBase + 16UL) (BitConverter.ToUInt64(wdata, 2))
    check "slot 0 installed at 0x530000900000" (List.exists (fun (i, va) -> i = 0 && va = 0x530000900000UL) installedSlots)

// ============================================================================
// 7. planVmLayout (synthetic v14/v15 + real 50.8 MB .snap)
// ============================================================================
printfn "[test] 7. planVmLayout..."
let private verifyRegions (label: string) (regions: MaterializedRegion[]) =
    check (label + " non-empty") (regions.Length > 0)
    for i = 0 to regions.Length - 1 do
        let r = regions.[i]
        check (sprintf "%s region[%d] page-aligned VA 0x%X" label i r.UserVa) (r.UserVa > 0L && r.UserVa % int64 pageSize = 0L)
        check (sprintf "%s region[%d] pages > 0 & len match" label i) (r.Pages > 0 && r.Bytes.Length = r.Pages * pageSize)
        if i > 0 then
            let prev = regions.[i - 1]
            let prevEnd = prev.UserVa + int64 prev.Bytes.Length
            check (sprintf "%s region[%d] non-overlapping (0x%X >= 0x%X)" label i r.UserVa prevEnd) (r.UserVa >= prevEnd)

let private findRegionAt (regions: MaterializedRegion[]) (va: int64) : MaterializedRegion option =
    regions |> Array.tryFind (fun r -> r.UserVa = va)

let private isInsideRx (regions: MaterializedRegion[]) (va: int64) : bool =
    regions |> Array.exists (fun r -> not r.Writable && va >= r.UserVa && va < r.UserVa + int64 r.Bytes.Length)

let planTrampVa = importSlotsTableBase - int64 pageSize
match parseSnapshot valid15 with
| SnapErr e -> check ("planVmLayout synth v15 parse: " + e) false
| SnapOk img15 ->
    // Reject bad trampoline base VAs
    match planVmLayout img15 0L with
    | SnapErr _ -> check "planVmLayout rejects zero trampVA" true
    | SnapOk _ -> check "planVmLayout rejects zero trampVA" false
    match planVmLayout img15 (planTrampVa + 16L) with
    | SnapErr _ -> check "planVmLayout rejects unaligned trampVA" true
    | SnapOk _ -> check "planVmLayout rejects unaligned trampVA" false
    match planVmLayout img15 importSlotsTableBase with
    | SnapErr _ -> check "planVmLayout rejects colliding trampVA" true
    | SnapOk _ -> check "planVmLayout rejects colliding trampVA" false

    match planVmLayout img15 planTrampVa with
    | SnapErr e -> check ("planVmLayout synth v15: " + e) false
    | SnapOk (regions, entryVa, mappings) ->
        verifyRegions "synth15" regions
        let expectedShimVa = planTrampVa - int64 pageSize
        checkEq "synth15 region count" 55 regions.Length
        checkEq "synth15 entryVa is entryShimVa" expectedShimVa entryVa
        check "synth15 entryVa inside RX entry shim" (isInsideRx regions entryVa)
        checkEq "synth15 mappings count" 3 mappings.Length
        match findRegionAt regions (int64 synthBase) with
        | Some r -> check "synth15 code seg is RX" (not r.Writable)
        | None -> check "synth15 code seg present" false
        match findRegionAt regions expectedShimVa with
        | Some r ->
            check "synth15 entry shim is RX" (not r.Writable)
            checkEq "synth15 entry shim 1 page" 1 r.Pages
            let expectedStackTop16 = runtimeStackBaseVa + int64 (runtimeStackPages * pageSize - 16)
            checkEq "synth15 stackTop16 16-byte aligned" 0L (expectedStackTop16 % 16L)
            checkEq "synth15 shim movabs rsp opcode" 0x48uy r.Bytes.[0]
            checkEq "synth15 shim movabs rsp mod" 0xBCuy r.Bytes.[1]
            checkEq "synth15 shim stackTop16" (uint64 expectedStackTop16) (BitConverter.ToUInt64(r.Bytes, 2))
            checkEq "synth15 shim xor rbp, rbp" [| 0x48uy; 0x31uy; 0xEDuy |] r.Bytes.[10..12]
            checkEq "synth15 shim movabs rdi opcode" 0x48uy r.Bytes.[13]
            checkEq "synth15 shim movabs rdi mod" 0xBFuy r.Bytes.[14]
            checkEq "synth15 shim rdi ctx" (uint64 runtimeContextBaseVa) (BitConverter.ToUInt64(r.Bytes, 15))
            // emitResetEntryCtx (114 bytes at [13..126]), then emitCall dispatchVa ([127..148]), emitYield ([149..158]), jmp rel32 ([159..163])
            checkEq "synth15 shim movabs rax opcode" 0x48uy r.Bytes.[137]
            checkEq "synth15 shim movabs rax mod" 0xB8uy r.Bytes.[138]
            checkEq "synth15 shim rax dispatchVa" (synthBase + 16UL) (BitConverter.ToUInt64(r.Bytes, 139))
            checkEq "synth15 shim call rax" [| 0xFFuy; 0xD0uy |] r.Bytes.[147..148]
            checkEq "synth15 shim mov rdi, rax" [| 0x48uy; 0x89uy; 0xC7uy |] r.Bytes.[149..151]
            checkEq "synth15 shim mov eax, 0xFFFF" [| 0xB8uy; 0xFFuy; 0xFFuy; 0x00uy; 0x00uy |] r.Bytes.[152..156]
            checkEq "synth15 shim syscall" [| 0x0Fuy; 0x05uy |] r.Bytes.[157..158]
            // With 1 installer thunk (quotelang-timer-install):
            // [13..158] Call 1 + Yield 1; [159..294] installer; loopStart = 295; [295..440] Call 2 + Yield 2; [441..445] jmp rel32 295
            checkEq "synth15 shim jmp rel32 opcode" 0xE9uy r.Bytes.[441]
            let jmpTarget = 446 + BitConverter.ToInt32(r.Bytes, 442)
            checkEq "synth15 shim jmp target is .loop (295)" 295 jmpTarget
            checkEq "synth15 shim tail INT3" 0xCCuy r.Bytes.[446]
        | None -> check "synth15 entry shim present" false
        match findRegionAt regions planTrampVa with
        | Some r ->
            check "synth15 trampoline page is RX" (not r.Writable)
            checkEq "synth15 trampoline 1 page" 1 r.Pages
        | None -> check "synth15 trampoline page present" false
        match findRegionAt regions importSlotsTableBase with
        | Some r ->
            check "synth15 importSlots table is RW" r.Writable
            for (slotIdx, stubVa) in mappings do
                checkEq (sprintf "synth15 slot[%d] table entry" slotIdx) (uint64 stubVa) (BitConverter.ToUInt64(r.Bytes, slotIdx * 8))
        | None -> check "synth15 importSlots table present" false
        match findRegionAt regions runtimeContextBaseVa with
        | Some r ->
            check "synth15 context is RW" r.Writable
            checkEq "synth15 context byte 0" 9uy r.Bytes.[0]
        | None -> check "synth15 context present" false
        match findRegionAt regions 0x500000001000L with
        | Some r ->
            check "synth15 heap is RW" r.Writable
            checkEq "synth15 heap payload at 0x620" 0xDEuy r.Bytes.[0x620]
            checkEq "synth15 heap payload at 0x623" 0xEFuy r.Bytes.[0x623]
            // OldGen is expanded to >= 16 MiB, so perm at +0x1000 merges into the heap region.
            checkEq "synth15 merged perm payload at 0x1620" 3uy r.Bytes.[0x1620]
        | None -> check "synth15 heap present" false
        check "synth15 nursery shifted RW at 0x500001001000" (findRegionAt regions 0x500001001000L |> Option.exists (fun r -> r.Writable && r.Pages = 2 * runtimeNurseryPages))
        check "synth15 stack RW" (findRegionAt regions runtimeStackBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = runtimeStackPages))
        check "synth15 FuncTable RW" (findRegionAt regions runtimeFuncTableBaseVa |> Option.exists (fun r -> r.Writable))
        check "synth15 FuncTableMeta RW" (findRegionAt regions runtimeFuncTableMetaBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = 1))
        match findRegionAt regions execIntervalCountBaseVa with
        | Some r ->
            check "synth15 execIntervalCount is RW 1 page" (r.Writable && r.Pages = 1)
            checkEq "synth15 execIntervalCount = 3" 3L (BitConverter.ToInt64(r.Bytes, 0))
        | None -> check "synth15 execIntervalCount present" false
        match findRegionAt regions execIntervalTableBaseVa with
        | Some r ->
            check "synth15 execIntervalTable is RW 1 page" (r.Writable && r.Pages = 1)
            checkEq "synth15 interval[0] start" (int64 synthBase) (BitConverter.ToInt64(r.Bytes, 0))
            checkEq "synth15 interval[0] end" (int64 synthBase + 64L) (BitConverter.ToInt64(r.Bytes, 8))
            checkEq "synth15 interval[1] start (shim)" expectedShimVa (BitConverter.ToInt64(r.Bytes, 16))
            checkEq "synth15 interval[1] end (shim)" (expectedShimVa + int64 pageSize) (BitConverter.ToInt64(r.Bytes, 24))
            checkEq "synth15 interval[2] start (tramp)" planTrampVa (BitConverter.ToInt64(r.Bytes, 32))
            checkEq "synth15 interval[2] end (tramp)" (planTrampVa + int64 pageSize) (BitConverter.ToInt64(r.Bytes, 40))
        | None -> check "synth15 execIntervalTable present" false
        check "synth15 ShapeTable RW" (findRegionAt regions runtimeShapeTableBaseVa |> Option.exists (fun r -> r.Writable))
        check "synth15 ValidityCells RW" (findRegionAt regions runtimeValidityCellsBaseVa |> Option.exists (fun r -> r.Writable))
        check "synth15 CardTable RW" (findRegionAt regions runtimeCardTableBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = runtimeCardTablePages))
        check "synth15 CardSummary RW" (findRegionAt regions runtimeCardSummaryBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = runtimeCardSummaryPages))

match parseSnapshot valid14 with
| SnapErr e -> check ("planVmLayout synth v14 parse: " + e) false
| SnapOk img14 ->
    match planVmLayout img14 planTrampVa with
    | SnapErr e -> check ("planVmLayout synth v14: " + e) false
    | SnapOk (regions, entryVa, mappings) ->
        verifyRegions "synth14" regions
        checkEq "synth14 region count (no RuntimeExt)" 5 regions.Length
        checkEq "synth14 execIntervalCount = 2" 2L (findRegionAt regions execIntervalCountBaseVa |> Option.map (fun r -> BitConverter.ToInt64(r.Bytes, 0)) |> Option.defaultValue -1L)
        check "synth14 execIntervalTable present RW" (findRegionAt regions execIntervalTableBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = 1))
        checkEq "synth14 entryVa = 0" 0L entryVa
        checkEq "synth14 mappings count" 3 mappings.Length

// ============================================================================
// 8. encodeStaticOracleRequest & exportRvm1Pack (synthetic + real .snap)
// ============================================================================
printfn "[test] 8. encodeStaticOracleRequest & exportRvm1Pack..."
let oracleHtml = "<p>hello rbt-os</p>"
let oracleCss = "p { color: red; }"
let req = encodeStaticOracleRequest oracleHtml oracleCss 200 100
checkEq "oracle req len" (1 + 4 + 4 + 4 + oracleHtml.Length * 2 + 4 + oracleCss.Length * 2) req.Length
checkEq "oracle req tag" 0uy req.[0]
checkEq "oracle req width" 200 (BitConverter.ToInt32(req, 1))
checkEq "oracle req height" 100 (BitConverter.ToInt32(req, 5))
let htmlLen = BitConverter.ToInt32(req, 9)
checkEq "oracle req html len" oracleHtml.Length htmlLen
checkEq "oracle req html text" oracleHtml (Encoding.Unicode.GetString(req, 13, htmlLen * 2))
let cssOff = 13 + htmlLen * 2
let cssLen = BitConverter.ToInt32(req, cssOff)
checkEq "oracle req css len" oracleCss.Length cssLen
checkEq "oracle req css text" oracleCss (Encoding.Unicode.GetString(req, cssOff + 4, cssLen * 2))

// Non-ASCII UTF-16 LE check
let reqUni = encodeStaticOracleRequest "<p>é</p>" "" 10 20
checkEq "oracle unicode html len" 8 (BitConverter.ToInt32(reqUni, 9))
checkEq "oracle unicode html text" "<p>é</p>" (Encoding.Unicode.GetString(reqUni, 13, 16))

// OpenDocument (op=1): byte(1) | str(url) | str(html) | f64(w) | f64(h) | f64(scale)
let openUrl = "https://example.test/page"
let openHtml = "<h1>Hi é</h1>"
let openReq = encodeOpenDocument openUrl openHtml 800.0 600.0 1.5
checkEq "open doc len" (1 + 4 + openUrl.Length * 2 + 4 + openHtml.Length * 2 + 24) openReq.Length
checkEq "open doc tag" 1uy openReq.[0]
let oUrlLen = BitConverter.ToInt32(openReq, 1)
checkEq "open doc url len" openUrl.Length oUrlLen
checkEq "open doc url text" openUrl (Encoding.Unicode.GetString(openReq, 5, oUrlLen * 2))
let oHtmlOff = 5 + oUrlLen * 2
let oHtmlLen = BitConverter.ToInt32(openReq, oHtmlOff)
checkEq "open doc html len" openHtml.Length oHtmlLen
checkEq "open doc html text" openHtml (Encoding.Unicode.GetString(openReq, oHtmlOff + 4, oHtmlLen * 2))
let oFloatOff = oHtmlOff + 4 + oHtmlLen * 2
checkEq "open doc width" 800.0 (BitConverter.ToDouble(openReq, oFloatOff))
checkEq "open doc height" 600.0 (BitConverter.ToDouble(openReq, oFloatOff + 8))
checkEq "open doc scale" 1.5 (BitConverter.ToDouble(openReq, oFloatOff + 16))

// RenderFrame (op=2): byte(2) | f64(w) | f64(h) | f64(scale) | f64(scrollX) | f64(scrollY)
let rfReq = encodeRenderFrame 1024.0 768.0 2.0 12.5 48.25
checkEq "render frame len" 41 rfReq.Length
checkEq "render frame tag" 2uy rfReq.[0]
checkEq "render frame width" 1024.0 (BitConverter.ToDouble(rfReq, 1))
checkEq "render frame height" 768.0 (BitConverter.ToDouble(rfReq, 9))
checkEq "render frame scale" 2.0 (BitConverter.ToDouble(rfReq, 17))
checkEq "render frame scrollX" 12.5 (BitConverter.ToDouble(rfReq, 25))
checkEq "render frame scrollY" 48.25 (BitConverter.ToDouble(rfReq, 33))

// Close (op=3) and Turn (op=6)
checkEq "close doc bytes" [| 3uy |] (encodeCloseDocument ())
checkEq "turn bytes" [| 6uy |] (encodeTurn ())

let private verifyRvm1 (label: string) (pack: byte[]) (expRegions: MaterializedRegion[]) (expEntryVa: int64) (expStackVa: int64) (expSlots: SnapImportSlot[]) (expInput: byte[]) =
    check (label + " magic RVM1") (pack.Length >= 28 && Encoding.ASCII.GetString(pack, 0, 4) = "RVM1")
    checkEq (label + " version") 1u (BitConverter.ToUInt32(pack, 4))
    checkEq (label + " entryVa") expEntryVa (BitConverter.ToInt64(pack, 8))
    checkEq (label + " stackVa") expStackVa (BitConverter.ToInt64(pack, 16))
    let rc = int (BitConverter.ToUInt32(pack, 24))
    checkEq (label + " regionCount") expRegions.Length rc
    let mutable off = 28
    for i = 0 to rc - 1 do
        let r = expRegions.[i]
        let va = BitConverter.ToInt64(pack, off)
        let pages = BitConverter.ToInt32(pack, off + 8)
        let flags = BitConverter.ToInt32(pack, off + 12)
        let dlen = BitConverter.ToInt32(pack, off + 16)
        off <- off + 20
        checkEq (sprintf "%s r[%d] va" label i) r.UserVa va
        checkEq (sprintf "%s r[%d] pages" label i) r.Pages pages
        checkEq (sprintf "%s r[%d] flags" label i) (if r.Writable then 1 else 0) flags
        check (sprintf "%s r[%d] dlen bounds" label i) (dlen >= 0 && dlen <= pages * pageSize)
        if dlen > 0 then
            check (sprintf "%s r[%d] trimmed last byte nonzero" label i) (pack.[off + dlen - 1] <> 0uy)
            checkEq (sprintf "%s r[%d] byte[0]" label i) r.Bytes.[0] pack.[off]
            off <- off + dlen
        else
            check (sprintf "%s r[%d] all-zero data" label i) (Array.forall ((=) 0uy) r.Bytes)
    let sc = int (BitConverter.ToUInt32(pack, off))
    off <- off + 4
    checkEq (label + " slotCount") expSlots.Length sc
    for i = 0 to sc - 1 do
        let sid = BitConverter.ToInt32(pack, off)
        let klen = BitConverter.ToInt32(pack, off + 4)
        off <- off + 8
        let key = Encoding.UTF8.GetString(pack, off, klen)
        off <- off + klen
        checkEq (sprintf "%s slot[%d] id" label i) expSlots.[i].Slot sid
        checkEq (sprintf "%s slot[%d] key" label i) expSlots.[i].Key key
    let inLen = BitConverter.ToInt32(pack, off)
    off <- off + 4
    checkEq (label + " inputLen") expInput.Length inLen
    let gotInput = Array.zeroCreate<byte> inLen
    Buffer.BlockCopy(pack, off, gotInput, 0, inLen)
    off <- off + inLen
    checkEq (label + " input bytes") expInput gotInput
    checkEq (label + " exact pack length") pack.Length off

match parseSnapshot valid15 with
| SnapOk img15 ->
    match planVmLayout img15 planTrampVa with
    | SnapOk (regs, entryVa, _) ->
        let pack = exportRvm1Pack regs entryVa runtimeStackBaseVa img15.ImportSlots req
        verifyRvm1 "synth15-rvm1" pack regs entryVa runtimeStackBaseVa img15.ImportSlots req
    | SnapErr e -> check ("synth15 rvm1 plan: " + e) false
| SnapErr e -> check ("synth15 rvm1 parse: " + e) false

let realDispatchSnapPath = "/home/dave/Dev/browser/app/bin/Debug/net10.0/js-runtime-blv4.fsharp+javascript.snap"
if File.Exists realDispatchSnapPath then
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let bytes = File.ReadAllBytes realDispatchSnapPath
    match parseSnapshot bytes with
    | SnapErr e -> check ("real planVmLayout parse: " + e) false
    | SnapOk img ->
        match planVmLayout img planTrampVa with
        | SnapErr e -> check ("real planVmLayout: " + e) false
        | SnapOk (regions, entryVa, mappings) ->
            sw.Stop()
            printfn "  [layout] %d regions planned in %dms (entryShimVa=0x%X, stackVa=0x%X, slots=%d):"
                regions.Length sw.ElapsedMilliseconds entryVa runtimeStackBaseVa mappings.Length
            for r in regions do
                printfn "    VA=0x%012X pages=%5d %s bytes=%d" r.UserVa r.Pages (if r.Writable then "RW" else "RX") r.Bytes.Length
            verifyRegions "real" regions
            let expectedShimVa = planTrampVa - int64 pageSize
            checkEq "real region count" 56 regions.Length
            checkEq "real entryVa is entryShimVa" expectedShimVa entryVa
            check "real entryVa inside RX entry shim" (isInsideRx regions entryVa)
            checkEq "real trampoline slot count" 134 mappings.Length
            match findRegionAt regions runtimeStackBaseVa with
            | Some r ->
                check "real stack is RW" r.Writable
                checkEq "real stack pages" runtimeStackPages r.Pages
            | None -> check "real stack present" false
            match findRegionAt regions runtimeNurseryBaseVa with
            | Some r ->
                check "real nursery is RW" r.Writable
                checkEq "real nursery pages" (2 * runtimeNurseryPages) r.Pages
            | None -> check "real nursery present" false
            match findRegionAt regions expectedShimVa with
            | Some r ->
                check "real entry shim is RX" (not r.Writable)
                let expectedStackTop16 = runtimeStackBaseVa + int64 (runtimeStackPages * pageSize - 16)
                checkEq "real shim stackTop16" (uint64 expectedStackTop16) (BitConverter.ToUInt64(r.Bytes, 2))
                checkEq "real shim xor rbp, rbp" [| 0x48uy; 0x31uy; 0xEDuy |] r.Bytes.[10..12]
                checkEq "real shim ctx" (uint64 runtimeContextBaseVa) (BitConverter.ToUInt64(r.Bytes, 15))
                match findThunk img engineDispatchLabel with
                | Some t -> checkEq "real shim dispatchVa" t.EntryValue (BitConverter.ToUInt64(r.Bytes, 139))
                | None -> check "real dispatch thunk found" false
                checkEq "real shim syscall 0xFFFF" [| 0xB8uy; 0xFFuy; 0xFFuy; 0x00uy; 0x00uy; 0x0Fuy; 0x05uy |] r.Bytes.[152..158]
                // Looping shim with 5 installers: loopStart = 13 + 136 + 10 + 5*136 = 839; jmp at 839+136+10 = 985
                checkEq "real shim jmp rel32 opcode" 0xE9uy r.Bytes.[985]
                checkEq "real shim jmp target is .loop (839)" 839 (990 + BitConverter.ToInt32(r.Bytes, 986))
            | None -> check "real entry shim present" false
            match findRegionAt regions planTrampVa with
            | Some r ->
                check "real trampoline page is RX" (not r.Writable)
                for (_, stubVa) in mappings do
                    check "real stubVa inside trampoline page" (stubVa >= r.UserVa && stubVa < r.UserVa + int64 r.Bytes.Length)
            | None -> check "real trampoline page present" false
            match findRegionAt regions importSlotsTableBase with
            | Some r ->
                check "real importSlots table is RW" r.Writable
                checkEq "real importSlots table 1 page" 1 r.Pages
                for (slotIdx, stubVa) in mappings do
                    checkEq (sprintf "real slot[%d] pointer" slotIdx) (uint64 stubVa) (BitConverter.ToUInt64(r.Bytes, slotIdx * 8))
            | None -> check "real importSlots table present" false
            match findRegionAt regions runtimeContextBaseVa with
            | Some r ->
                check "real context is RW" r.Writable
                checkEq "real context AllocPtr" (uint64 (runtimeNurseryBaseVa + 8L)) (BitConverter.ToUInt64(r.Bytes, 0))
                checkEq "real context AllocEnd" (uint64 (runtimeNurseryBaseVa + runtimeNurserySize - runtimeNurseryReserve)) (BitConverter.ToUInt64(r.Bytes, 8))
                checkEq "real context ShapeTableBase" (uint64 runtimeShapeTableBaseVa) (BitConverter.ToUInt64(r.Bytes, 16))
                checkEq "real context CardTableBase" (uint64 runtimeCardTableBaseVa) (BitConverter.ToUInt64(r.Bytes, 40))
                checkEq "real context HeapBase" (uint64 runtimeHeapBaseVa) (BitConverter.ToUInt64(r.Bytes, 48))
                checkEq "real context YoungFromBase" (uint64 runtimeNurseryBaseVa) (BitConverter.ToUInt64(r.Bytes, 64))
                checkEq "real context YoungToBase" (uint64 (runtimeNurseryBaseVa + runtimeNurserySize)) (BitConverter.ToUInt64(r.Bytes, 72))
                checkEq "real context YoungSize" (uint64 runtimeNurserySize) (BitConverter.ToUInt64(r.Bytes, 80))
                checkEq "real context ExceptionHandlerChain" 0UL (BitConverter.ToUInt64(r.Bytes, 112))
                checkEq "real context ValidityCellBase" (uint64 runtimeValidityCellsBaseVa) (BitConverter.ToUInt64(r.Bytes, 144))
                checkEq "real context EntryRBP" 0UL (BitConverter.ToUInt64(r.Bytes, 168))
                checkEq "real context ConsoleOutputBase" 0x5600C2000000UL (BitConverter.ToUInt64(r.Bytes, 176))
                let mutable staleHostPtrs = 0
                for off = 0 to r.Bytes.Length - 8 do
                    if off % 8 = 0 then
                        let v = BitConverter.ToUInt64(r.Bytes, off)
                        if v >= 0x700000000000UL && v <= 0x7FFFFFFFFFFFUL then
                            staleHostPtrs <- staleHostPtrs + 1
                checkEq "real context has zero stale Linux 0x7xxx pointers" 0 staleHostPtrs
                checkEq "real context ConsoleOutputPos" 0UL (BitConverter.ToUInt64(r.Bytes, 184))
                checkEq "real context NativeRootTableBase" 0UL (BitConverter.ToUInt64(r.Bytes, 360))
                checkEq "real context NativeRootCount" 0UL (BitConverter.ToUInt64(r.Bytes, 368))
                checkEq "real context CardSummaryBase" (uint64 runtimeCardSummaryBaseVa) (BitConverter.ToUInt64(r.Bytes, 376))
                checkEq "real context ValidityCellLimit" 1048576UL (BitConverter.ToUInt64(r.Bytes, 560))
                checkEq "real context StackLimit" (uint64 (runtimeStackBaseVa + runtimeStackGuardBytes)) (BitConverter.ToUInt64(r.Bytes, 576))
                checkEq "real context GcYoungSurvivorEnd" (uint64 (runtimeNurseryBaseVa + 8L)) (BitConverter.ToUInt64(r.Bytes, 584))
                checkEq "real context CurrentBaselineSite" -1L (BitConverter.ToInt64(r.Bytes, 904))
                checkEq "real context GcObjectBitsBase" 0x5600C0000000UL (BitConverter.ToUInt64(r.Bytes, 1448))
                checkEq "real context GcObjectCoverBase" 0x5600C1000000UL (BitConverter.ToUInt64(r.Bytes, 1456))
            | None -> check "real context present" false
            check "real heap old-space RW at 0x500008000000" (findRegionAt regions 0x500008000000L |> Option.exists (fun r -> r.Writable && r.Pages = 4096))
            check "real permanent RW at 0x50007A800000" (findRegionAt regions 0x50007A800000L |> Option.exists (fun r -> r.Writable && r.Pages = 185))
            check "real FuncTable RW at 0x520000000000" (findRegionAt regions runtimeFuncTableBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = 17))
            check "real FuncTableMeta RW at 0x528000000000" (findRegionAt regions runtimeFuncTableMetaBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = 33))
            match findRegionAt regions execIntervalCountBaseVa with
            | Some r ->
                check "real execIntervalCount RW 1 page" (r.Writable && r.Pages = 1)
                checkEq "real execIntervalCount = 3" 3L (BitConverter.ToInt64(r.Bytes, 0))
            | None -> check "real execIntervalCount present" false
            match findRegionAt regions execIntervalTableBaseVa with
            | Some r ->
                check "real execIntervalTable RW 1 page" (r.Writable && r.Pages = 1)
                checkEq "real interval[0] start" (int64 img.Segments.[0].ExecBase) (BitConverter.ToInt64(r.Bytes, 0))
                checkEq "real interval[0] end" (int64 img.Segments.[0].ExecBase + int64 img.Segments.[0].Code.Length) (BitConverter.ToInt64(r.Bytes, 8))
                checkEq "real interval[1] start (shim)" expectedShimVa (BitConverter.ToInt64(r.Bytes, 16))
                checkEq "real interval[1] end (shim)" (expectedShimVa + int64 pageSize) (BitConverter.ToInt64(r.Bytes, 24))
                checkEq "real interval[2] start (tramp)" planTrampVa (BitConverter.ToInt64(r.Bytes, 32))
                checkEq "real interval[2] end (tramp)" (planTrampVa + int64 pageSize) (BitConverter.ToInt64(r.Bytes, 40))
            | None -> check "real execIntervalTable present" false
            check "real ShapeTable RW at 0x540000000000" (findRegionAt regions runtimeShapeTableBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = 2048))
            check "real ValidityCells RW at 0x550000000000" (findRegionAt regions runtimeValidityCellsBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = 256))
            check "real CardTable RW at 0x550001000000" (findRegionAt regions runtimeCardTableBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = runtimeCardTablePages))
            check "real CardSummary RW at 0x550001400000" (findRegionAt regions runtimeCardSummaryBaseVa |> Option.exists (fun r -> r.Writable && r.Pages = runtimeCardSummaryPages))
            // Export RVM1 round-trip on the real snapshot!
            let realPack = exportRvm1Pack regions entryVa runtimeStackBaseVa img.ImportSlots req
            printfn "  [rvm1] real pack exported: %d bytes (%.2f MB)" realPack.Length (float realPack.Length / 1048576.0)
            verifyRvm1 "real-rvm1" realPack regions entryVa runtimeStackBaseVa img.ImportSlots req
else
    printfn "  [skip] missing %s" realDispatchSnapPath

printfn "=== SnapshotLoaderTests: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1
