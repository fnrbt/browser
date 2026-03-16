// Test Vue-like patterns without async
if (!Object.getOwnPropertySymbols) {
  Object.getOwnPropertySymbols = function(obj) { return []; };
}

// Test reactive proxy with WeakMap
var targetMap = new WeakMap();
var activeEffect = null;

function track(target, key) {
  if (!activeEffect) return;
  var depsMap = targetMap.get(target);
  if (!depsMap) {
    depsMap = new Map();
    targetMap.set(target, depsMap);
  }
  var dep = depsMap.get(key);
  if (!dep) {
    dep = new Set();
    depsMap.set(key, dep);
  }
  dep.add(activeEffect);
}

function trigger(target, key) {
  var depsMap = targetMap.get(target);
  if (!depsMap) return;
  var dep = depsMap.get(key);
  if (!dep) return;
  dep.forEach(function(eff) { eff(); });
}

function reactive(obj) {
  return new Proxy(obj, {
    get: function(target, key, receiver) {
      track(target, key);
      return target[key];
    },
    set: function(target, key, value, receiver) {
      target[key] = value;
      trigger(target, key);
      return true;
    },
    has: function(target, key) {
      track(target, key);
      return key in target;
    },
    ownKeys: function(target) {
      return Object.getOwnPropertyNames(target);
    },
    getOwnPropertyDescriptor: function(target, key) {
      return Object.getOwnPropertyDescriptor(target, key);
    }
  });
}

function effect(fn) {
  var effectFn = function() {
    activeEffect = effectFn;
    fn();
    activeEffect = null;
  };
  effectFn();
  return effectFn;
}

var state = reactive({ count: 0, msg: "hello" });
var renders = 0;

effect(function() {
  renders++;
  console.log("render#" + renders + " count=" + state.count + " msg=" + state.msg);
});

state.count = 1;
state.count = 2;
state.msg = "world";
console.log("final renders=" + renders);

// Test: computed-like (lazy effect)
function computed(getter) {
  var value;
  var dirty = true;
  var eff = effect(function() {
    if (dirty) {
      value = getter();
      dirty = false;
    }
  });
  return {
    get value() { return value; }
  };
}

// Can't test computed easily without getter support, test manual pattern
var state2 = reactive({ x: 10, y: 20 });
var sum = 0;
effect(function() {
  sum = state2.x + state2.y;
  console.log("sum=" + sum);
});
state2.x = 100;
console.log("PASS");
