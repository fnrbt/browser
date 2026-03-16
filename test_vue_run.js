// Load Vue and test compile
// We need to simulate the browser global environment
var window = globalThis;
var self = globalThis;
var document = { createElement: function() { return {}; }, createTextNode: function() { return {}; } };
var navigator = { userAgent: "" };
var HTMLElement = function() {};

// Load Vue source
var vueCode = __readFile("node_modules/vue/dist/vue.global.prod.js");
var fn = new Function("window", "self", "document", "navigator", "HTMLElement", vueCode + "\nreturn Vue;");
var Vue = fn(window, self, document, navigator, HTMLElement);

console.log("Vue version: " + Vue.version);

// Test compile
try {
  var result = Vue.compile("<div>hello</div>");
  console.log("compile OK: " + typeof result);
} catch(e) {
  console.log("compile FAIL: " + e.message);
}

console.log("DONE");
