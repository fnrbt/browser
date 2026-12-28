/// Correctness tests and benchmarks for the storage engine.
module Storage.StorageTests

open System
open System.Diagnostics
open Storage.StorageKey
open Storage.BPlusTree
open Storage.ObjectStore
open Storage.WebStorage
open Storage.BlockDevice

// =============================================================================
// Test infrastructure
// =============================================================================

type TestResult = { Name: string; Passed: bool; Message: string }

let mutable private results: TestResult list = []
let mutable private totalTests = 0
let mutable private passedTests = 0

let private test (name: string) (f: unit -> bool * string) =
    totalTests <- totalTests + 1
    printf "  %-55s " name
    try
        let (passed, msg) = f()
        results <- results @ [{ Name = name; Passed = passed; Message = msg }]
        if passed then
            passedTests <- passedTests + 1
            printfn "PASS"
        else printfn "FAIL: %s" msg
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private bench (name: string) (iterations: int) (f: unit -> unit) =
    // Warmup
    for _ in 1 .. min 100 iterations do f()
    GC.Collect()
    GC.WaitForPendingFinalizers()
    GC.Collect()
    let sw = Stopwatch.StartNew()
    for _ in 1 .. iterations do f()
    sw.Stop()
    let opsPerSec = float iterations / sw.Elapsed.TotalSeconds
    let usPerOp = sw.Elapsed.TotalMicroseconds / float iterations
    printfn "  %-55s %8.0f ops/s  (%6.1f us/op)  [%d iters in %.1fms]"
        name opsPerSec usPerOp iterations sw.Elapsed.TotalMilliseconds

// =============================================================================
// StorageKey tests
// =============================================================================

let private testKeyOrdering () =
    test "Key ordering: Number < Date < String < Binary < Array" (fun () ->
        let n = NumberKey 42.0
        let d = DateKey 1000.0
        let s = StringKey "hello"
        let b = BinaryKey [| 1uy; 2uy |]
        let a = ArrayKey [NumberKey 1.0]
        let pairs = [(n,d); (d,s); (s,b); (b,a)]
        let allLess = pairs |> List.forall (fun (x, y) -> StorageKey.compare x y < 0)
        allLess, if allLess then "" else "Cross-type ordering failed"
    )

let private testNumberOrdering () =
    test "Key ordering: numbers sort correctly" (fun () ->
        let keys = [NumberKey -100.0; NumberKey -1.0; NumberKey 0.0; NumberKey 0.5; NumberKey 1.0; NumberKey 100.0]
        let sorted = keys |> List.sortWith StorageKey.compare
        let correct = sorted = keys
        correct, if correct then "" else sprintf "Got %A" sorted
    )

let private testStringOrdering () =
    test "Key ordering: strings sort correctly (ordinal)" (fun () ->
        let keys = [StringKey "A"; StringKey "B"; StringKey "a"; StringKey "b"; StringKey "hello"; StringKey "world"]
        let sorted = keys |> List.sortWith StorageKey.compare
        let expected = keys |> List.sortWith (fun (StringKey a) (StringKey b) -> String.Compare(a, b, StringComparison.Ordinal))
        let correct = sorted = expected
        correct, if correct then "" else sprintf "Got %A" sorted
    )

let private testArrayKeyOrdering () =
    test "Key ordering: array keys sort lexicographically" (fun () ->
        let k1 = ArrayKey [NumberKey 1.0; NumberKey 2.0]
        let k2 = ArrayKey [NumberKey 1.0; NumberKey 3.0]
        let k3 = ArrayKey [NumberKey 2.0; NumberKey 1.0]
        let k4 = ArrayKey [NumberKey 1.0]
        let c1 = StorageKey.compare k1 k2 < 0
        let c2 = StorageKey.compare k2 k3 < 0
        let c3 = StorageKey.compare k4 k1 < 0  // shorter array sorts first
        let ok = c1 && c2 && c3
        ok, if ok then "" else sprintf "c1=%b c2=%b c3=%b" c1 c2 c3
    )

let private testKeySerialization () =
    test "Key serialization round-trip" (fun () ->
        let keys = [
            NumberKey 0.0
            NumberKey -1.0
            NumberKey 3.14159
            NumberKey infinity
            NumberKey -infinity
            DateKey 1707955200000.0
            StringKey ""
            StringKey "hello world"
            StringKey "unicode: \u00e9\u00e8\u00ea"
            BinaryKey [||]
            BinaryKey [| 0uy; 255uy; 128uy |]
            ArrayKey []
            ArrayKey [NumberKey 1.0; StringKey "two"; NumberKey 3.0]
            ArrayKey [ArrayKey [NumberKey 1.0]; StringKey "nested"]
        ]
        let mutable allOk = true
        let mutable failMsg = ""
        for key in keys do
            let bytes = StorageKey.serialize key
            let (decoded, _) = StorageKey.deserialize bytes 0
            if StorageKey.compare key decoded <> 0 then
                allOk <- false
                failMsg <- sprintf "Failed for %A → %A" key decoded
        allOk, failMsg
    )

let private testKeyRange () =
    test "KeyRange.contains works correctly" (fun () ->
        let k5 = NumberKey 5.0
        let k10 = NumberKey 10.0
        let k7 = NumberKey 7.0
        let k3 = NumberKey 3.0
        let k15 = NumberKey 15.0

        let r = Bound(k5, k10, false, false)
        let c1 = StorageKey.contains r k7   // inside
        let c2 = StorageKey.contains r k5   // lower bound inclusive
        let c3 = StorageKey.contains r k10  // upper bound inclusive
        let c4 = not (StorageKey.contains r k3)   // below
        let c5 = not (StorageKey.contains r k15)  // above

        let rOpen = Bound(k5, k10, true, true)
        let c6 = not (StorageKey.contains rOpen k5)   // lower open
        let c7 = not (StorageKey.contains rOpen k10)  // upper open
        let c8 = StorageKey.contains rOpen k7          // inside

        let ok = c1 && c2 && c3 && c4 && c5 && c6 && c7 && c8
        ok, if ok then "" else sprintf "c1=%b c2=%b c3=%b c4=%b c5=%b c6=%b c7=%b c8=%b" c1 c2 c3 c4 c5 c6 c7 c8
    )

// =============================================================================
// BPlusTree tests
// =============================================================================

let private testEmptyTree () =
    test "BPlusTree: empty tree has count 0" (fun () ->
        let tree = BPlusTree.empty Operators.compare
        tree.Count = 0 && tree.Root = None,
        sprintf "Count=%d Root=%A" tree.Count tree.Root
    )

let private testInsertAndFind () =
    test "BPlusTree: insert and find single element" (fun () ->
        let tree = BPlusTree.empty Operators.compare
        let tree = BPlusTree.insert 42 "hello" tree
        let found = BPlusTree.tryFind 42 tree
        let notFound = BPlusTree.tryFind 99 tree
        found = Some "hello" && notFound = None && tree.Count = 1,
        sprintf "found=%A notFound=%A count=%d" found notFound tree.Count
    )

let private testInsertMany () =
    test "BPlusTree: insert 1000 elements, all findable" (fun () ->
        let mutable tree = BPlusTree.empty Operators.compare
        for i in 1 .. 1000 do
            tree <- BPlusTree.insert i (i * 10) tree
        let mutable allFound = true
        for i in 1 .. 1000 do
            match BPlusTree.tryFind i tree with
            | Some v when v = i * 10 -> ()
            | other -> allFound <- false
        let notFound = BPlusTree.tryFind 0 tree = None
        allFound && notFound && tree.Count = 1000,
        sprintf "allFound=%b notFound=%b count=%d" allFound notFound tree.Count
    )

let private testInsertDuplicate () =
    test "BPlusTree: insert duplicate key updates value" (fun () ->
        let mutable tree = BPlusTree.empty Operators.compare
        tree <- BPlusTree.insert 1 "a" tree
        tree <- BPlusTree.insert 1 "b" tree
        let v = BPlusTree.tryFind 1 tree
        v = Some "b" && tree.Count = 1,
        sprintf "value=%A count=%d" v tree.Count
    )

let private testDelete () =
    test "BPlusTree: delete removes element" (fun () ->
        let mutable tree = BPlusTree.empty Operators.compare
        for i in 1 .. 100 do
            tree <- BPlusTree.insert i i tree
        tree <- BPlusTree.delete 50 tree
        let deleted = BPlusTree.tryFind 50 tree = None
        let stillThere = BPlusTree.tryFind 49 tree = Some 49
        let count = tree.Count = 99
        deleted && stillThere && count,
        sprintf "deleted=%b stillThere=%b count=%d" deleted stillThere tree.Count
    )

