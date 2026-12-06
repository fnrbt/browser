function f(){"use strict"; return this} var g=function(){return this}; log([f()===undefined, g()===globalThis].join())
