// Test method chaining with this
class Foo {
  constructor() { this.items = []; }
  add(x) { this.items.push(x); return this; }
  getItems() { return this.items; }
}

var f = new Foo();
console.log("f.add(1) returns: " + typeof f.add(1));
console.log("f.items: " + f.items.join(","));

// Chain test
var f2 = new Foo();
var result = f2.add(1).add(2).add(3);
console.log("chained items: " + result.getItems().join(","));

// arguments.slice test
function testArgs() {
  console.log("arguments.length: " + arguments.length);
  var args = Array.prototype.slice.call(arguments, 1);
  console.log("sliced args: " + args.join(","));
}
testArgs("a", "b", "c");

// Event emitter simplified
class Emitter {
  constructor() { this._events = {}; }
  on(event, fn) {
    if (!this._events[event]) this._events[event] = [];
    this._events[event].push(fn);
    return this;
  }
  emit(event) {
    var handlers = this._events[event];
    if (handlers) {
      var args = Array.prototype.slice.call(arguments, 1);
      console.log("emit: handlers=" + handlers.length + " args=" + args.join(","));
      for (var i = 0; i < handlers.length; i++) {
        handlers[i].apply(this, args);
      }
    }
    return this;
  }
}

var em = new Emitter();
em.on("test", function(v) { console.log("handler called with: " + v); });
console.log("em._events.test: " + typeof em._events.test);
console.log("em._events.test.length: " + em._events.test.length);
em.emit("test", 42);