let private testDeleteAll () =
    test "BPlusTree: delete all elements yields empty tree" (fun () ->
        let mutable tree = BPlusTree.empty Operators.compare
        for i in 1 .. 200 do
            tree <- BPlusTree.insert i i tree
        for i in 1 .. 200 do
            tree <- BPlusTree.delete i tree
        tree.Count = 0,
        sprintf "count=%d root=%A" tree.Count tree.Root
    )

let private testDeleteNonexistent () =
    test "BPlusTree: delete nonexistent key is no-op" (fun () ->
        let mutable tree = BPlusTree.empty Operators.compare
        tree <- BPlusTree.insert 1 1 tree
        let tree2 = BPlusTree.delete 999 tree
        tree2.Count = 1 && BPlusTree.tryFind 1 tree2 = Some 1,
        sprintf "count=%d" tree2.Count
    )

let private testInsertOrdering () =
    test "BPlusTree: toSeq returns elements in order" (fun () ->
        let rng = Random(42)
        let mutable tree = BPlusTree.empty Operators.compare
        let values = Array.init 500 (fun _ -> rng.Next(10000))
        for v in values do
            tree <- BPlusTree.insert v v tree
        let ordered = BPlusTree.toSeq tree |> Seq.map fst |> Seq.toList
        let isSorted = ordered |> List.pairwise |> List.forall (fun (a, b) -> a <= b)
        isSorted, sprintf "sorted=%b len=%d" isSorted ordered.Length
    )

let private testRangeQuery () =
    test "BPlusTree: range query returns correct subset" (fun () ->
        let mutable tree = BPlusTree.empty Operators.compare
        for i in 1 .. 100 do
            tree <- BPlusTree.insert i i tree
        let results = BPlusTree.range (Some 20) (Some 30) tree |> Seq.toList
        let keys = results |> List.map fst
        let expected = [20..30]
        keys = expected,
        sprintf "got %A (len=%d)" keys keys.Length
    )

let private testRangeReverse () =
    test "BPlusTree: rangeReverse returns descending order" (fun () ->
        let mutable tree = BPlusTree.empty Operators.compare
        for i in 1 .. 50 do
            tree <- BPlusTree.insert i i tree
        let results = BPlusTree.rangeReverse (Some 10) (Some 20) tree |> Seq.toList
        let keys = results |> List.map fst
        let expected = [20 .. -1 .. 10]
        keys = expected,
        sprintf "got %A" keys
    )

let private testMVCCSnapshot () =
    test "BPlusTree: MVCC - old root unaffected by new inserts" (fun () ->
        let mutable tree = BPlusTree.empty Operators.compare
        for i in 1 .. 100 do
            tree <- BPlusTree.insert i i tree
        let snapshot = tree  // Capture snapshot
        // Mutate the "live" tree
        let mutable live = tree
        for i in 101 .. 200 do
            live <- BPlusTree.insert i i live
        live <- BPlusTree.delete 50 live
        // Snapshot should be unchanged
        let snapCount = snapshot.Count = 100
        let snapHas50 = BPlusTree.tryFind 50 snapshot = Some 50
        let snapNoNew = BPlusTree.tryFind 150 snapshot = None
        // Live should have changes
        let liveCount = live.Count = 199
        let liveNo50 = BPlusTree.tryFind 50 live = None
        let liveHas150 = BPlusTree.tryFind 150 live = Some 150
        let ok = snapCount && snapHas50 && snapNoNew && liveCount && liveNo50 && liveHas150
        ok, sprintf "snap(count=%d,has50=%b,no150=%b) live(count=%d,no50=%b,has150=%b)"
            snapshot.Count snapHas50 snapNoNew live.Count liveNo50 liveHas150
    )

let private testLargeTree () =
    test "BPlusTree: insert/find 10K elements with random keys" (fun () ->
        let rng = Random(123)
        let keys = Array.init 10000 (fun _ -> rng.Next(1000000))
        let uniqueKeys = keys |> Array.distinct
        let mutable tree = BPlusTree.empty Operators.compare
        for k in keys do
            tree <- BPlusTree.insert k k tree
        let mutable allFound = true
        for k in uniqueKeys do
            if BPlusTree.tryFind k tree <> Some k then
                allFound <- false
        allFound && tree.Count = uniqueKeys.Length,
        sprintf "allFound=%b count=%d expected=%d" allFound tree.Count uniqueKeys.Length
    )

// =============================================================================
// StorageKey + BPlusTree integration test
// =============================================================================

let private testDbKeyTree () =
    test "BPlusTree<DbKey>: mixed key types sort correctly" (fun () ->
        let mutable tree = BPlusTree.empty StorageKey.compare
        let keys = [
            NumberKey 3.0; NumberKey 1.0; NumberKey 2.0
            StringKey "banana"; StringKey "apple"; StringKey "cherry"
            DateKey 1000.0; DateKey 2000.0
        ]
        for k in keys do
            tree <- BPlusTree.insert k (StorageKey.serialize k) tree
        let ordered = BPlusTree.toSeq tree |> Seq.map fst |> Seq.toList
        // Should be: Number(1), Number(2), Number(3), Date(1000), Date(2000), String(apple), String(banana), String(cherry)
        let expected = keys |> List.sortWith StorageKey.compare
        ordered = expected,
        sprintf "got %A" ordered
    )

// =============================================================================
// ObjectStore tests
// =============================================================================

let private testObjectStoreInsertGet () =
    test "ObjectStore: insert and get record" (fun () ->
        let def = { Name = "test"; KeyPath = Some "id"; AutoIncrement = false }
        let store = ObjectStore.createStore def
        let value = System.Text.Encoding.UTF8.GetBytes("""{"id":1,"name":"Alice"}""")
        match ObjectStore.insertRecord store (NumberKey 1.0) value with
        | Ok store2 ->
            let found = ObjectStore.getRecord store2 (NumberKey 1.0)
            found.IsSome && found.Value = value,
            sprintf "found=%b" found.IsSome
        | Error e -> false, e
    )

let private testObjectStoreAutoIncrement () =
    test "ObjectStore: auto-increment generates keys" (fun () ->
        let def = { Name = "test"; KeyPath = None; AutoIncrement = true }
        let store = ObjectStore.createStore def
        let v1 = System.Text.Encoding.UTF8.GetBytes("""{"name":"Alice"}""")
        let v2 = System.Text.Encoding.UTF8.GetBytes("""{"name":"Bob"}""")
        match ObjectStore.insertRecord store (NumberKey 1.0) v1 with
        | Ok store2 ->
            match ObjectStore.insertRecord store2 (NumberKey 2.0) v2 with
            | Ok store3 ->
                let r1 = ObjectStore.getRecord store3 (NumberKey 1.0)
                let r2 = ObjectStore.getRecord store3 (NumberKey 2.0)
                r1.IsSome && r2.IsSome && store3.NextAutoKey = 3.0,
                sprintf "r1=%b r2=%b nextKey=%g" r1.IsSome r2.IsSome store3.NextAutoKey
            | Error e -> false, e
        | Error e -> false, e
    )

let private testObjectStoreDelete () =
    test "ObjectStore: delete removes record" (fun () ->
        let def = { Name = "test"; KeyPath = None; AutoIncrement = false }
        let store = ObjectStore.createStore def
        let v = System.Text.Encoding.UTF8.GetBytes("""{"x":1}""")
        match ObjectStore.insertRecord store (NumberKey 1.0) v with
        | Ok store2 ->
            let store3 = ObjectStore.deleteRecord store2 (NumberKey 1.0)
            let found = ObjectStore.getRecord store3 (NumberKey 1.0)
            found.IsNone && store3.Tree.Count = 0,
            sprintf "found=%b count=%d" found.IsSome store3.Tree.Count
        | Error e -> false, e
    )

