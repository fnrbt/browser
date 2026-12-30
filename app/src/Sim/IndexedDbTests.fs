/// IndexedDB end to end: page script in a VM document worker, the host's durable databases in
/// this (the parent) process. One document writes, the host closes every database file (what a
/// browser exit does), a new document of the same origin reads the data back, and a document of
/// another origin sees none of it.
module App.Sim.IndexedDbTests

open System
open System.Threading.Tasks

let private writePage = """<!doctype html><title>waiting</title><script>
const log = [];
const fail = why => { document.title = 'fail|' + why; };
const req = indexedDB.open('library-db');
req.onerror = () => fail('open ' + (req.error && req.error.name));
req.onupgradeneeded = e => {
  log.push('up' + e.oldVersion + '>' + e.newVersion + ':' + (e instanceof IDBVersionChangeEvent));
  const db = req.result;
  db.createObjectStore('kv');
  const items = db.createObjectStore('items', { keyPath: 'id', autoIncrement: true });
  items.add({ name: 'a', tags: ['x', null, 'x', 'z'] });
  items.createIndex('names', 'name', { unique: true });
  items.createIndex('tags', 'tags', { multiEntry: true });
  items.createIndex('pair', ['name', 'id']);
};
req.onsuccess = () => {
  const db = req.result;
  const tx = db.transaction('kv', 'readwrite');
  const kv = tx.objectStore('kv');
  kv.put({ libraryItems: [{ id: 'x', status: 'unpublished', elements: [{ type: 'rectangle', width: 10 }] }],
           when: new Date(5), map: new Map([[1, 'one']]) }, 'libraryData');
  kv.put('temporary', 'k2');
  kv.delete('k2');
  tx.onerror = () => fail('tx1 ' + (tx.error && tx.error.name));
  tx.oncomplete = () => {
    const aborted = db.transaction('kv', 'readwrite');
    aborted.objectStore('kv').put('never', 'aborted');
    aborted.abort();
    aborted.onabort = () => {
      const t3 = db.transaction(['kv', 'items'], 'readwrite');
      const dup = t3.objectStore('kv').add(1, 'libraryData');
      dup.onerror = e => { log.push('add:' + dup.error.name); e.preventDefault(); };
      const items = t3.objectStore('items');
      const conflict = items.add({ name: 'a', tags: ['bad'] });
      conflict.onerror = e => { log.push('unique:' + conflict.error.name); e.preventDefault(); };
      items.put({ name: 'b', tags: ['x', 'y'] });
      t3.oncomplete = () => {
        const keys = [];
        const cursor = db.transaction('items').objectStore('items').openCursor();
        cursor.onsuccess = () => {
          const c = cursor.result;
          if (c) { keys.push(c.key + ':' + c.value.name + ':' + c.value.id); c.continue(); }
          else {
            log.push(keys.join(','));
            // A promise reaction to a request's success still finds the transaction active.
            const t5 = db.transaction('kv');
            new Promise(resolve => { const g = t5.objectStore('kv').get('libraryData'); g.onsuccess = () => resolve(g.result); })
              .then(v => {
                const again = t5.objectStore('kv').count();
                again.onsuccess = () => {
                  log.push('micro:' + again.result + ':' + v.libraryItems.length);
                  db.close();
                  document.title = 'stored|' + log.join(';');
                };
              }, e => fail('micro ' + e));
          }
        };
      };
      t3.onabort = () => fail('t3 aborted ' + (t3.error && t3.error.name));
    };
  };
};
</script>"""

let private readPage = """<!doctype html><title>waiting</title><script>
const fail = why => { document.title = 'fail|' + why; };
const req = indexedDB.open('library-db');
req.onupgradeneeded = () => fail('unexpected upgrade');
req.onerror = () => fail('open ' + (req.error && req.error.name));
req.onsuccess = () => {
  const db = req.result;
  const tx = db.transaction(['kv', 'items']);
  const kv = tx.objectStore('kv');
  const g = kv.get('libraryData'), ab = kv.get('aborted'), k2 = kv.get('k2'), keys = kv.getAllKeys();
  const n = tx.objectStore('items').count();
  tx.oncomplete = () => {
    const v = g.result;
    document.title = ['loaded', db.version, Array.from(db.objectStoreNames).join('+'),
      v.libraryItems[0].elements[0].type, v.when instanceof Date && v.when.getTime(), v.map.get(1),
      String(ab.result), String(k2.result), keys.result.join('+'), n.result,
      indexedDB.cmp([1, 'a'], [1, 'b']), IDBKeyRange.bound(1, 5, true).includes(1)].join('|');
  };
};
</script>"""

