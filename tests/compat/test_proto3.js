function Counter(n) { this.count = n; }
Counter.prototype.inc = function() { this.count = this.count + 1; return this.count; };
var c = new Counter(0);
c.inc()