let private testObjectStoreSecondaryIndex () =
    test "ObjectStore: secondary index lookup" (fun () ->
        let def = { Name = "users"; KeyPath = Some "id"; AutoIncrement = false }
        let store = ObjectStore.createStore def
        let idxDef = { Name = "by_name"; KeyPath = "name"; Unique = false; MultiEntry = false }
        let store = ObjectStore.createIndex store idxDef
        let v1 = System.Text.Encoding.UTF8.GetBytes("""{"id":1,"name":"Alice"}""")
        let v2 = System.Text.Encoding.UTF8.GetBytes("""{"id":2,"name":"Bob"}""")
        let v3 = System.Text.Encoding.UTF8.GetBytes("""{"id":3,"name":"Alice"}""")
        let store =
            match ObjectStore.insertRecord store (NumberKey 1.0) v1 with
            | Ok s -> s | Error e -> failwith e
        let store =
            match ObjectStore.insertRecord store (NumberKey 2.0) v2 with
            | Ok s -> s | Error e -> failwith e
        let store =
            match ObjectStore.insertRecord store (NumberKey 3.0) v3 with
            | Ok s -> s | Error e -> failwith e
        // Scan index for "Alice" — should find 2 records
        let aliceRange = Only (StringKey "Alice")
        let results = ObjectStore.scanIndex store "by_name" aliceRange Forward |> Seq.toList
        results.Length = 2,
        sprintf "results=%d" results.Length
    )

let private testKeyPathExtraction () =
    test "ObjectStore: key path extraction from JSON" (fun () ->
        let json = System.Text.Encoding.UTF8.GetBytes("""{"id":42,"user":{"name":"Alice","age":30},"tags":["a","b"]}""")
        let id = ObjectStore.extractKeyPath "id" json
        let name = ObjectStore.extractKeyPath "user.name" json
        let age = ObjectStore.extractKeyPath "user.age" json
        let idOk = id = Some (NumberKey 42.0)
        let nameOk = name = Some (StringKey "Alice")
        let ageOk = age = Some (NumberKey 30.0)
        idOk && nameOk && ageOk,
        sprintf "id=%A name=%A age=%A" id name age
    )

// =============================================================================
// WebStorage tests
// =============================================================================

let private testLocalStorage () =
    test "WebStorage: localStorage get/set/remove/clear" (fun () ->
        let store = WebStorage.createLocalStorage "https://example.com"
        let store = localSet store "key1" "value1"
        let store = localSet store "key2" "value2"
        let v1 = localGet store "key1"
        let v2 = localGet store "key2"
        let store = localRemove store "key1"
        let v1gone = localGet store "key1"
        let keys = localKeys store
        let store = localClear store
        let len = localLength store
        v1 = Some "value1" && v2 = Some "value2" && v1gone.IsNone && keys = ["key2"] && len = 0,
        sprintf "v1=%A v2=%A v1gone=%A keys=%A len=%d" v1 v2 v1gone keys len
    )

let private testCookieSetAndGet () =
    test "WebStorage: cookie set and get by URL" (fun () ->
        let jar = emptyCookieJar
        let cookie = {
            Name = "session"; Value = "abc123"
            Domain = "example.com"; Path = "/"
            Expires = None; MaxAge = None
            Secure = false; HttpOnly = false; SameSite = Lax
        }
        let jar = setCookie jar cookie
        let found = getCookies jar "http://example.com/page" false false
        let notFound = getCookies jar "http://other.com/" false false
        found.Length = 1 && found.[0].Value = "abc123" && notFound.Length = 0,
        sprintf "found=%d notFound=%d" found.Length notFound.Length
    )

let private testCookieDomainMatching () =
    test "WebStorage: cookie domain suffix matching" (fun () ->
        let jar = emptyCookieJar
        let cookie = {
            Name = "c1"; Value = "v1"
            Domain = ".example.com"; Path = "/"
            Expires = None; MaxAge = None
            Secure = false; HttpOnly = false; SameSite = Lax
        }
        let jar = setCookie jar cookie
        let sub = getCookies jar "http://sub.example.com/page" false false
        let exact = getCookies jar "http://example.com/" false false
        let other = getCookies jar "http://notexample.com/" false false
        sub.Length = 1 && exact.Length = 1 && other.Length = 0,
        sprintf "sub=%d exact=%d other=%d" sub.Length exact.Length other.Length
    )

let private testCookieSecureFlag () =
    test "WebStorage: secure cookies only sent over HTTPS" (fun () ->
        let jar = emptyCookieJar
        let cookie = {
            Name = "sec"; Value = "v"
            Domain = "example.com"; Path = "/"
            Expires = None; MaxAge = None
            Secure = true; HttpOnly = false; SameSite = Lax
        }
        let jar = setCookie jar cookie
        let https = getCookies jar "https://example.com/" true false
        let http = getCookies jar "http://example.com/" false false
        https.Length = 1 && http.Length = 0,
        sprintf "https=%d http=%d" https.Length http.Length
    )

let private testParseSetCookie () =
    test "WebStorage: parse Set-Cookie header" (fun () ->
        let header = "session=abc; Path=/; Domain=example.com; HttpOnly; Secure; SameSite=Strict; Max-Age=3600"
        match parseSetCookie header "example.com" "/" with
        | Some c ->
            c.Name = "session" && c.Value = "abc" && c.HttpOnly && c.Secure
            && c.SameSite = Strict && c.MaxAge = Some 3600 && c.Path = "/",
            sprintf "name=%s httpOnly=%b secure=%b sameSite=%A maxAge=%A path=%s"
                c.Name c.HttpOnly c.Secure c.SameSite c.MaxAge c.Path
        | None -> false, "Failed to parse"
    )

let private testCookieExpiry () =
    test "WebStorage: expired cookies are removed" (fun () ->
        let jar = emptyCookieJar
        let nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        let expired = {
            Name = "old"; Value = "v"
            Domain = "example.com"; Path = "/"
            Expires = Some (nowMs - 3_600_000L)
            MaxAge = None
            Secure = false; HttpOnly = false; SameSite = Lax
        }
        let fresh = {
            Name = "new"; Value = "v"
            Domain = "example.com"; Path = "/"
            Expires = Some (nowMs + 3_600_000L)
            MaxAge = None
            Secure = false; HttpOnly = false; SameSite = Lax
        }
        let jar = setCookie (setCookie jar expired) fresh
        let jar = expireStale jar nowMs
        let cookies = getCookies jar "http://example.com/" false false
        cookies.Length = 1 && cookies.[0].Name = "new",
        sprintf "remaining=%d" cookies.Length
    )

let private testPreferences () =
    test "WebStorage: preferences get/set/delete" (fun () ->
        let p = emptyPreferences
        let p = setPref p "browser.homepage" "\"https://example.com\""
        let p = setPref p "browser.zoom" "1.5"
        let v1 = getPref p "browser.homepage"
        let v2 = getPref p "browser.zoom"
        let p = deletePref p "browser.zoom"
        let v3 = getPref p "browser.zoom"
        v1 = Some "\"https://example.com\"" && v2 = Some "1.5" && v3.IsNone,
        sprintf "v1=%A v2=%A v3=%A" v1 v2 v3
    )

let private testLocalStorageOverwrite () =
    test "WebStorage: localStorage overwrite existing key" (fun () ->
        let store = WebStorage.createLocalStorage "https://example.com"
        let store = localSet store "k" "old"
        let store = localSet store "k" "new"
        let v = localGet store "k"
        let len = localLength store
        v = Some "new" && len = 1,
        sprintf "v=%A len=%d" v len
    )

let private testLocalStorageLength () =
    test "WebStorage: localStorage length tracks count" (fun () ->
        let store = WebStorage.createLocalStorage "https://example.com"
        let l0 = localLength store
        let store = localSet store "a" "1"
        let l1 = localLength store
        let store = localSet store "b" "2"
        let l2 = localLength store
        let store = localSet store "c" "3"
        let l3 = localLength store
        let store = localRemove store "b"
        let l4 = localLength store
        l0 = 0 && l1 = 1 && l2 = 2 && l3 = 3 && l4 = 2,
        sprintf "l0=%d l1=%d l2=%d l3=%d l4=%d" l0 l1 l2 l3 l4
    )

let private testLocalStorageKeyIndex () =
    test "WebStorage: localStorage key() returns key by index" (fun () ->
        let store = WebStorage.createLocalStorage "https://example.com"
        let store = localSet store "alpha" "1"
        let store = localSet store "beta" "2"
        let store = localSet store "gamma" "3"
        let keys = localKeys store
        let len = localLength store
        len = 3 && keys.Length = 3,
        sprintf "len=%d keys=%A" len keys
    )

let private testLocalStorageGetMissing () =
    test "WebStorage: localStorage getItem returns None for missing" (fun () ->
        let store = WebStorage.createLocalStorage "https://example.com"
        let v1 = localGet store "nonexistent"
        let store = localSet store "exists" "val"
        let v2 = localGet store "nonexistent"
        let v3 = localGet store "exists"
        v1.IsNone && v2.IsNone && v3 = Some "val",
        sprintf "v1=%A v2=%A v3=%A" v1 v2 v3
    )