let private indexPage = """<!doctype html><title>waiting</title><script>
const log = [];
const fail = why => { document.title = 'fail|' + why; };
const up = indexedDB.open('library-db', 2);
up.onsuccess = () => fail('accepted duplicate backfill');
up.onupgradeneeded = () => {
  const tx = up.transaction;
  const s = tx.objectStore('items');
  s.deleteIndex('names');
  s.createIndex('uniqueTags', 'tags', { multiEntry: true, unique: true });
  tx.onabort = () => log.push(tx.error.name);
};
up.onerror = () => {
  log.push(up.error.name);
  const req = indexedDB.open('library-db');
  req.onerror = () => fail(req.error.name);
  req.onsuccess = () => {
    const db = req.result;
    const tx = db.transaction('items', 'readwrite');
    tx.onabort = () => fail(tx.error.name);
    const s = tx.objectStore('items'), tags = s.index('tags');
    log.push(db.version, Array.from(s.indexNames).join(','), tags.multiEntry, s.index('names').unique);
    const pair = s.index('pair').getKey(['b', 2]);
    const keys = tags.getAllKeys(IDBKeyRange.bound('x', 'z', false, true));
    const count = tags.count();
    const first = tags.get('x');
    const backwards = tags.openKeyCursor(null, 'prevunique');
    const seen = [];
    backwards.onsuccess = () => {
      const c = backwards.result;
      if (c) {
        seen.push(c.key + c.primaryKey);
        c.continue();
      } else {
        log.push(pair.result, keys.result.join(','), count.result, first.result.name, seen.join(','));
        const cursor = tags.openCursor('x');
        cursor.onsuccess = () => {
          const c = cursor.result;
          if (c) {
            log.push(c.source === tags && c.request === cursor, c.key + c.primaryKey + c.value.name);
            if (c.primaryKey === 1) {
              c.update({id: 1, name: 'a', tags: ['a']});
              c.continuePrimaryKey('x', 2);
            } else {
              c.delete();
              c.continue();
            }
          } else {
            s.add({name: 'b', tags: ['b']});
            const after = tags.getAllKeys();
            after.onsuccess = () => log.push(after.result.join(','));
          }
        };
      }
    };
    tx.oncomplete = () => {
      const undo = db.transaction('items', 'readwrite');
      const t = undo.objectStore('items');
      t.clear();
      t.add({ name: 'a' });
      t.add({ name: 'a' });
      undo.oncomplete = () => fail('committed conflicting writes');
      undo.onabort = () => {
        const again = db.transaction('items').objectStore('items').index('tags').openKeyCursor();
        again.onsuccess = () => {
          const c = again.result;
          if (c && c.key === 'a') c.advance(1);
          else {
            log.push(undo.error.name, c && c.key + c.primaryKey);
            db.close();
            document.title = log.join('|');
          }
        };
      };
    };
  };
};
</script>"""

let private otherOriginPage = """<!doctype html><title>waiting</title><script>
const req = indexedDB.open('library-db');
let old = -1;
req.onupgradeneeded = e => { old = e.oldVersion; };
req.onerror = () => { document.title = 'fail|' + (req.error && req.error.name); };
req.onsuccess = () => { document.title = 'isolated|' + old + '|' + req.result.objectStoreNames.length; };
</script>"""

let private webStoragePage = """<!doctype html><title>waiting</title><script>
try {
  localStorage.clear();
  localStorage.setItem('alpha', 'one');
  localStorage.setItem('beta', 'two');
  localStorage.gamma = 'three';
  const keys1 = Object.keys(localStorage).join(',');
  const hasBeta = 'beta' in localStorage;
  localStorage.setItem('getItem', 'shadow');
  const protoOk = typeof localStorage.getItem === 'function' && localStorage.getItem('getItem') === 'shadow';
  localStorage.removeItem('getItem');
  const readBack = [localStorage.getItem('alpha'), localStorage.beta, localStorage.key(0), localStorage.length].join('|');
  delete localStorage.gamma;
  localStorage.removeItem('beta');
  const afterRemove = [String(localStorage.getItem('gamma')), String(localStorage.getItem('beta')), localStorage.length, Object.keys(localStorage).join(',')].join('|');
  sessionStorage.setItem('s1', 'sv1');
  let quotaErr = '';
  try { localStorage.setItem('big', 'x'.repeat(5242881)); } catch (e) { quotaErr = e.name; }
  document.title = ['ws', keys1, hasBeta, protoOk, readBack, afterRemove, sessionStorage.getItem('s1'), quotaErr].join(';');
} catch (e) {
  document.title = 'fail|' + (e && e.name) + ':' + (e && e.message);
}
</script>"""

