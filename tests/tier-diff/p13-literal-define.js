var hits=0; Object.defineProperty(Object.prototype,"zz",{set(v){hits++},configurable:true}); var o={zz:1}; var own=o.hasOwnProperty("zz"); delete Object.prototype.zz; log([own,hits].join())