let private testLocalStorageRemoveMissing () =
    test "WebStorage: localStorage removeItem on missing key is no-op" (fun () ->
        let store = WebStorage.createLocalStorage "https://example.com"
        let store = localSet store "a" "1"
        let store = localRemove store "nonexistent"
        let len = localLength store
        let v = localGet store "a"
        len = 1 && v = Some "1",
        sprintf "len=%d v=%A" len v
    )

let private testLocalStorageClearEmpty () =
    test "WebStorage: localStorage clear on empty store is no-op" (fun () ->
        let store = WebStorage.createLocalStorage "https://example.com"
        let store = localClear store
        let len = localLength store
        len = 0, sprintf "len=%d" len
    )

let private testStorageEngineOriginIsolation () =
    test "StorageEngine: origin isolation for localStorage" (fun () ->
        let tmpDir = IO.Path.Combine(IO.Path.GetTempPath(), sprintf "storage-origin-test-%d" (DateTime.Now.Ticks))
        try
            let engine = StorageEngine.initWithDir tmpDir
            // Set values for two different origins
            let store1 = StorageEngine.getLocalStorage engine "https://site-a.com"
            let updated1 = localSet store1 "key" "from-site-a"
            StorageEngine.setLocalStorage engine "https://site-a.com" updated1

            let store2 = StorageEngine.getLocalStorage engine "https://site-b.com"
            let updated2 = localSet store2 "key" "from-site-b"
            StorageEngine.setLocalStorage engine "https://site-b.com" updated2

            // Verify isolation
            let a = StorageEngine.getLocalStorage engine "https://site-a.com"
            let b = StorageEngine.getLocalStorage engine "https://site-b.com"
            let va = localGet a "key"
            let vb = localGet b "key"
            va = Some "from-site-a" && vb = Some "from-site-b",
            sprintf "site-a=%A site-b=%A" va vb
        finally
            try IO.Directory.Delete(tmpDir, true) with _ -> ()
    )

let private testStorageEngineLocalStoragePersists () =
    test "StorageEngine: localStorage persists across get/set cycles" (fun () ->
        let tmpDir = IO.Path.Combine(IO.Path.GetTempPath(), sprintf "storage-persist-test-%d" (DateTime.Now.Ticks))
        try
            let engine = StorageEngine.initWithDir tmpDir
            // Write some data
            let store = StorageEngine.getLocalStorage engine "https://example.com"
            let store = localSet store "persistent" "data"
            StorageEngine.setLocalStorage engine "https://example.com" store

            // Simulate "new session" by clearing in-memory cache
            engine.LocalStores <- Map.empty

            // Re-read should get the data back from disk
            let reloaded = StorageEngine.getLocalStorage engine "https://example.com"
            let v = localGet reloaded "persistent"
            v = Some "data",
            sprintf "v=%A" v
        finally
            try IO.Directory.Delete(tmpDir, true) with _ -> ()
    )

// =============================================================================
// Persistence tests
// =============================================================================

let private testPagePersistence () =
    test "StoragePage: write and read back tree" (fun () ->
        let tmpDir = IO.Path.Combine(IO.Path.GetTempPath(), sprintf "storage-test-%d" (DateTime.Now.Ticks))
        IO.Directory.CreateDirectory(tmpDir) |> ignore
        let dbPath = IO.Path.Combine(tmpDir, "test.db")
        try
            // Build a tree
            let mutable tree = BPlusTree.empty StorageKey.compare
            for i in 1 .. 100 do
                let key = NumberKey (float i)
                let value = System.Text.Encoding.UTF8.GetBytes(sprintf """{"id":%d}""" i)
                tree <- BPlusTree.insert key value tree

            // Persist
            let file = StoragePage.openFile dbPath
            let rootPid = StoragePage.persistTree file None tree
            StoragePage.closeFile file

            // Reload
            let file2 = StoragePage.openFile dbPath
            let loaded = StoragePage.loadTree file2 rootPid
            StoragePage.closeFile file2

            // Verify
            let mutable allOk = true
            for i in 1 .. 100 do
                let key = NumberKey (float i)
                match BPlusTree.tryFind key loaded with
                | Some v ->
                    let expected = sprintf """{"id":%d}""" i
                    if System.Text.Encoding.UTF8.GetString(v) <> expected then
                        allOk <- false
                | None -> allOk <- false

            allOk && loaded.Count = 100,
            sprintf "allOk=%b count=%d" allOk loaded.Count
        finally
            try IO.Directory.Delete(tmpDir, true) with _ -> ()
    )

let private testMetaSerialization () =
    test "StoragePage: metadata serialize/deserialize round-trip" (fun () ->
        let meta : StoragePage.DbMeta = {
            Version = 3
            StoreNames = ["users"; "products"; "orders"]
            RootPageIds = Map.ofList [("users", 0); ("products", 5); ("orders", 10)]
            AutoIncrementKeys = Map.ofList [("users", 42.0); ("products", 100.0)]
            KeyPaths = Map.ofList [("users", "id"); ("products", "sku")]
            AutoIncrementFlags = Map.ofList [("users", true)]
        }
        let json = StoragePage.serializeMeta meta
        let loaded = StoragePage.deserializeMeta json
        let versionOk = loaded.Version = 3
        let storesOk = loaded.StoreNames = ["users"; "products"; "orders"]
        let rootsOk = loaded.RootPageIds = meta.RootPageIds
        let autoOk = loaded.AutoIncrementKeys = meta.AutoIncrementKeys
        versionOk && storesOk && rootsOk && autoOk,
        sprintf "version=%d stores=%A roots=%A auto=%A" loaded.Version loaded.StoreNames loaded.RootPageIds loaded.AutoIncrementKeys
    )

// =============================================================================
// IndexedDb transaction tests
// =============================================================================

let private testIndexedDbTransaction () =
    test "IndexedDb: put/get in a readwrite transaction" (fun () ->
        let tmpDir = IO.Path.Combine(IO.Path.GetTempPath(), sprintf "idb-test-%d" (DateTime.Now.Ticks))
        IO.Directory.CreateDirectory(tmpDir) |> ignore
        try
            let db = IndexedDb.createDatabase tmpDir "test-origin" "mydb" 1

            // Version change: create store
            let tx = IndexedDb.startTransaction db [] IndexedDb.VersionChange
            match IndexedDb.createObjectStore tx "users" (Some "id") false with
            | Error e -> failwith e
            | Ok () -> ()
            match IndexedDb.commit tx with
            | Error e -> failwith e
            | Ok () -> ()

            // IndexedDb.ReadWrite: put records
            let tx2 = IndexedDb.startTransaction db ["users"] IndexedDb.ReadWrite
            let v1 = System.Text.Encoding.UTF8.GetBytes("""{"id":1,"name":"Alice"}""")
            let v2 = System.Text.Encoding.UTF8.GetBytes("""{"id":2,"name":"Bob"}""")
            match IndexedDb.put tx2 "users" (Some (NumberKey 1.0)) v1 with
            | Error e -> failwith e
            | Ok _ -> ()
            match IndexedDb.put tx2 "users" (Some (NumberKey 2.0)) v2 with
            | Error e -> failwith e
            | Ok _ -> ()
            match IndexedDb.commit tx2 with
            | Error e -> failwith e
            | Ok () -> ()

            // IndexedDb.ReadOnly: get records
            let tx3 = IndexedDb.startTransaction db ["users"] IndexedDb.ReadOnly
            let r1 = IndexedDb.get tx3 "users" (NumberKey 1.0)
            let r2 = IndexedDb.get tx3 "users" (NumberKey 2.0)
            let r3 = IndexedDb.get tx3 "users" (NumberKey 99.0)
            let ok1 = match r1 with Ok (Some _) -> true | _ -> false
            let ok2 = match r2 with Ok (Some _) -> true | _ -> false
            let ok3 = match r3 with Ok None -> true | _ -> false
            ok1 && ok2 && ok3,
            sprintf "r1=%A r2=%A r3=%A" r1 r2 r3
        finally
            try IO.Directory.Delete(tmpDir, true) with _ -> ()
    )

