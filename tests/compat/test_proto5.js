function Counter(n) { this.count = n; }
Counter.prototype.inc = function() { return 1; };
var c = new Counter(0);
c.inc()
