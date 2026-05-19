var C = function() { this.x = 1; };
C.prototype.m = function() { return this.x + 1; };
var obj = new C();

var ns = {};
ns.C = function() { this.x = 1; };
ns.C.prototype.m = function() { return this.x + 2; };
var obj2 = new ns.C();
typeof obj.m + ',' + obj.m() + ';' + typeof obj2.m + ',' + obj2.m();

(function(x) { this.callProbe = x; }).call(globalThis, 42);
var strictCallProbe = (function() { "use strict"; return this === globalThis ? 7 : 0; }).call(globalThis);
callProbe + strictCallProbe;
