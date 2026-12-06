Object.defineProperty(Number.prototype,"me",{get(){"use strict"; return typeof this},configurable:true}); var n=5; log(n.me); delete Number.prototype.me