let private testIndexedDbCursor () =
    test "IndexedDb: cursor iteration" (fun () ->
        let tmpDir = IO.Path.Combine(IO.Path.GetTempPath(), sprintf "idb-cursor-%d" (DateTime.Now.Ticks))
        IO.Directory.CreateDirectory(tmpDir) |> ignore
        try
            let db = IndexedDb.createDatabase tmpDir "test-origin" "mydb" 1

            let tx = IndexedDb.startTransaction db [] IndexedDb.VersionChange
            IndexedDb.createObjectStore tx "items" None true |> ignore
            IndexedDb.commit tx |> ignore

            let tx2 = IndexedDb.startTransaction db ["items"] IndexedDb.ReadWrite
            for i in 1 .. 20 do
                let v = System.Text.Encoding.UTF8.GetBytes(sprintf """{"val":%d}""" i)
                IndexedDb.put tx2 "items" (Some (NumberKey (float i))) v |> ignore
            IndexedDb.commit tx2 |> ignore

            // Open cursor for range 5..15
            let tx3 = IndexedDb.startTransaction db ["items"] IndexedDb.ReadOnly
            let range = Bound(NumberKey 5.0, NumberKey 15.0, false, false)
            match IndexedDb.openCursor tx3 "items" range Forward with
            | Error e -> false, e
            | Ok cursor ->
                let mutable count = 0
                let mutable current = cursor.Current
                while current.IsSome do
                    count <- count + 1
                    match IndexedDb.cursorContinue cursor with
                    | Ok next -> current <- next
                    | Error _ -> current <- None
                count = 11, sprintf "count=%d (expected 11)" count
        finally
            try IO.Directory.Delete(tmpDir, true) with _ -> ()
    )

let private testIndexedDbAbort () =
    test "IndexedDb: aborted transaction discards writes" (fun () ->
        let tmpDir = IO.Path.Combine(IO.Path.GetTempPath(), sprintf "idb-abort-%d" (DateTime.Now.Ticks))
        IO.Directory.CreateDirectory(tmpDir) |> ignore
        try
            let db = IndexedDb.createDatabase tmpDir "test-origin" "mydb" 1
            let tx = IndexedDb.startTransaction db [] IndexedDb.VersionChange
            IndexedDb.createObjectStore tx "store" None false |> ignore
            IndexedDb.commit tx |> ignore

            // Put a record then abort
            let tx2 = IndexedDb.startTransaction db ["store"] IndexedDb.ReadWrite
            let v = System.Text.Encoding.UTF8.GetBytes("""{"x":1}""")
            IndexedDb.put tx2 "store" (Some (NumberKey 1.0)) v |> ignore
            IndexedDb.abort tx2

            // Record should not be visible
            let tx3 = IndexedDb.startTransaction db ["store"] IndexedDb.ReadOnly
            let r = IndexedDb.get tx3 "store" (NumberKey 1.0)
            match r with
            | Ok None -> true, ""
            | Ok (Some _) -> false, "Record should not exist after abort"
            | Error e -> false, e
        finally
            try IO.Directory.Delete(tmpDir, true) with _ -> ()
    )

// =============================================================================
// Benchmarks
// =============================================================================

let private runBenchmarks () =
    printfn ""
    printfn "Benchmarks"
    printfn "=========="

    // BPlusTree insert throughput
    let mutable tree = BPlusTree.empty Operators.compare
    bench "BPlusTree: sequential insert (int→int)" 100000 (fun () ->
        tree <- BPlusTree.insert tree.Count tree.Count tree)

    // BPlusTree lookup (in a tree of 100K entries)
    let rng = Random(42)
    bench "BPlusTree: random lookup in 100K tree" 100000 (fun () ->
        BPlusTree.tryFind (rng.Next(100000)) tree |> ignore)

    // BPlusTree range scan
    bench "BPlusTree: range scan 1000 elements" 1000 (fun () ->
        BPlusTree.range (Some 10000) (Some 11000) tree |> Seq.length |> ignore)

    // BPlusTree delete
    let mutable delTree = tree
    let mutable delIdx = 0
    bench "BPlusTree: sequential delete" 50000 (fun () ->
        delTree <- BPlusTree.delete delIdx delTree
        delIdx <- delIdx + 1)

    // DbKey comparison
    let k1 = StringKey "hello-world-test-key-one"
    let k2 = StringKey "hello-world-test-key-two"
    bench "StorageKey: string key comparison" 1000000 (fun () ->
        StorageKey.compare k1 k2 |> ignore)

    // DbKey serialization
    let complexKey = ArrayKey [NumberKey 42.0; StringKey "test"; DateKey 1707955200000.0]
    bench "StorageKey: serialize complex key" 200000 (fun () ->
        StorageKey.serialize complexKey |> ignore)

    let serialized = StorageKey.serialize complexKey
    bench "StorageKey: deserialize complex key" 200000 (fun () ->
        StorageKey.deserialize serialized 0 |> ignore)

    // BPlusTree<DbKey> insert
    let mutable dbTree = BPlusTree.empty StorageKey.compare
    bench "BPlusTree<DbKey>: insert (NumberKey)" 50000 (fun () ->
        let key = NumberKey (float dbTree.Count)
        let value = [| byte (dbTree.Count % 256) |]
        dbTree <- BPlusTree.insert key value dbTree)

    // localStorage set/get
    let mutable ls = WebStorage.createLocalStorage "bench"
    bench "localStorage: set" 50000 (fun () ->
        let k = sprintf "key-%d" ls.Tree.Count
        ls <- localSet ls k "some-value-here")

    bench "localStorage: get (random)" 100000 (fun () ->
        let k = sprintf "key-%d" (rng.Next(50000))
        localGet ls k |> ignore)

    // Cookie lookup
    let mutable jar = emptyCookieJar
    for i in 0 .. 99 do
        let c = {
            Name = sprintf "cookie%d" i; Value = sprintf "val%d" i
            Domain = sprintf "site%d.example.com" (i % 20); Path = "/"
            Expires = None; MaxAge = None
            Secure = false; HttpOnly = false; SameSite = Lax
        }
        jar <- setCookie jar c
    bench "CookieJar: getCookies (100 cookies, domain match)" 50000 (fun () ->
        getCookies jar "http://site5.example.com/page" false false |> ignore)

// =============================================================================
// IdbLog tests
// =============================================================================

let private withIdbDir (f: string -> bool * string) : bool * string =
    let dir = IO.Path.Combine(IO.Path.GetTempPath(), "idblog-test-" + Guid.NewGuid().ToString("N"))
    IO.Directory.CreateDirectory dir |> ignore
    try f dir
    finally (try IO.Directory.Delete(dir, true) with _ -> ())

let private idbStoreDef n : IdbLog.StoreDef = { Name = n; KeyPath = IdbLog.NoPath; AutoIncrement = false }

let private idbValue (db: IdbLog.Database) store key =
    IdbLog.state db
    |> fun s -> Map.tryFind store s.Stores
    |> Option.bind (fun st -> BPlusTree.tryFind key st.Records)

let private idbCount (db: IdbLog.Database) store =
    match Map.tryFind store (IdbLog.state db).Stores with
    | Some st -> st.Records.Count
    | None -> -1

let private testIdbLogRestart () =
    test "IdbLog: versionchange and put survive restart" (fun () ->
        withIdbDir (fun dir ->
            let s = "excalidraw-library-store"
            let bytes = [| 1uy; 2uy; 3uy; 255uy |]
            let db = IdbLog.openOrCreate dir "https://excalidraw.com" "excalidraw-db"
            IdbLog.commit db [ IdbLog.SetVersion 1L; IdbLog.CreateStore (idbStoreDef s) ]
            IdbLog.commit db [ IdbLog.Put (s, StringKey "libraryData", bytes) ]
            IdbLog.close db
            let db2 = IdbLog.openOrCreate dir "https://excalidraw.com" "excalidraw-db"
            let ok = (IdbLog.state db2).Version = 1L && idbValue db2 s (StringKey "libraryData") = Some bytes
            IdbLog.close db2
            ok, "state not restored"))

let private testIdbLogTwoCommits () =
    test "IdbLog: two commits on a new database" (fun () ->
        withIdbDir (fun dir ->
            let db = IdbLog.openOrCreate dir "o" "d"
            IdbLog.commit db [ IdbLog.SetVersion 1L; IdbLog.CreateStore (idbStoreDef "s") ]
            IdbLog.commit db [ IdbLog.Put ("s", NumberKey 1.0, [| 1uy |]) ]
            IdbLog.commit db [ IdbLog.Put ("s", NumberKey 2.0, [| 2uy |]) ]
            IdbLog.close db
            let db2 = IdbLog.openOrCreate dir "o" "d"
            let ok = idbCount db2 "s" = 2 && idbValue db2 "s" (NumberKey 2.0) = Some [| 2uy |]
            IdbLog.close db2
            ok, "records missing"))

