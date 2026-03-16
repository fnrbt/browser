// Minimal reproduction of Vue 3 mount failure
// This simulates what Vue 3's renderer does

// Polyfills our engine needs
if (!Object.getOwnPropertySymbols) {
  Object.getOwnPropertySymbols = function(obj) { return []; };
}

// Vue 3 creates VNodes which are plain objects
function createVNode(type, props, children) {
  return {
    type: type,
    props: props,
    children: children,
    el: null,
    shapeFlag: typeof type === "string" ? 1 : 4, // ELEMENT=1, STATEFUL_COMPONENT=4
    patchFlag: 0,
    key: null,
    component: null
  };
}

// Vue's patch function processes VNodes
function processElement(vnode, container) {
  var el = document.createElement(vnode.type);
  vnode.el = el;

  if (typeof vnode.children === "string") {
    el.textContent = vnode.children;
  } else if (Array.isArray(vnode.children)) {
    for (var i = 0; i < vnode.children.length; i++) {
      patch(vnode.children[i], el);
    }
  }

  container.appendChild(el);
}

function patch(vnode, container) {
  if (typeof vnode.type === "string") {
    processElement(vnode, container);
  }
}

// Test: simulate Vue mount
var container = document.createElement("div");
var vnode = createVNode("div", null, [
  createVNode("h1", null, "Hello"),
  createVNode("p", null, "World")
]);

try {
  patch(vnode, container);
  console.log("patch=ok");
  console.log("content=" + container.textContent);
} catch(e) {
  console.log("patchERR=" + e.message);
}

// Now test the actual pattern Vue uses with effects
// Vue 3's reactivity uses a global "activeEffect" pattern:
var activeEffect = null;
var targetMap = new WeakMap();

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
  dep.forEach(function(effect) { effect(); });
}

function reactive(obj) {
  return new Proxy(obj, {
    get: function(target, key, receiver) {
      track(target, key);
      var result = target[key];
      return result;
    },
    set: function(target, key, value, receiver) {
      target[key] = value;
      trigger(target, key);
      return true;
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
}

// Test reactive + effect
var state = reactive({ count: 0 });
var renderCount = 0;

effect(function() {
  renderCount++;
  console.log("render #" + renderCount + " count=" + state.count);
});

state.count = 1;
state.count = 2;
console.log("effect_test=ok, renders=" + renderCount);

// Test: the scheduler pattern Vue uses (queueJob + nextTick)
var queue = [];
var isFlushing = false;

function queueJob(job) {
  if (queue.indexOf(job) === -1) {
    queue.push(job);
  }
  if (!isFlushing) {
    isFlushing = true;
    Promise.resolve().then(flushJobs);
  }
}

function flushJobs() {
  var job;
  while (queue.length > 0) {
    job = queue.shift();
    job();
  }
  isFlushing = false;
}

var scheduledRenders = 0;
function myRender() {
  scheduledRenders++;
  console.log("scheduled render #" + scheduledRenders);
}

queueJob(myRender);
queueJob(myRender); // should be deduplicated
console.log("queued jobs");

// The promise microtask should fire
console.log("DONE");
