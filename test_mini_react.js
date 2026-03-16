// Mini React with Hooks (useState, useEffect, useMemo)
var passed = 0;
var failed = 0;
function test(name, fn) {
  try {
    var result = fn();
    if (result === true) { passed++; }
    else { console.log("FAIL: " + name + " => " + result); failed++; }
  } catch(e) { console.log("ERROR: " + name + " => " + e.message); failed++; }
}

// === Mini React Runtime ===
var currentComponent = null;
var hookIndex = 0;

function createComponent(renderFn) {
  var hooks = [];  // unified hooks array for all hook types
  var effects = [];
  var memos = [];
  var lastRendered = null;

  var component = {
    hooks: hooks,
    effects: effects,
    memos: memos,
    render: function() {
      currentComponent = component;
      hookIndex = 0;
      var result = renderFn();
      currentComponent = null;
      lastRendered = result;
      return result;
    },
    runEffects: function() {
      for (var i = 0; i < effects.length; i++) {
        var eff = effects[i];
        if (eff.pending) {
          if (eff.cleanup) eff.cleanup();
          eff.cleanup = eff.fn() || null;
          eff.pending = false;
        }
      }
    },
    unmount: function() {
      for (var i = 0; i < effects.length; i++) {
        if (effects[i].cleanup) effects[i].cleanup();
      }
    },
    getLastRendered: function() { return lastRendered; }
  };
  return component;
}

function useState(initial) {
  var comp = currentComponent;
  var idx = hookIndex++;

  if (idx >= comp.hooks.length) {
    comp.hooks.push({ type: "state", value: initial });
  }

  var hook = comp.hooks[idx];
  var setValue = function(newVal) {
    if (typeof newVal === "function") {
      hook.value = newVal(hook.value);
    } else {
      hook.value = newVal;
    }
  };

  return [hook.value, setValue];
}

function depsChanged(prevDeps, deps) {
  if (!prevDeps || !deps || prevDeps.length !== deps.length) return true;
  for (var i = 0; i < deps.length; i++) {
    if (prevDeps[i] !== deps[i]) return true;
  }
  return false;
}

function useEffect(fn, deps) {
  var comp = currentComponent;
  var idx = hookIndex++;

  if (idx >= comp.hooks.length) {
    var eff = { type: "effect", fn: fn, deps: deps, cleanup: null, pending: true };
    comp.hooks.push(eff);
    comp.effects.push(eff);
  } else {
    var hook = comp.hooks[idx];
    if (depsChanged(hook.deps, deps)) {
      hook.fn = fn;
      hook.deps = deps;
      hook.pending = true;
    }
  }
}

function useMemo(fn, deps) {
  var comp = currentComponent;
  var idx = hookIndex++;

  if (idx >= comp.hooks.length) {
    comp.hooks.push({ type: "memo", value: fn(), deps: deps });
    return comp.hooks[comp.hooks.length - 1].value;
  }

  var hook = comp.hooks[idx];
  if (depsChanged(hook.deps, deps)) {
    hook.value = fn();
    hook.deps = deps;
  }
  return hook.value;
}

function useCallback(fn, deps) {
  return useMemo(function() { return fn; }, deps);
}

// === Tests ===

test("useState basic", function() {
  var comp = createComponent(function() {
    var pair = useState(0);
    return { count: pair[0], setCount: pair[1] };
  });

  var r1 = comp.render();
  if (r1.count !== 0) return "initial not 0: " + r1.count;

  r1.setCount(5);
  var r2 = comp.render();
  if (r2.count !== 5) return "after set not 5: " + r2.count;

  return true;
});

test("useState with updater function", function() {
  var comp = createComponent(function() {
    var pair = useState(10);
    return { count: pair[0], setCount: pair[1] };
  });

  var r = comp.render();
  r.setCount(function(prev) { return prev + 1; });
  r.setCount(function(prev) { return prev + 1; });
  r.setCount(function(prev) { return prev + 1; });
  r = comp.render();
  return r.count === 13;
});

test("multiple useStates", function() {
  var comp = createComponent(function() {
    var name = useState("Alice");
    var age = useState(30);
    var active = useState(true);
    return {
      name: name[0], setName: name[1],
      age: age[0], setAge: age[1],
      active: active[0], setActive: active[1]
    };
  });

  var r = comp.render();
  if (r.name !== "Alice" || r.age !== 30 || r.active !== true) return "initial wrong";

  r.setName("Bob");
  r.setAge(25);
  r.setActive(false);
  r = comp.render();
  return r.name === "Bob" && r.age === 25 && r.active === false;
});

test("useEffect runs on mount", function() {
  var effectCount = 0;
  var comp = createComponent(function() {
    useEffect(function() {
      effectCount++;
    }, []);
    return effectCount;
  });

  comp.render();
  comp.runEffects();
  return effectCount === 1;
});

test("useEffect cleanup on unmount", function() {
  var cleaned = false;
  var comp = createComponent(function() {
    useEffect(function() {
      return function() { cleaned = true; };
    }, []);
    return null;
  });

  comp.render();
  comp.runEffects();
  if (cleaned) return "cleaned too early";

  comp.unmount();
  return cleaned === true;
});