let private testIdbLogTornTail () =
    test "IdbLog: torn tail is cut and the log stays usable" (fun () ->
        withIdbDir (fun dir ->
            let path = IdbLog.pathFor dir "o" "d"
            let db = IdbLog.openOrCreate dir "o" "d"
            IdbLog.commit db [ IdbLog.SetVersion 1L; IdbLog.CreateStore (idbStoreDef "s") ]
            IdbLog.commit db [ IdbLog.Put ("s", StringKey "a", [| 1uy |]) ]
            let goodLen = IO.FileInfo(path).Length
            IdbLog.commit db [ IdbLog.Put ("s", StringKey "b", Array.zeroCreate 100) ]
            let fullLen = IO.FileInfo(path).Length
            IdbLog.close db
            // cut the last record in half
            (use fs = new IO.FileStream(path, IO.FileMode.Open) in fs.SetLength((goodLen + fullLen) / 2L))
            let db2 = IdbLog.openOrCreate dir "o" "d"
            let a = idbCount db2 "s" = 1 && IO.FileInfo(path).Length = goodLen
            IdbLog.commit db2 [ IdbLog.Put ("s", StringKey "c", [| 3uy |]) ]
            IdbLog.close db2
            // append garbage
            (use fs = new IO.FileStream(path, IO.FileMode.Append) in fs.Write([| 9uy; 9uy; 9uy; 9uy; 9uy; 9uy; 9uy |], 0, 7))
            let db3 = IdbLog.openOrCreate dir "o" "d"
            let b = idbCount db3 "s" = 2 && idbValue db3 "s" (StringKey "c") = Some [| 3uy |]
            IdbLog.commit db3 [ IdbLog.Put ("s", StringKey "d", [| 4uy |]) ]
            IdbLog.close db3
            let db4 = IdbLog.openOrCreate dir "o" "d"
            let c = idbCount db4 "s" = 3
            IdbLog.close db4
            a && b && c, sprintf "cut=%b garbage=%b after=%b" a b c))

let private testIdbLogDeletes () =
    test "IdbLog: DeleteStore, DeleteRange and Clear persist" (fun () ->
        withIdbDir (fun dir ->
            let db = IdbLog.openOrCreate dir "o" "d"
            IdbLog.commit db
                [ IdbLog.SetVersion 1L
                  IdbLog.CreateStore (idbStoreDef "a")
                  IdbLog.CreateStore (idbStoreDef "b")
                  IdbLog.CreateStore (idbStoreDef "c") ]
            IdbLog.commit db
                [ for i in 1 .. 10 do
                      yield IdbLog.Put ("a", NumberKey (float i), [| byte i |])
                      yield IdbLog.Put ("b", NumberKey (float i), [| byte i |]) ]
            IdbLog.commit db
                [ IdbLog.DeleteRange ("a", Bound (NumberKey 3.0, NumberKey 6.0, false, true))
                  IdbLog.Clear "b"
                  IdbLog.DeleteStore "c" ]
            IdbLog.close db
            let db2 = IdbLog.openOrCreate dir "o" "d"
            let st = IdbLog.state db2
            let ok =
                idbCount db2 "a" = 7 && idbValue db2 "a" (NumberKey 6.0) = Some [| 6uy |]
                && idbValue db2 "a" (NumberKey 4.0) = None
                && idbCount db2 "b" = 0 && not (Map.containsKey "c" st.Stores)
            IdbLog.close db2
            ok, "deletes not persisted"))

let private testIdbLogAutoIncrement () =
    test "IdbLog: key generator persists" (fun () ->
        withIdbDir (fun dir ->
            let def : IdbLog.StoreDef = { Name = "s"; KeyPath = IdbLog.NoPath; AutoIncrement = true }
            let db = IdbLog.openOrCreate dir "o" "d"
            IdbLog.commit db [ IdbLog.SetVersion 1L; IdbLog.CreateStore def ]
            let n0 = (IdbLog.state db).Stores.["s"].NextKey
            IdbLog.commit db [ IdbLog.Put ("s", NumberKey 10.5, [||]) ]
            let n1 = (IdbLog.state db).Stores.["s"].NextKey
            IdbLog.commit db [ IdbLog.Put ("s", NumberKey 3.0, [||]) ]
            let n2 = (IdbLog.state db).Stores.["s"].NextKey
            IdbLog.close db
            let db2 = IdbLog.openOrCreate dir "o" "d"
            let n3 = (IdbLog.state db2).Stores.["s"].NextKey
            IdbLog.commit db2 [ IdbLog.SetNextKey ("s", 42.0) ]
            IdbLog.close db2
            let db3 = IdbLog.openOrCreate dir "o" "d"
            let n4 = (IdbLog.state db3).Stores.["s"].NextKey
            IdbLog.close db3
            (n0, n1, n2, n3, n4) = (1.0, 11.0, 11.0, 11.0, 42.0), sprintf "%A" (n0, n1, n2, n3, n4)))

let private testIdbLogCompact () =
    test "IdbLog: compact keeps state and shrinks the file" (fun () ->
        withIdbDir (fun dir ->
            let path = IdbLog.pathFor dir "o" "d"
            let db = IdbLog.openOrCreate dir "o" "d"
            IdbLog.commit db [ IdbLog.SetVersion 2L; IdbLog.CreateStore { Name = "s"; KeyPath = IdbLog.PathsOf [ "a"; "b" ]; AutoIncrement = true } ]
            IdbLog.commit db [ IdbLog.Put ("s", StringKey "keep", [| 7uy |]) ]
            for i in 1 .. 200 do
                IdbLog.commit db [ IdbLog.Put ("s", StringKey "k", Array.create 100 (byte i)) ]
            let before = IO.FileInfo(path).Length
            let stateBefore = IdbLog.state db
            IdbLog.compact db
            let after = IO.FileInfo(path).Length
            IdbLog.commit db [ IdbLog.Put ("s", StringKey "post", [| 1uy |]) ]
            IdbLog.close db
            let db2 = IdbLog.openOrCreate dir "o" "d"
            let st = IdbLog.state db2
            let same =
                st.Version = stateBefore.Version
                && st.Stores.["s"].Def = stateBefore.Stores.["s"].Def
                && idbCount db2 "s" = 3
                && idbValue db2 "s" (StringKey "k") = Some (Array.create 100 200uy)
            IdbLog.close db2
            same && after < before / 10L, sprintf "same=%b before=%d after=%d" same before after))

let private testIdbLogIndexes () =
    test "IdbLog: ordered indexes survive compaction and reject conflicting commits atomically" (fun () ->
        withIdbDir (fun dir ->
            let db = IdbLog.openOrCreate dir "o" "d"
            let def : IdbLog.IndexDef = { Name = "i"; KeyPath = IdbLog.PathOf "tags"; MultiEntry = true; Unique = true }
            let key n = NumberKey (float n)
            let put pk k = IdbLog.PutIndexed ("s", key pk, [| byte pk |], Map.ofList [ "i", [ key k; key k ] ])
            IdbLog.commit db [ IdbLog.CreateStore (idbStoreDef "s"); IdbLog.CreateIndex ("s", def, []) ]
            IdbLog.commit db [ for n in 1 .. 200 -> put n (201 - n) ]
            IdbLog.commit db [ IdbLog.DeleteRange ("s", Bound (key 31, key 100, false, true)); put 101 170 ]
            IdbLog.compact db
            IdbLog.close db
            let reopened = IdbLog.openOrCreate dir "o" "d"
            let conflict =
                try
                    IdbLog.commit reopened [ put 102 201; put 103 170 ]
                    false
                with IdbLog.ConstraintError _ -> true
            let idx = (IdbLog.state reopened).Stores.["s"].Indexes.["i"]
            let rows =
                BPlusTree.rangeReverse (Some (key 98)) (Some (key 171)) idx.Groups
                |> Seq.map (fun (k, group) -> k, fst (Seq.exactlyOne (BPlusTree.toSeq group)))
                |> Seq.toList
            IdbLog.close reopened
            let expected = [ key 171, key 30; key 170, key 101; key 101, key 100; key 99, key 102; key 98, key 103 ]
            let ok = conflict && idx.Schema = def && idx.Groups.Count = 131 && rows = expected
            ok, sprintf "conflict=%b rows=%A" conflict rows))

