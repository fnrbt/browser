// Test: CJS factory pattern with many functions, new Constructor()
// Simulates React-DOM pattern where createRoot calls new ReactDOMRoot
var exports = {};
(function(module, exports) {
    function ReactDOMRoot(container) {
        this._container = container;
    }
    ReactDOMRoot.prototype.render = function(el) {
        return "rendered:" + el;
    };

    function createRoot(container) {
        return new ReactDOMRoot(container);
    }

    // Many other functions to make this a large LetRec
    function helperA() { return 1; }
    function helperB() { return helperA() + 1; }
    function helperC() { return helperB() + 1; }
    function helperD() { return helperC() + 1; }
    function helperE() { return helperD() + 1; }
    function helperF() { return helperE() + 1; }
    function helperG() { return helperF() + 1; }
    function helperH() { return helperG() + 1; }
    function helperI() { return helperH() + 1; }
    function helperJ() { return helperI() + 1; }

    exports.createRoot = createRoot;
    exports.default = { createRoot: createRoot };

    // Use helpers to prevent DCE
    exports.count = helperJ();
})(typeof module !== 'undefined' ? module : {}, exports);

var root = exports.createRoot("div#root");
console.log(root._container);
console.log(root.render("hello"));
console.log("PASS");
