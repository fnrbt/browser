Number.prototype.me2=function(){ return typeof this }; Number.prototype.me3=function(){"use strict"; return typeof this}; var n=5; log([n.me2(), n.me3()].join())