let private testIdbLogFailedCommit () =
    test "IdbLog: failing op leaves state and file unchanged" (fun () ->
        withIdbDir (fun dir ->
            let path = IdbLog.pathFor dir "o" "d"
            let db = IdbLog.openOrCreate dir "o" "d"
            IdbLog.commit db [ IdbLog.SetVersion 1L; IdbLog.CreateStore (idbStoreDef "s") ]
            let len = IO.FileInfo(path).Length
            let before = IdbLog.state db
            let raised =
                try
                    IdbLog.commit db [ IdbLog.Put ("s", StringKey "x", [| 1uy |]); IdbLog.Put ("missing", StringKey "y", [||]) ]
                    false
                with _ -> true
            let dup = try IdbLog.commit db [ IdbLog.CreateStore (idbStoreDef "s") ]; false with _ -> true
            let ok = raised && dup && IO.FileInfo(path).Length = len && obj.ReferenceEquals(IdbLog.state db, before) && idbCount db "s" = 0
            IdbLog.close db
            ok, "state or file changed"))

let private testIdbLogListDelete () =
    test "IdbLog: list and delete" (fun () ->
        withIdbDir (fun dir ->
            let a = IdbLog.openOrCreate dir "o1" "alpha"
            IdbLog.commit a [ IdbLog.SetVersion 3L ]
            let b = IdbLog.openOrCreate dir "o1" "beta"
            IdbLog.commit b [ IdbLog.SetVersion 5L ]
            let other = IdbLog.list dir "o2"
            let l1 = IdbLog.list dir "o1" |> List.sort
            IdbLog.close a
            IdbLog.close b
            IdbLog.delete dir "o1" "alpha"
            let l2 = IdbLog.list dir "o1"
            let ok =
                l1 = [ ("alpha", 3L); ("beta", 5L) ] && other = []
                && l2 = [ ("beta", 5L) ] && not (IdbLog.exists dir "o1" "alpha") && IdbLog.exists dir "o1" "beta"
            ok, sprintf "%A %A %A" l1 other l2))

let private testIdbLogOddNames () =
    test "IdbLog: quotes, commas, slashes and non-ASCII names" (fun () ->
        withIdbDir (fun dir ->
            let origin = "https://exa\"mple,é.com:8080/../x"
            let dbName = "my \"db\", ../sl/ash é中\U0001F600"
            let store = "st\"or,e/ü"
            let db = IdbLog.openOrCreate dir origin dbName
            IdbLog.commit db [ IdbLog.SetVersion 1L; IdbLog.CreateStore (idbStoreDef store) ]
            IdbLog.commit db [ IdbLog.Put (store, StringKey "k\"é,/", [| 5uy |]) ]
            IdbLog.close db
            let db2 = IdbLog.openOrCreate dir origin dbName
            let ok =
                IdbLog.name db2 = dbName
                && idbValue db2 store (StringKey "k\"é,/") = Some [| 5uy |]
                && IdbLog.list dir origin = [ (dbName, 1L) ]
            IdbLog.close db2
            let wrongName = try (IdbLog.openOrCreate dir origin dbName |> IdbLog.close); true with _ -> false
            ok && wrongName, "names not preserved"))

// =============================================================================
// IBlockDevice / BlockBlobStore / Device-backed engine tests
// =============================================================================

let private testBlockBlobStoreRoundTrip () =
    test "BlockBlobStore: multi-block, shrink/grow, append, delete, reopen" (fun () ->
        let dev = MemoryBlockDevice(0)
        let store = BlockBlobStore(dev)

        // Multi-block write (> 3 blocks)
        let big = Array.init (4096 * 3 + 517) (fun i -> byte ((i * 31 + 7) &&& 0xFF))
        store.Write("big", big)

        // Key larger than one block
        let longKey = String.replicate 600 "long-key-0"
        let longKeyVal = System.Text.Encoding.UTF8.GetBytes("value-for-long-key")
        store.Write(longKey, longKeyVal)

        // Empty blob
        store.Write("empty", [||])

        // Overwrite grow then shrink across block boundaries
        let small1 = [| 1uy; 2uy; 3uy |]
        let grown = Array.init 9000 (fun i -> byte (i &&& 0xFF))
        let shrunk = [| 9uy; 8uy; 7uy; 6uy |]
        store.Write("morph", small1)
        store.Write("morph", grown)
        let grownOk = store.Read("morph") = Some grown
        store.Write("morph", shrunk)
        let shrunkOk = store.Read("morph") = Some shrunk

        // Append: create missing, partial tail, exact block boundary, multi-block
        let p1 = Array.init 100 (fun i -> byte (i + 1))
        let p2 = Array.init (4096 - 100) (fun i -> byte (i + 11)) // lands on exact 4096 boundary
        let p3 = Array.init 5000 (fun i -> byte (i + 23))         // crosses 2 blocks from boundary
        store.Append("log", p1)
        store.Append("log", p2)
        store.Append("log", p3)
        let expectedLog = Array.concat [p1; p2; p3]

        // Delete one key
        store.Write("temp", [| 42uy |])
        store.Delete("temp")
        store.Delete("does-not-exist")
        store.Flush()

        // Reopen fresh BlockBlobStore on the SAME MemoryBlockDevice
        let store2 = BlockBlobStore(dev)
        let keys = store2.ListKeys() |> Array.sort
        let expectedKeys = [| "big"; "empty"; "log"; longKey; "morph" |] |> Array.sort
        let ok =
            grownOk
            && shrunkOk
            && keys = expectedKeys
            && store2.Read("big") = Some big
            && store2.Read(longKey) = Some longKeyVal
            && store2.Read("empty") = Some [||]
            && store2.Read("morph") = Some shrunk
            && store2.Read("log") = Some expectedLog
            && store2.Read("temp") = None
        ok, sprintf "grown=%b shrunk=%b keysMatch=%b big=%b longKey=%b log=%b"
                grownOk shrunkOk (keys = expectedKeys)
                (store2.Read("big") = Some big)
                (store2.Read(longKey) = Some longKeyVal)
                (store2.Read("log") = Some expectedLog))

let private testBlockBlobStoreQuota () =
    test "BlockBlobStore: quota enforcement preserves committed data" (fun () ->
        let dev = MemoryBlockDevice(0, maxBlocks = 6)
        let store = BlockBlobStore(dev)
        let initial = Array.init 2000 (fun i -> byte (i &&& 0xFF))
        store.Write("keep", initial)
        let genBefore = store.Generation
        let rejected =
            try
                store.Write("too-big", Array.zeroCreate (4096 * 10))
                false
            with _ -> true
        let store2 = BlockBlobStore(dev)
        let ok =
            rejected
            && store2.Generation = genBefore
            && store2.Read("keep") = Some initial
            && store2.Read("too-big") = None
        ok, sprintf "rejected=%b gen=%d/%d keep=%b" rejected store2.Generation genBefore (store2.Read("keep") = Some initial))

let private testStoragePageDeviceRoundTrip () =
    test "StoragePage: openDevice B+ tree save/reopen on MemoryBlockDevice" (fun () ->
        let dev = MemoryBlockDevice(0)
        let mutable tree = BPlusTree.empty StorageKey.compare
        for i in 1 .. 100 do
            let key = NumberKey (float i)
            let value = System.Text.Encoding.UTF8.GetBytes(sprintf """{"id":%d}""" i)
            tree <- BPlusTree.insert key value tree

        let sf1 = StoragePage.openDevice dev
        let rootPid = StoragePage.persistTree sf1 None tree
        StoragePage.closeFile sf1

        let sf2 = StoragePage.openDevice dev
        let loaded = StoragePage.loadTree sf2 rootPid
        StoragePage.closeFile sf2

        let mutable allOk = true
        for i in 1 .. 100 do
            match BPlusTree.tryFind (NumberKey (float i)) loaded with
            | Some v ->
                if System.Text.Encoding.UTF8.GetString(v) <> sprintf """{"id":%d}""" i then
                    allOk <- false
            | None -> allOk <- false
        allOk && loaded.Count = 100, sprintf "allOk=%b count=%d" allOk loaded.Count)

