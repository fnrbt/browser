// Simulate ESM module wrapping: IIFE around CJS factory
var __mod0 = (function() {
    // CJS factory body (simulating what esm.sh produces)
    function ReactDOMRoot(container) {
        this._container = container;
    }
    ReactDOMRoot.prototype.render = function(el) {
        return "rendered:" + el;
    };

    function createRoot(container) {
        return new ReactDOMRoot(container);
    }

    // Many other functions to simulate large LetRec
    function h1() { return 1; }
    function h2() { return h1() + 1; }
    function h3() { return h2() + 1; }
    function h4() { return h3() + 1; }
    function h5() { return h4() + 1; }

    // Export via CJS pattern
    var exports = {};
    exports.createRoot = createRoot;
    exports.default = { createRoot: createRoot };
    exports.count = h5();

    return exports;
})();

// Use like ESM import would
var root = __mod0.createRoot("div#root");
console.log(root._container);
console.log(root.render("hello"));
console.log("PASS");
