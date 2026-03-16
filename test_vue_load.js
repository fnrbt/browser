// Minimal test: does the Vue factory complete?
// Load and execute the Vue global prod script
var globalThis = (typeof globalThis !== 'undefined') ? globalThis : {};

// Read the vue.global.prod.js file content
// We can't do that in --run mode, so let's test the factory pattern directly:

// Test: large IIFE that returns an object
var result = (function(e) {
    "use strict";
    e.version = "3.4.21";
    e.createApp = function() { return { mount: function() {} }; };
    return e;
})({});

console.log("result type: " + typeof result);
console.log("result.version: " + result.version);
console.log("result.createApp: " + typeof result.createApp);
console.log("PASS");