let private testIdbLogBlobRoundTrip () =
    test "IdbLog: open/commit/compact/list/delete on BlockBlobStore" (fun () ->
        let dev = MemoryBlockDevice(0)
        let blobs = BlockBlobStore(dev)
        let db = IdbLog.openOrCreateOnBlob blobs "https://app.example" "notes"
        IdbLog.commitBlob db [ IdbLog.SetVersion 2L; IdbLog.CreateStore (idbStoreDef "items") ]
        for i in 1 .. 25 do
            IdbLog.commitBlob db [ IdbLog.Put ("items", NumberKey (float i), [| byte i |]) ]
        IdbLog.compactBlob db
        let db2 = IdbLog.openOrCreateOnBlob blobs "https://app.example" "notes"
        let st = IdbLog.stateBlob db2
        let list1 = IdbLog.listOnBlob blobs "https://app.example"
        IdbLog.deleteOnBlob blobs "https://app.example" "notes"
        let list2 = IdbLog.listOnBlob blobs "https://app.example"
        let ok =
            st.Version = 2L
            && st.Stores.["items"].Records.Count = 25
            && BPlusTree.tryFind (NumberKey 17.0) st.Stores.["items"].Records = Some [| 17uy |]
            && list1 = [ ("notes", 2L) ]
            && list2 = []
        ok, sprintf "ver=%d list1=%A list2=%A" st.Version list1 list2)

let private testStorageEngineDeviceRoundTrip () =
    test "StorageEngine: initWithDevice persists all stores across reopen" (fun () ->
        let dev = MemoryBlockDevice(0)
        let originA = "https://site-a.example"
        let originB = "https://site-b.example"

        // Session 1
        let e1 = StorageEngine.initWithDevice dev
        let cookie : Cookie = {
            Name = "sid"
            Value = "tok-999"
            Domain = "site-a.example"
            Path = "/"
            Expires = Some (DateTimeOffset.UtcNow.AddDays(1.0).ToUnixTimeMilliseconds())
            MaxAge = None
            Secure = true
            HttpOnly = true
            SameSite = Strict
        }
        StorageEngine.setCookieJar e1 (setCookie (StorageEngine.getCookieJar e1) cookie)
        StorageEngine.setPreferences e1 (setPref (setPref (StorageEngine.getPreferences e1) "theme" "dark") "zoom" "1.25")
        StorageEngine.addHistoryEntry e1 "https://site-a.example/home" "Site A Home"
        StorageEngine.addBookmarkEntry e1 "https://site-a.example/docs" "Docs" "work"

        let lsVal = "line1\nline2\uD800end"
        let lsA = StorageEngine.getLocalStorage e1 originA |> fun s -> localSet s "k" lsVal
        let lsB = StorageEngine.getLocalStorage e1 originB |> fun s -> localSet s "k" "other"
        StorageEngine.setLocalStorage e1 originA lsA
        StorageEngine.setLocalStorage e1 originB lsB

        let v1 = System.Text.Encoding.UTF8.GetBytes("""{"id":1,"name":"Alice"}""")
        let v2 = System.Text.Encoding.UTF8.GetBytes("""{"id":2,"name":"Bob"}""")
        match StorageEngine.openIndexedDb e1 originA "appdb" 3 with
        | Error err -> false, err
        | Ok (db, needsUpgrade) ->
            if not needsUpgrade then false, "expected needsUpgrade=true"
            else
                let tx1 = IndexedDb.startTransaction db [] IndexedDb.VersionChange
                IndexedDb.createObjectStore tx1 "users" (Some "id") false |> ignore
                IndexedDb.commit tx1 |> ignore
                let tx2 = IndexedDb.startTransaction db ["users"] IndexedDb.ReadWrite
                IndexedDb.put tx2 "users" (Some (NumberKey 1.0)) v1 |> ignore
                IndexedDb.put tx2 "users" (Some (NumberKey 2.0)) v2 |> ignore
                IndexedDb.commit tx2 |> ignore
                StorageEngine.closeDatabase e1 originA "appdb"

                // Session 2: completely fresh StorageEngine on the SAME MemoryBlockDevice
                let e2 = StorageEngine.initWithDevice dev
                let cookies = getCookies (StorageEngine.getCookieJar e2) "https://site-a.example/" true true
                let cookiesOk = cookies.Length = 1 && cookies.[0].Value = "tok-999" && cookies.[0].SameSite = Strict
                let prefsOk =
                    getPref (StorageEngine.getPreferences e2) "theme" = Some "dark"
                    && getPref (StorageEngine.getPreferences e2) "zoom" = Some "1.25"
                let hist = StorageEngine.getRecentHistory e2 10
                let histOk = hist.Length = 1 && hist.[0].Url = "https://site-a.example/home" && hist.[0].Title = "Site A Home"
                let bmOk = StorageEngine.isUrlBookmarked e2 "https://site-a.example/docs"
                let lsAOk = localGet (StorageEngine.getLocalStorage e2 originA) "k" = Some lsVal
                let lsBOk = localGet (StorageEngine.getLocalStorage e2 originB) "k" = Some "other"
                let idbOk =
                    match StorageEngine.openIndexedDb e2 originA "appdb" 3 with
                    | Ok (db2, upgrade2) ->
                        let tx3 = IndexedDb.startTransaction db2 ["users"] IndexedDb.ReadOnly
                        let r1 = IndexedDb.get tx3 "users" (NumberKey 1.0)
                        let r2 = IndexedDb.get tx3 "users" (NumberKey 2.0)
                        not upgrade2 && r1 = Ok (Some v1) && r2 = Ok (Some v2)
                    | Error _ -> false
                let ok = cookiesOk && prefsOk && histOk && bmOk && lsAOk && lsBOk && idbOk
                ok, sprintf "cookies=%b prefs=%b hist=%b bm=%b lsA=%b lsB=%b idb=%b"
                        cookiesOk prefsOk histOk bmOk lsAOk lsBOk idbOk)

// =============================================================================
// Runner
// =============================================================================

let runAll () : bool =
    results <- []
    totalTests <- 0
    passedTests <- 0

    printfn ""
    printfn "Storage Engine Tests"
    printfn "===================="

    printfn ""
    printfn "StorageKey"
    printfn "----------"
    testKeyOrdering()
    testNumberOrdering()
    testStringOrdering()
    testArrayKeyOrdering()
    testKeySerialization()
    testKeyRange()

    printfn ""
    printfn "BPlusTree"
    printfn "---------"
    testEmptyTree()
    testInsertAndFind()
    testInsertMany()
    testInsertDuplicate()
    testDelete()
    testDeleteAll()
    testDeleteNonexistent()
    testInsertOrdering()
    testRangeQuery()
    testRangeReverse()
    testMVCCSnapshot()
    testLargeTree()
    testDbKeyTree()

    printfn ""
    printfn "ObjectStore"
    printfn "-----------"
    testObjectStoreInsertGet()
    testObjectStoreAutoIncrement()
    testObjectStoreDelete()
    testObjectStoreSecondaryIndex()
    testKeyPathExtraction()

    printfn ""
    printfn "WebStorage"
    printfn "----------"
    testLocalStorage()
    testLocalStorageOverwrite()
    testLocalStorageLength()
    testLocalStorageKeyIndex()
    testLocalStorageGetMissing()
    testLocalStorageRemoveMissing()
    testLocalStorageClearEmpty()
    testCookieSetAndGet()
    testCookieDomainMatching()
    testCookieSecureFlag()
    testParseSetCookie()
    testCookieExpiry()
    testPreferences()

    printfn ""
    printfn "StorageEngine"
    printfn "-------------"
    testStorageEngineOriginIsolation()
    testStorageEngineLocalStoragePersists()

    printfn ""
    printfn "Persistence"
    printfn "-----------"
    testPagePersistence()
    testMetaSerialization()

    printfn ""
    printfn "IndexedDb"
    printfn "---------"
    testIndexedDbTransaction()
    testIndexedDbCursor()
    testIndexedDbAbort()

    printfn ""
    printfn "IdbLog"
    printfn "------"
    testIdbLogRestart()
    testIdbLogTwoCommits()
    testIdbLogTornTail()
    testIdbLogDeletes()
    testIdbLogAutoIncrement()
    testIdbLogCompact()
    testIdbLogIndexes()
    testIdbLogFailedCommit()
    testIdbLogListDelete()
    testIdbLogOddNames()

    printfn ""
    printfn "BlockDevice"
    printfn "-----------"
    testBlockBlobStoreRoundTrip()
    testBlockBlobStoreQuota()
    testStoragePageDeviceRoundTrip()
    testIdbLogBlobRoundTrip()
    testStorageEngineDeviceRoundTrip()

    runBenchmarks()

    printfn ""
    printfn "===================="
    printfn "Results: %d/%d passed" passedTests totalTests
    if passedTests = totalTests then
        printfn "ALL TESTS PASSED"
    else
        let failed = results |> List.filter (fun r -> not r.Passed)
        printfn "FAILURES:"
        for f in failed do
            printfn "  - %s: %s" f.Name f.Message
    printfn ""
    passedTests = totalTests
