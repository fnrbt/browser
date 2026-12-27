// A separate classic script, also used by the in-memory worker fixture.
self.workerOnly = 91;
self.addEventListener('message', function (event) {
    if (event.data === 'fail') throw new Error('worker exception');
    if (event.data === 'end') {
        postMessage('closed');
        close();
        return;
    }
    var v = event.data;
    var original = v.item.x;
    v.item.x++;
    v.view[0]++;
    Promise.resolve().then(function () {
        postMessage({isolated: typeof window === 'undefined' && !('window' in self) && typeof document === 'undefined' &&
            typeof pageOnly === 'undefined' && globalThis === self && event.target === self &&
            self instanceof WorkerGlobalScope && self instanceof DedicatedWorkerGlobalScope,
            name: self.name, original: original, alias: v.item === v.alias && v.self === v, data: v});
    });
});
