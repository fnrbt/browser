// Load Vue and test template compilation outside browser
// We need to simulate enough of the browser environment

// Minimal DOM stubs
var document = {
    createElement: function(tag) { return { tagName: tag, childNodes: [], appendChild: function(c) { this.childNodes.push(c); }, setAttribute: function() {}, style: {} }; },
    createTextNode: function(t) { return { textContent: t, nodeType: 3 }; },
    createComment: function(t) { return { textContent: t, nodeType: 8 }; },
    createDocumentFragment: function() { return { childNodes: [], appendChild: function(c) { this.childNodes.push(c); } }; },
    querySelector: function() { return null; },
    getElementById: function() { return null; },
    body: { appendChild: function() {} }
};
var window = { document: document, navigator: { userAgent: "" } };
var navigator = window.navigator;
var SVGElement = function() {};
var MutationObserver = function() {};
var HTMLElement = function() {};
var self = window;
var globalThis = window;

// Stub console if needed
if (typeof console === "undefined") {
    var console = { log: function() {}, warn: function() {}, error: function() {} };
}

console.log("loading Vue...");
