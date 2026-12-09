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
  db.createObjectStore('items', { keyPath: 'id', autoIncrement: true }).add({ name: 'a' });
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
      t3.objectStore('items').put({ name: 'b' });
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

let private otherOriginPage = """<!doctype html><title>waiting</title><script>
const req = indexedDB.open('library-db');
let old = -1;
req.onupgradeneeded = e => { old = e.oldVersion; };
req.onerror = () => { document.title = 'fail|' + (req.error && req.error.name); };
req.onsuccess = () => { document.title = 'isolated|' + old + '|' + req.result.objectStoreNames.length; };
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
            let stored = runPage "https://example.invalid/library/" writePage
            let first =
                check "write, abort, constraint error, cursor, microtask"
                    "stored|up0>1:true;add:ConstraintError;1:a:1,2:b:2;micro:1:1" stored
            // What a browser exit does to the host side: every database file is closed.
            App.IndexedDbHost.useDirectory None
            App.IndexedDbHost.useDirectory (Some dir)
            let loaded = runPage "https://example.invalid/other-path/" readPage
            let second =
                check "read back after the host reopened its files"
                    "loaded|1|items+kv|rectangle|5|one|undefined|undefined|libraryData|2|-1|false" loaded
            let isolated = runPage "https://other.invalid/" otherOriginPage
            let third = check "another origin sees nothing" "isolated|0|0" isolated
            first && second && third
        with ex ->
            printfn "FAIL indexeddb: %O" ex
            false
    finally
        App.IndexedDbHost.useDirectory None
        try IO.Directory.Delete(dir, true) with _ -> ()