test("useEffect deps trigger re-run", function() {
  var effectRuns = 0;
  var comp = createComponent(function() {
    var pair = useState(0);
    useEffect(function() {
      effectRuns++;
    }, [pair[0]]);
    return { count: pair[0], setCount: pair[1] };
  });

  comp.render();
  comp.runEffects();
  if (effectRuns !== 1) return "first run: " + effectRuns;

  // Re-render without state change
  comp.render();
  comp.runEffects();
  if (effectRuns !== 1) return "no-change run: " + effectRuns;

  // Change state
  var r = comp.render();
  r.setCount(1);
  comp.render();
  comp.runEffects();
  if (effectRuns !== 2) return "changed run: " + effectRuns;

  return true;
});

test("useMemo caches value", function() {
  var computeCount = 0;
  var comp = createComponent(function() {
    var pair = useState(5);
    var expensive = useMemo(function() {
      computeCount++;
      return pair[0] * pair[0];
    }, [pair[0]]);
    return { value: expensive, setInput: pair[1] };
  });

  comp.render();
  if (computeCount !== 1) return "first compute: " + computeCount;

  comp.render(); // same deps
  if (computeCount !== 1) return "cached compute: " + computeCount;

  var r = comp.render();
  r.setInput(10);
  r = comp.render();
  if (computeCount !== 2) return "recompute: " + computeCount;
  if (r.value !== 100) return "wrong value: " + r.value;

  return true;
});

test("useCallback identity", function() {
  var comp = createComponent(function() {
    var pair = useState(0);
    var cb = useCallback(function() { return pair[0]; }, [pair[0]]);
    return { callback: cb, setCount: pair[1] };
  });

  var r1 = comp.render();
  var cb1 = r1.callback;
  var r2 = comp.render();
  var cb2 = r2.callback;
  // Same deps → same callback
  if (cb1 !== cb2) return "callback changed without dep change";

  r2.setCount(1);
  var r3 = comp.render();
  var cb3 = r3.callback;
  // Changed deps → new callback
  if (cb2 === cb3) return "callback same after dep change";

  return true;
});

// === Complex: Todo App with hooks ===
test("todo app with hooks", function() {
  // Use an external counter for IDs (like React, closures over stale state require re-render between mutations)
  var nextIdCounter = 1;
  var comp = createComponent(function() {
    var todos = useState([]);
    var filter = useState("all");

    var addTodo = function(text) {
      var id = nextIdCounter++;
      todos[1](function(prev) {
        return prev.concat([{ id: id, text: text, done: false }]);
      });
    };

    var toggleTodo = function(id) {
      todos[1](function(prev) {
        return prev.map(function(t) {
          if (t.id === id) return { id: t.id, text: t.text, done: !t.done };
          return t;
        });
      });
    };

    var filteredTodos = useMemo(function() {
      if (filter[0] === "done") return todos[0].filter(function(t) { return t.done; });
      if (filter[0] === "active") return todos[0].filter(function(t) { return !t.done; });
      return todos[0];
    }, [todos[0], filter[0]]);

    return {
      todos: todos[0],
      filteredTodos: filteredTodos,
      addTodo: addTodo,
      toggleTodo: toggleTodo,
      filter: filter[0],
      setFilter: filter[1]
    };
  });

  var r = comp.render();
  r.addTodo("Learn JS");
  r.addTodo("Build app");
  r.addTodo("Ship it");
  r = comp.render();
  if (r.todos.length !== 3) return "expected 3 todos: " + r.todos.length;

  r.toggleTodo(1);
  r.toggleTodo(3);
  r = comp.render();

  r.setFilter("done");
  r = comp.render();
  if (r.filteredTodos.length !== 2) return "expected 2 done: " + r.filteredTodos.length;

  r.setFilter("active");
  r = comp.render();
  if (r.filteredTodos.length !== 1) return "expected 1 active: " + r.filteredTodos.length;
  if (r.filteredTodos[0].text !== "Build app") return "wrong active: " + r.filteredTodos[0].text;

  return true;
});

// === Complex: Counter with derived state ===
test("derived state", function() {
  var comp = createComponent(function() {
    var items = useState([10, 20, 30, 40, 50]);

    var stats = useMemo(function() {
      var arr = items[0];
      var sum = arr.reduce(function(a, b) { return a + b; }, 0);
      var avg = sum / arr.length;
      var min = arr.reduce(function(a, b) { return a < b ? a : b; }, arr[0]);
      var max = arr.reduce(function(a, b) { return a > b ? a : b; }, arr[0]);
      return { sum: sum, avg: avg, min: min, max: max, count: arr.length };
    }, [items[0]]);

    return { items: items[0], setItems: items[1], stats: stats };
  });

  var r = comp.render();
  if (r.stats.sum !== 150) return "sum: " + r.stats.sum;
  if (r.stats.avg !== 30) return "avg: " + r.stats.avg;
  if (r.stats.min !== 10) return "min: " + r.stats.min;
  if (r.stats.max !== 50) return "max: " + r.stats.max;

  r.setItems([1, 2, 3]);
  r = comp.render();
  return r.stats.sum === 6 && r.stats.avg === 2 && r.stats.count === 3;
});

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
if (failed > 0) console.log(failed + " FAILED");
else console.log("ALL PASSED");
