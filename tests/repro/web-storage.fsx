// After building the app and engine image:
// tools/heavy.sh -t 45 -m 4 tests/repro/web-storage.sh
#r "Engine.dll"
#r "Engine.Host.dll"
#r "Storage.dll"
#r "App.dll"

open System
open System.IO
open System.Threading.Tasks
open App.EngineDocumentSession

let wait (task: Task<'T>) = task.WaitAsync(TimeSpan.FromSeconds 15.).GetAwaiter().GetResult()
let run tab url script expected =
    use doc = Session.StartInTabAsync(Some tab, url, "<!doctype html><title>Storage</title>", 320., 200., 1.) |> wait
    let actual = doc.EvaluateStringAsync("(function(){try{" + script + "}catch(e){return 'threw: ' + e.name + ': ' + e.message;}})()") |> wait
    if actual <> expected then failwithf "%s: expected %A, got %A" url expected actual

let home = Directory.CreateTempSubdirectory("web-storage-")
let previous = Environment.GetEnvironmentVariable "BROWSER_STORAGE_DIR"
try
    Environment.SetEnvironmentVariable("BROWSER_STORAGE_DIR", home.FullName)
    let tab = App.IndexedDbHost.SessionStorage()
    run tab "https://storage.invalid:443/one" """
        for (const store of [localStorage, sessionStorage]) {
            if (!(store instanceof Storage)) return 'prototype';
            store.num = 17;
            store.setItem('empty', '');
            if (store.getItem('num') !== '17' || store.empty !== '' || store.length !== 2) return 'named write';
            if (Object.keys(store).sort().join(',') !== 'empty,num') return 'keys';
            if (!('num' in store) || !delete store.num || store.getItem('num') !== null || 'num' in store) return 'delete';
            if (store.key(0) !== 'empty' || store.key(1) !== null || store.key(-1) !== null) return 'key';
            store.setItem('getItem', 'hidden');
            store.setItem('length', 'text');
            store.setItem('__proto__', 'safe');
            if (store.getItem('getItem') !== 'hidden' || store.length !== 4 || store.getItem('__proto__') !== 'safe') return 'collision';
            store.removeItem('empty');
            if (store.empty !== undefined || Object.keys(store).length !== 0) return 'remove';
            store.clear();
            if (store.length || store.getItem('length') !== null) return 'clear';
            let errors = 0;
            try { store.setItem('missing'); } catch (e) { if (e.name === 'TypeError') errors++; }
            try { Storage.prototype.getItem.call({}, 'other'); } catch (e) { if (e.name === 'TypeError') errors++; }
            if (errors !== 2) return 'WebIDL';
        }
        localStorage.setItem('line\n:key', 'a\r\nb\0c');
        sessionStorage.setItem('tab', 'first');
        return 'stored';
    """ "stored"
    // Read the file through a second engine, not the host's cache.
    let disk = Storage.StorageEngine.initWithDir home.FullName
    let area = Storage.StorageEngine.getLocalStorage disk "https://storage.invalid"
    if Storage.WebStorage.localGet area "line\n:key" <> Some "a\r\nb\000c" || Storage.WebStorage.localLength area <> 1 then
        failwith "multiline localStorage failed to persist or sessionStorage leaked to disk"
    let read = """return [localStorage.getItem('line\n:key') === 'a\r\nb\0c', String(sessionStorage.getItem('tab'))].join('|');"""
    run tab "https://storage.invalid:444/" read "false|null"
    run tab "https://storage.invalid/two" read "true|first"
    run (App.IndexedDbHost.SessionStorage()) "https://storage.invalid/three" read "true|null"
    run tab "data:text/html,opaque" """
        try { return String(window.localStorage); } catch (e) { return e.name; }
    """ "SecurityError"
    printfn "PASS named Web Storage, origin partitioning, reload, disk and separate tabs"
finally
    Environment.SetEnvironmentVariable("BROWSER_STORAGE_DIR", previous)
    home.Delete(true)