let private webStorageReaderPage = """<!doctype html><title>waiting</title><script>
document.title = 'ws2|' + localStorage.getItem('alpha') + '|' + localStorage.length + '|' + String(sessionStorage.getItem('s1'));
</script>"""

let private wait (task: Task<'T>) = task.WaitAsync(TimeSpan.FromSeconds 30.).GetAwaiter().GetResult()

/// Runs the page until its title leaves "waiting"; the final title.
let private runPage (url: string) (html: string) : string =
    use doc = App.EngineDocumentSession.Session.StartAsync(url, html, 320., 200., 1.) |> wait
    let deadline = DateTime.UtcNow.AddSeconds 30.
    let mutable title = "waiting"
    while title = "waiting" && DateTime.UtcNow < deadline do
        title <- (doc.PumpFrameAsync(320., 200., 1., 0., 0.) |> wait).Title
        if title = "waiting" then Threading.Thread.Sleep 5
    title

let runHostWebStorageTests () : bool =
    let check name cond =
        if cond then printfn "PASS webstorage-host %s" name; true
        else printfn "FAIL webstorage-host %s" name; false
    let call (owner: obj) (write: Browser.VmWire.Writer -> unit) (read: Browser.VmWire.Reader -> 'T) =
        use reqMs = new IO.MemoryStream()
        let w = Browser.VmWire.createWriter 1024 Int32.MaxValue (fun buf count -> reqMs.Write(buf, 0, count))
        write w
        Browser.VmWire.flushWriter w
        let reqBytes = reqMs.ToArray()
        let mutable pos = 0
        let reqReader : Browser.VmWire.Reader =
            { Byte = fun () -> if pos >= reqBytes.Length then -1 else let b = int reqBytes.[pos] in pos <- pos + 1; b
              Remaining = fun () -> reqBytes.Length - pos
              ReadBytes = fun n -> let s = reqBytes.[pos .. pos + n - 1] in pos <- pos + n; s
              ReadString = fun n -> let s = Browser.VmWire.readUtf16FromBytes reqBytes pos n in pos <- pos + n * 2; s }
        use repMs = new IO.MemoryStream()
        App.IndexedDbHost.execute owner reqReader (fun emit ->
            let rw = Browser.VmWire.createWriter 1024 Int32.MaxValue (fun buf count -> repMs.Write(buf, 0, count))
            emit rw
            Browser.VmWire.flushWriter rw)
        let repBytes = repMs.ToArray()
        let mutable rpos = 0
        let repReader : Browser.VmWire.Reader =
            { Byte = fun () -> if rpos >= repBytes.Length then -1 else let b = int repBytes.[rpos] in rpos <- rpos + 1; b
              Remaining = fun () -> repBytes.Length - rpos
              ReadBytes = fun n -> let s = repBytes.[rpos .. rpos + n - 1] in rpos <- rpos + n; s
              ReadString = fun n -> let s = Browser.VmWire.readUtf16FromBytes repBytes rpos n in rpos <- rpos + n * 2; s }
        let tag = repReader.Byte()
        if tag = Browser.IdbWire.ReplyOk then Ok (read repReader)
        elif tag = Browser.IdbWire.ReplyError then
            Error (Browser.VmWire.readString repReader, Browser.VmWire.readString repReader)
        else failwithf "Unexpected storage reply tag %d" tag
    let sync (owner: obj) (transient: bool) (origin: string) (knownVersion: int64) =
        call owner
            (fun w ->
                w.Byte 24
                Browser.VmWire.writeBool w transient
                Browser.VmWire.writeString w origin
                Browser.VmWire.writeFloat w (float knownVersion))
            (fun r ->
                let upToDate = Browser.VmWire.readBool r
                let ver = int64 (Browser.VmWire.readFloat r)
                let entries =
                    if upToDate then [||]
                    else
                        let count = Browser.VmWire.readInt r
                        [| for _ in 1 .. count -> Browser.VmWire.readString r, Browser.VmWire.readString r |]
                upToDate, ver, entries)
    let setKey (owner: obj) (transient: bool) (origin: string) (k: string) (v: string) =
        call owner
            (fun w ->
                w.Byte Browser.IdbWire.OpStorageSet
                Browser.VmWire.writeBool w transient
                Browser.VmWire.writeString w origin
                Browser.VmWire.writeString w k
                Browser.VmWire.writeString w v)
            (fun r -> int64 (Browser.VmWire.readFloat r))
    let clearArea (owner: obj) (transient: bool) (origin: string) =
        call owner
            (fun w ->
                w.Byte Browser.IdbWire.OpStorageClear
                Browser.VmWire.writeBool w transient
                Browser.VmWire.writeString w origin)
            (fun r -> int64 (Browser.VmWire.readFloat r))
    let ownerA = obj()
    let ownerB = obj()
    let sharedSession = App.IndexedDbHost.SessionStorage()
    App.IndexedDbHost.bindSessionStorage ownerA sharedSession
    App.IndexedDbHost.bindSessionStorage ownerB sharedSession
    let origin = "https://batch62-storage.invalid"
    let _ = clearArea ownerA false origin
    let _ = clearArea ownerA true origin
    let okSync0 =
        match sync ownerA false origin -1L with
        | Ok (false, v0, [||]) ->
            match setKey ownerA false origin "k1" "v1" with
            | Ok v1 when v1 = v0 + 1L ->
                let upToDate = sync ownerA false origin v1 = Ok (true, v1, [||])
                let crossOwner =
                    match sync ownerB false origin v0 with
                    | Ok (false, vb, [| ("k1", "v1") |]) -> vb = v1
                    | _ -> false
                upToDate && crossOwner
            | _ -> false
        | _ -> false
    let okSession =
        match sync ownerA true origin -1L with
        | Ok (false, s0, [||]) ->
            match setKey ownerA true origin "sk" "sv" with
            | Ok s1 when s1 = s0 + 1L ->
                match sync ownerB true origin s0 with
                | Ok (false, sb, [| ("sk", "sv") |]) -> sb = s1
                | _ -> false
            | _ -> false
        | _ -> false
    let okQuotaAndSecurity =
        let big = String('a', Browser.IdbWire.StorageQuota)
        let quotaErr =
            match setKey ownerA false origin "too-big" big with
            | Error ("QuotaExceededError", _) -> true
            | _ -> false
        let secErr =
            match sync ownerA false "null" -1L with
            | Error ("SecurityError", _) -> true
            | _ -> false
        quotaErr && secErr
    let _ = clearArea ownerA false origin
    let _ = clearArea ownerA true origin
    check "OpStorageSync + version bump + cross-worker visibility" okSync0
    && check "SessionStorage shared-tab version sync" okSession
    && check "QuotaExceededError and SecurityError checks" okQuotaAndSecurity

let runTask2BUnitTests () : bool =
    let check name cond =
        if cond then printfn "PASS task2b %s" name; true
        else printfn "FAIL task2b %s" name; false
    // 1. BrowseWaitPolicy steady-state & failed-resource settle detection
    let baseObs : App.BrowseWaitPolicy.ReadySettleObservation =
        { FrameReady = false
          HasPendingWork = false
          NextWakeDelayMs = -1
          HasInFlightNetwork = false
          HasInFlightHostLoads = false
          NetworkCount = 3
          NetworkCompletedCount = 3
          NetworkTotalBytes = 1024L
          WorkVersion = 5L
          Width = 1280.0
          Height = 4000.0
          OpsCount = 250
          Title = "Test" }
    let s0 = App.BrowseWaitPolicy.initReadySettleState 100L baseObs
    let s1 = App.BrowseWaitPolicy.advanceReadySettleState s0 800L baseObs
    let s2 = App.BrowseWaitPolicy.advanceReadySettleState s1 1700L baseObs
    let idleSettles =
        not (App.BrowseWaitPolicy.shouldSettleUnreadyFrame true 800L s1)
        && App.BrowseWaitPolicy.shouldSettleUnreadyFrame true 1700L s2
        && not (App.BrowseWaitPolicy.shouldSettleUnreadyFrame false 1700L s2)
    let pendingHostObs = { baseObs with HasInFlightHostLoads = true }
    let p0 = App.BrowseWaitPolicy.initReadySettleState 100L pendingHostObs
    let p1 = App.BrowseWaitPolicy.advanceReadySettleState p0 2000L pendingHostObs
    let p2 = App.BrowseWaitPolicy.advanceReadySettleState p1 6000L pendingHostObs
    let p3 = App.BrowseWaitPolicy.advanceReadySettleState p2 16000L pendingHostObs
    let genuineLoadNotCutOff =
        not (App.BrowseWaitPolicy.shouldSettleUnreadyFrame true 2000L p1)
        && not (App.BrowseWaitPolicy.shouldSettleUnreadyFrame true 6000L p2)
        && App.BrowseWaitPolicy.shouldSettleUnreadyFrame true 16000L p3
    let windowScalingOk =
        App.BrowseWaitPolicy.unreadyFramePumpWindowMs false 20L = 20L
        && App.BrowseWaitPolicy.unreadyFramePumpWindowMs false 800L = 800L
        && App.BrowseWaitPolicy.unreadyFramePumpWindowMs false 2500L = 1000L
    // 2. EngineVmHost synchronous cached WebFont query 9 (data: URL -> 10, no pending 12; uncached http -> 12)
    let ttfPath =
        [ "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
          "/usr/share/fonts/TTF/DejaVuSans.ttf"
          IO.Path.Combine(AppContext.BaseDirectory, "NotoSans-Regular.ttf") ]
        |> List.tryFind IO.File.Exists
    let webFontSyncOk =
        match ttfPath with
        | None -> true
        | Some path ->
            let fontBytes = IO.File.ReadAllBytes path
            let dataUrl = "data:font/ttf;base64," + Convert.ToBase64String(fontBytes)
            use media = new App.DocumentMediaServices.Session()
            use host = new App.EngineVmHost.Session(media, maxResourceFetches = 16, maxResourceBytes = 16L * 1024L * 1024L)
            use reqMs = new IO.MemoryStream()
            let w = Browser.VmWire.createWriter 4096 Int32.MaxValue (fun buf count -> reqMs.Write(buf, 0, count))
            w.Byte 9
            Browser.VmWire.writeString w dataUrl
            Browser.VmWire.flushWriter w
            let res = App.EngineVmHost.executeQuery host (reqMs.ToArray())
            res.Payload.Length >= 9 && res.Payload.[0] = 10uy && res.Body.IsSome && not host.HasPendingHostLoads
    check "BrowseWaitPolicy idle steady-state settle" idleSettles
    && check "BrowseWaitPolicy genuine pending download preserved then stalled cutoff" genuineLoadNotCutOff
    && check "BrowseWaitPolicy unreadyFramePumpWindowMs slow-frame coalescing" windowScalingOk
    && check "EngineVmHost query 9 synchronous cached data URL WebFont" webFontSyncOk

let run () : bool =
    let dir = IO.Path.Combine(IO.Path.GetTempPath(), sprintf "indexeddb-test-%d" Environment.ProcessId)
    App.IndexedDbHost.useDirectory (Some dir)
    let check name expected actual =
        if actual = expected then
            printfn "PASS indexeddb %s" name
            true
        else
            printfn "FAIL indexeddb %s: expected %s, got %s" name expected actual
            false
    try
        try
            let hostOk = runHostWebStorageTests () && runTask2BUnitTests ()
            let stored = runPage "https://example.invalid/library/" writePage
            let first =
                check "write, abort, constraint error, cursor, microtask"
                    "stored|up0>1:true;add:ConstraintError;unique:ConstraintError;1:a:1,2:b:2;micro:1:1" stored
            // What a browser exit does to the host side: every database file is closed.
            App.IndexedDbHost.useDirectory None
            App.IndexedDbHost.useDirectory (Some dir)
            let loaded = runPage "https://example.invalid/other-path/" readPage
            let second =
                check "read back after the host reopened its files"
                    "loaded|1|items+kv|rectangle|5|one|undefined|undefined|libraryData|2|-1|false" loaded
            let indexes =
                check "durable indexes, unique rollback, ordered cursors and mutations"
                    "ConstraintError|AbortError|1|names,pair,tags|true|true|2|1,2,2|4|a|z1,y2,x1|true|x1a|true|x2b|1,3|ConstraintError|b3"
                    (runPage "https://example.invalid/indexes/" indexPage)
            let isolated = runPage "https://other.invalid/" otherOriginPage
            let third = check "another origin sees nothing" "isolated|0|0" isolated
            let ws1 = runPage "https://ws-test.invalid/a" webStoragePage
            let fourth =
                check "webstorage cache + prototype + quota"
                    "ws;alpha,beta,gamma;true;true;one|two|alpha|3;null|null|1|alpha;sv1;QuotaExceededError" ws1
            let ws2 = runPage "https://ws-test.invalid/b" webStorageReaderPage
            let fifth =
                check "webstorage cross-worker visibility"
                    "ws2|one|1|null" ws2
            hostOk && first && second && indexes && third && fourth && fifth
        with ex ->
            printfn "FAIL indexeddb: %O" ex
            false
    finally
        App.IndexedDbHost.useDirectory None
        try IO.Directory.Delete(dir, true) with _ -> ()
