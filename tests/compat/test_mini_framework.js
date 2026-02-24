// Tier 3: Real-world library patterns - observable, state mgmt, router, DI, FSM
// Run: dotnet run --project js -- --run tests/compat/test_mini_framework.js

var passed = 0;
var failed = 0;

function assert(cond, msg) {
  if (cond) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg);
  }
}

function assertEquals(actual, expected, msg) {
  if (actual === expected) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg + " (expected " + expected + ", got " + actual + ")");
  }
}

function assertArrayEquals(actual, expected, msg) {
  if (actual.length !== expected.length) {
    failed = failed + 1;
    console.log("FAIL: " + msg + " (length " + actual.length + " != " + expected.length + ")");
    return;
  }
  for (var i = 0; i < actual.length; i++) {
    if (actual[i] !== expected[i]) {
      failed = failed + 1;
      console.log("FAIL: " + msg + " (index " + i + ": " + actual[i] + " != " + expected[i] + ")");
      return;
    }
  }
  passed = passed + 1;
}

// ============================================================
// 1. Observable / Pub-Sub with operators
// ============================================================

function Observable() {
  return {
    subscribers: [],
    subscribe: function(fn) {
      this.subscribers.push(fn);
      var self = this;
      return {
        unsubscribe: function() {
          var idx = self.subscribers.indexOf(fn);
          if (idx >= 0) self.subscribers.splice(idx, 1);
        }
      };
    },
    emit: function(value) {
      for (var i = 0; i < this.subscribers.length; i++) {
        this.subscribers[i](value);
      }
    },
    map: function(fn) {
      var child = Observable();
      var self = this;
      self.subscribe(function(value) {
        child.emit(fn(value));
      });
      return child;
    },
    filter: function(pred) {
      var child = Observable();
      var self = this;
      self.subscribe(function(value) {
        if (pred(value)) child.emit(value);
      });
      return child;
    },
    scan: function(fn, init) {
      var child = Observable();
      var acc = init;
      var self = this;
      self.subscribe(function(value) {
        acc = fn(acc, value);
        child.emit(acc);
      });
      return child;
    }
  };
}

// Test basic pub-sub
var obs = Observable();
var received = [];
obs.subscribe(function(v) { received.push(v); });
obs.emit(1);
obs.emit(2);
obs.emit(3);
assertArrayEquals(received, [1, 2, 3], "observable basic emit");

// Test unsubscribe
var obs2 = Observable();
var received2 = [];
var sub = obs2.subscribe(function(v) { received2.push(v); });
obs2.emit("a");
sub.unsubscribe();
obs2.emit("b");
assertArrayEquals(received2, ["a"], "observable unsubscribe");

// Test map operator
var obs3 = Observable();
var mapped = [];
obs3.map(function(x) { return x * 2; }).subscribe(function(v) { mapped.push(v); });
obs3.emit(5);
obs3.emit(10);
assertArrayEquals(mapped, [10, 20], "observable map");

// Test filter operator
var obs4 = Observable();
var filtered = [];
obs4.filter(function(x) { return x > 3; }).subscribe(function(v) { filtered.push(v); });
obs4.emit(1);
obs4.emit(5);
obs4.emit(2);
obs4.emit(8);
assertArrayEquals(filtered, [5, 8], "observable filter");

// Test scan operator
var obs5 = Observable();
var scanned = [];
obs5.scan(function(acc, v) { return acc + v; }, 0).subscribe(function(v) { scanned.push(v); });
obs5.emit(1);
obs5.emit(2);
obs5.emit(3);
assertArrayEquals(scanned, [1, 3, 6], "observable scan");

// Test chained operators
var obs6 = Observable();
var chainResult = [];
obs6
  .filter(function(x) { return x % 2 === 0; })
  .map(function(x) { return x * 10; })
  .subscribe(function(v) { chainResult.push(v); });
obs6.emit(1);
obs6.emit(2);
obs6.emit(3);
obs6.emit(4);
assertArrayEquals(chainResult, [20, 40], "observable chain filter->map");

// ============================================================
// 2. Redux-like state management
// ============================================================

function createStore(reducer, initialState, middlewares) {
  var state = initialState;
  var listeners = [];

  function getState() { return state; }

  function subscribe(fn) {
    listeners.push(fn);
    return function() {
      var idx = listeners.indexOf(fn);
      if (idx >= 0) listeners.splice(idx, 1);
    };
  }

  function dispatch(action) {
    if (middlewares && middlewares.length > 0) {
      // Run each middleware in order, then apply reducer
      var finalAction = action;
      for (var m = 0; m < middlewares.length; m++) {
        var captured = null;
        middlewares[m](getState, function(a) { captured = a; }, finalAction);
        if (captured !== null) finalAction = captured;
      }
      state = reducer(state, finalAction);
      for (var j = 0; j < listeners.length; j++) {
        listeners[j](state);
      }
    } else {
      state = reducer(state, action);
      for (var k = 0; k < listeners.length; k++) {
        listeners[k](state);
      }
    }
  }

  return { getState: getState, subscribe: subscribe, dispatch: dispatch };
}

// Counter reducer
function counterReducer(state, action) {
  if (action.type === "INCREMENT") return { count: state.count + 1 };
  if (action.type === "DECREMENT") return { count: state.count - 1 };
  if (action.type === "ADD") return { count: state.count + action.payload };
  return state;
}

var store = createStore(counterReducer, { count: 0 });
assertEquals(store.getState().count, 0, "store initial state");

store.dispatch({ type: "INCREMENT" });
assertEquals(store.getState().count, 1, "store after increment");

store.dispatch({ type: "ADD", payload: 5 });
assertEquals(store.getState().count, 6, "store after add 5");

store.dispatch({ type: "DECREMENT" });
assertEquals(store.getState().count, 5, "store after decrement");

// Test listener
var stateHistory = [];
var unsub = store.subscribe(function(s) { stateHistory.push(s.count); });
store.dispatch({ type: "INCREMENT" });
store.dispatch({ type: "INCREMENT" });
assertEquals(stateHistory.length, 2, "listener called twice");
assertEquals(stateHistory[0], 6, "listener state 1");
assertEquals(stateHistory[1], 7, "listener state 2");

unsub();
store.dispatch({ type: "INCREMENT" });
assertEquals(stateHistory.length, 2, "listener unsubscribed");

// Test with middleware (logger)
var loggedActions = [];
function logMiddleware(getState, next, action) {
  loggedActions.push(action.type);
  next(action);
}

var store2 = createStore(counterReducer, { count: 0 }, [logMiddleware]);
store2.dispatch({ type: "INCREMENT" });
store2.dispatch({ type: "ADD", payload: 10 });
assertEquals(loggedActions.length, 2, "middleware logged 2 actions");
assertEquals(loggedActions[0], "INCREMENT", "middleware logged INCREMENT");
assertEquals(loggedActions[1], "ADD", "middleware logged ADD");
assertEquals(store2.getState().count, 11, "store2 state with middleware");

// Todo list reducer
function todoReducer(state, action) {
  if (action.type === "ADD_TODO") {
    var newTodos = state.todos.slice();
    newTodos.push({ id: state.nextId, text: action.text, done: false });
    return { todos: newTodos, nextId: state.nextId + 1 };
  }
  if (action.type === "TOGGLE_TODO") {
    var toggled = state.todos.map(function(t) {
      if (t.id === action.id) {
        return { id: t.id, text: t.text, done: !t.done };
      }
      return t;
    });
    return { todos: toggled, nextId: state.nextId };
  }
  if (action.type === "REMOVE_TODO") {
    var remaining = state.todos.filter(function(t) { return t.id !== action.id; });
    return { todos: remaining, nextId: state.nextId };
  }
  return state;
}

var todoStore = createStore(todoReducer, { todos: [], nextId: 1 });
todoStore.dispatch({ type: "ADD_TODO", text: "Buy milk" });
todoStore.dispatch({ type: "ADD_TODO", text: "Write code" });
todoStore.dispatch({ type: "ADD_TODO", text: "Read book" });
assertEquals(todoStore.getState().todos.length, 3, "todo count");
assertEquals(todoStore.getState().todos[0].text, "Buy milk", "todo 1 text");

todoStore.dispatch({ type: "TOGGLE_TODO", id: 2 });
assert(todoStore.getState().todos[1].done, "todo 2 toggled");
assert(!todoStore.getState().todos[0].done, "todo 1 not toggled");

todoStore.dispatch({ type: "REMOVE_TODO", id: 1 });
assertEquals(todoStore.getState().todos.length, 2, "todo removed");
assertEquals(todoStore.getState().todos[0].text, "Write code", "first todo after remove");

// ============================================================
// 3. Simple Router (path matching, parameter extraction)
// ============================================================

function createRouter() {
  var routes = [];
  return {
    add: function(pattern, handler) {
      // Convert pattern like "/users/:id/posts/:postId" to regex-like matching
      var parts = pattern.split("/");
      routes.push({ parts: parts, handler: handler, pattern: pattern });
    },
    match: function(path) {
      var pathParts = path.split("/");
      for (var i = 0; i < routes.length; i++) {
        var route = routes[i];
        if (route.parts.length !== pathParts.length) continue;
        var params = {};
        var matched = true;
        for (var j = 0; j < route.parts.length; j++) {
          if (route.parts[j][0] === ":") {
            params[route.parts[j].slice(1)] = pathParts[j];
          } else if (route.parts[j] !== pathParts[j]) {
            matched = false;
            break;
          }
        }
        if (matched) {
          return { handler: route.handler, params: params, pattern: route.pattern };
        }
      }
      return null;
    }
  };
}

var router = createRouter();
var routeResults = [];

router.add("/users", function(params) { routeResults.push("list users"); });
router.add("/users/:id", function(params) { routeResults.push("user " + params.id); });
router.add("/users/:id/posts/:postId", function(params) {
  routeResults.push("user " + params.id + " post " + params.postId);
});

var m1 = router.match("/users");
assert(m1 !== null, "router match /users");
m1.handler(m1.params);

var m2 = router.match("/users/42");
assert(m2 !== null, "router match /users/42");
assertEquals(m2.params.id, "42", "router param id");
m2.handler(m2.params);

var m3 = router.match("/users/7/posts/99");
assert(m3 !== null, "router match /users/7/posts/99");
assertEquals(m3.params.id, "7", "router param id nested");
assertEquals(m3.params.postId, "99", "router param postId");
m3.handler(m3.params);

var m4 = router.match("/unknown");
assertEquals(m4, null, "router no match");

assertArrayEquals(routeResults, ["list users", "user 42", "user 7 post 99"], "router results");

// ============================================================
// 4. Dependency Injection Container
// ============================================================

function createContainer() {
  var factories = {};
  var singletons = {};
  var isSingleton = {};

  return {
    register: function(name, factory, singleton) {
      factories[name] = factory;
      isSingleton[name] = singleton === true;
    },
    resolve: function(name) {
      if (singletons[name] !== undefined) return singletons[name];
      if (!factories[name]) throw "No registration for: " + name;
      var instance = factories[name](this);
      if (isSingleton[name]) {
        singletons[name] = instance;
      }
      return instance;
    }
  };
}

var container = createContainer();

container.register("config", function() {
  return { dbHost: "localhost", dbPort: 5432 };
}, true);

container.register("logger", function() {
  var logs = [];
  return {
    log: function(msg) { logs.push(msg); },
    getLogs: function() { return logs; }
  };
}, true);

container.register("db", function(c) {
  var config = c.resolve("config");
  var logger = c.resolve("logger");
  return {
    connect: function() {
      logger.log("Connecting to " + config.dbHost + ":" + config.dbPort);
      return true;
    }
  };
});

container.register("userService", function(c) {
  var db = c.resolve("db");
  var logger = c.resolve("logger");
  return {
    getUser: function(id) {
      db.connect();
      logger.log("Getting user " + id);
      return { id: id, name: "User" + id };
    }
  };
});

var userSvc = container.resolve("userService");
var user = userSvc.getUser(42);
assertEquals(user.id, 42, "DI user id");
assertEquals(user.name, "User42", "DI user name");

var logger = container.resolve("logger");
assertEquals(logger.getLogs().length, 2, "DI logger logged 2 messages");
assertEquals(logger.getLogs()[0], "Connecting to localhost:5432", "DI log connect");
assertEquals(logger.getLogs()[1], "Getting user 42", "DI log getUser");

// Singleton test - same logger instance
var logger2 = container.resolve("logger");
assert(logger === logger2, "DI singleton same instance");

// ============================================================
// 5. Builder Pattern with Validation
// ============================================================

function QueryBuilder() {
  return {
    _table: null,
    _conditions: [],
    _orderBy: null,
    _limit: null,
    _fields: ["*"],

    from: function(table) {
      this._table = table;
      return this;
    },
    select: function() {
      this._fields = [];
      for (var i = 0; i < arguments.length; i++) {
        this._fields.push(arguments[i]);
      }
      return this;
    },
    where: function(condition) {
      this._conditions.push(condition);
      return this;
    },
    orderBy: function(field, dir) {
      this._orderBy = field + " " + (dir || "ASC");
      return this;
    },
    limit: function(n) {
      this._limit = n;
      return this;
    },
    build: function() {
      if (!this._table) throw "Table is required";
      var sql = "SELECT " + this._fields.join(", ") + " FROM " + this._table;
      if (this._conditions.length > 0) {
        sql = sql + " WHERE " + this._conditions.join(" AND ");
      }
      if (this._orderBy) {
        sql = sql + " ORDER BY " + this._orderBy;
      }
      if (this._limit !== null) {
        sql = sql + " LIMIT " + this._limit;
      }
      return sql;
    }
  };
}

var q1 = QueryBuilder().from("users").build();
assertEquals(q1, "SELECT * FROM users", "builder simple");

var q2 = QueryBuilder()
  .from("users")
  .select("name", "email")
  .where("age > 18")
  .where("active = 1")
  .orderBy("name", "ASC")
  .limit(10)
  .build();
assertEquals(q2,
  "SELECT name, email FROM users WHERE age > 18 AND active = 1 ORDER BY name ASC LIMIT 10",
  "builder complex");

// Validation
var threw = false;
try {
  QueryBuilder().build();
} catch (e) {
  threw = true;
}
assert(threw, "builder validation throws without table");

// ============================================================
// 6. Task Runner Queue (synchronous simulation)
// ============================================================

function createTaskRunner() {
  var queue = [];
  var results = [];
  var running = false;

  return {
    add: function(name, fn, deps) {
      queue.push({ name: name, fn: fn, deps: deps || [], done: false, result: null });
    },
    run: function() {
      var completed = {};
      var maxIter = queue.length * queue.length;
      var iter = 0;
      while (Object.keys(completed).length < queue.length && iter < maxIter) {
        iter = iter + 1;
        for (var i = 0; i < queue.length; i++) {
          var task = queue[i];
          if (task.done) continue;
          var depsReady = true;
          for (var d = 0; d < task.deps.length; d++) {
            if (!completed[task.deps[d]]) {
              depsReady = false;
              break;
            }
          }
          if (depsReady) {
            task.result = task.fn(completed);
            task.done = true;
            completed[task.name] = task.result;
            results.push(task.name);
          }
        }
      }
      return completed;
    },
    getOrder: function() { return results; }
  };
}

var runner = createTaskRunner();
runner.add("fetchData", function() { return [1, 2, 3]; });
runner.add("transform", function(deps) {
  return deps.fetchData.map(function(x) { return x * 10; });
}, ["fetchData"]);
runner.add("validate", function(deps) {
  return deps.transform.every(function(x) { return x > 0; });
}, ["transform"]);
runner.add("format", function(deps) {
  return deps.transform.join(", ");
}, ["transform"]);
runner.add("report", function(deps) {
  return "Valid: " + deps.validate + ", Data: " + deps.format;
}, ["validate", "format"]);

var completed = runner.run();
assertArrayEquals(completed.fetchData, [1, 2, 3], "task runner fetchData");
assertArrayEquals(completed.transform, [10, 20, 30], "task runner transform");
assertEquals(completed.validate, true, "task runner validate");
assertEquals(completed.format, "10, 20, 30", "task runner format");
assertEquals(completed.report, "Valid: true, Data: 10, 20, 30", "task runner report");

// Check ordering (fetchData before transform, transform before validate/format)
var order = runner.getOrder();
assert(order.indexOf("fetchData") < order.indexOf("transform"), "task order: fetch before transform");
assert(order.indexOf("transform") < order.indexOf("validate"), "task order: transform before validate");
assert(order.indexOf("transform") < order.indexOf("format"), "task order: transform before format");
assert(order.indexOf("validate") < order.indexOf("report"), "task order: validate before report");
assert(order.indexOf("format") < order.indexOf("report"), "task order: format before report");

// ============================================================
// 7. Mini Template Engine
// ============================================================

function renderTemplate(template, data) {
  var result = "";
  var i = 0;
  while (i < template.length) {
    if (i < template.length - 1 && template[i] === "{" && template[i + 1] === "{") {
      // Find closing }}
      var end = template.indexOf("}}", i + 2);
      if (end === -1) {
        result = result + template[i];
        i = i + 1;
        continue;
      }
      var expr = template.slice(i + 2, end).trim();
      // Handle dot notation
      var parts = expr.split(".");
      var value = data;
      for (var p = 0; p < parts.length; p++) {
        if (value === null || value === undefined) break;
        value = value[parts[p]];
      }
      result = result + (value !== undefined && value !== null ? value : "");
      i = end + 2;
    } else {
      result = result + template[i];
      i = i + 1;
    }
  }
  return result;
}

assertEquals(
  renderTemplate("Hello, {{name}}!", { name: "World" }),
  "Hello, World!",
  "template simple"
);

assertEquals(
  renderTemplate("{{user.name}} is {{user.age}} years old", { user: { name: "Alice", age: 30 } }),
  "Alice is 30 years old",
  "template dot notation"
);

assertEquals(
  renderTemplate("No vars here", {}),
  "No vars here",
  "template no vars"
);

assertEquals(
  renderTemplate("{{missing}} value", {}),
  " value",
  "template missing var"
);

assertEquals(
  renderTemplate("{{a}} + {{b}} = {{c}}", { a: 1, b: 2, c: 3 }),
  "1 + 2 = 3",
  "template multiple vars"
);

// ============================================================
// 8. Event-Driven Finite State Machine
// ============================================================

function createFSM(config) {
  var currentState = config.initial;
  var history = [currentState];
  var listeners = [];

  return {
    getState: function() { return currentState; },
    getHistory: function() { return history; },
    onTransition: function(fn) { listeners.push(fn); },
    send: function(event) {
      var stateConfig = config.states[currentState];
      if (!stateConfig || !stateConfig.on || !stateConfig.on[event]) {
        return false;
      }
      var transition = stateConfig.on[event];
      var target = typeof transition === "string" ? transition : transition.target;
      var guard = typeof transition === "object" ? transition.guard : null;

      if (guard && !guard()) return false;

      var prev = currentState;
      currentState = target;
      history.push(currentState);

      // Run onExit
      if (stateConfig.onExit) stateConfig.onExit();

      // Run onEnter
      var newConfig = config.states[currentState];
      if (newConfig && newConfig.onEnter) newConfig.onEnter();

      // Notify listeners
      for (var i = 0; i < listeners.length; i++) {
        listeners[i](prev, event, currentState);
      }
      return true;
    },
    can: function(event) {
      var stateConfig = config.states[currentState];
      return !!(stateConfig && stateConfig.on && stateConfig.on[event]);
    }
  };
}

// Traffic light FSM
var trafficLight = createFSM({
  initial: "green",
  states: {
    green: { on: { TIMER: "yellow" } },
    yellow: { on: { TIMER: "red" } },
    red: { on: { TIMER: "green" } }
  }
});

assertEquals(trafficLight.getState(), "green", "FSM initial state");
assert(trafficLight.can("TIMER"), "FSM can TIMER from green");

trafficLight.send("TIMER");
assertEquals(trafficLight.getState(), "yellow", "FSM green -> yellow");

trafficLight.send("TIMER");
assertEquals(trafficLight.getState(), "red", "FSM yellow -> red");

trafficLight.send("TIMER");
assertEquals(trafficLight.getState(), "green", "FSM red -> green");

assertArrayEquals(trafficLight.getHistory(), ["green", "yellow", "red", "green"], "FSM history");

// Door FSM with guards and actions
var doorLog = [];
var door = createFSM({
  initial: "closed",
  states: {
    closed: {
      on: {
        OPEN: "open",
        LOCK: "locked"
      },
      onEnter: function() { doorLog.push("entered closed"); }
    },
    open: {
      on: {
        CLOSE: "closed"
      },
      onEnter: function() { doorLog.push("entered open"); }
    },
    locked: {
      on: {
        UNLOCK: "closed"
      },
      onEnter: function() { doorLog.push("entered locked"); }
    }
  }
});

assertEquals(door.getState(), "closed", "door initial closed");
door.send("OPEN");
assertEquals(door.getState(), "open", "door opened");
assertEquals(doorLog[0], "entered open", "door onEnter open");

door.send("CLOSE");
assertEquals(door.getState(), "closed", "door closed again");

door.send("LOCK");
assertEquals(door.getState(), "locked", "door locked");

// Can't open a locked door
assert(!door.can("OPEN"), "can't OPEN from locked");
var result = door.send("OPEN");
assertEquals(result, false, "send OPEN from locked fails");
assertEquals(door.getState(), "locked", "still locked");

door.send("UNLOCK");
assertEquals(door.getState(), "closed", "door unlocked to closed");

// ============================================================
// 9. Middleware Pipeline
// ============================================================

function createPipeline() {
  var middlewares = [];

  return {
    use: function(fn) {
      middlewares.push(fn);
    },
    execute: function(context) {
      var index = 0;
      function next() {
        if (index < middlewares.length) {
          var fn = middlewares[index];
          index = index + 1;
          fn(context, next);
        }
      }
      next();
      return context;
    }
  };
}

var pipeline = createPipeline();
pipeline.use(function(ctx, next) {
  ctx.steps.push("auth");
  ctx.user = "admin";
  next();
});
pipeline.use(function(ctx, next) {
  ctx.steps.push("validate");
  ctx.valid = true;
  next();
});
pipeline.use(function(ctx, next) {
  ctx.steps.push("process");
  ctx.result = "done";
  next();
});
pipeline.use(function(ctx, next) {
  ctx.steps.push("log");
  next();
});

var ctx = pipeline.execute({ steps: [] });
assertArrayEquals(ctx.steps, ["auth", "validate", "process", "log"], "pipeline order");
assertEquals(ctx.user, "admin", "pipeline auth");
assertEquals(ctx.valid, true, "pipeline validate");
assertEquals(ctx.result, "done", "pipeline process");

// Pipeline with short-circuit
var pipeline2 = createPipeline();
pipeline2.use(function(ctx, next) {
  ctx.steps.push("check");
  if (!ctx.authorized) {
    ctx.error = "unauthorized";
    // Don't call next() — short-circuit
  } else {
    next();
  }
});
pipeline2.use(function(ctx, next) {
  ctx.steps.push("work");
  next();
});

var ctx2 = pipeline2.execute({ steps: [], authorized: false });
assertArrayEquals(ctx2.steps, ["check"], "pipeline short-circuit steps");
assertEquals(ctx2.error, "unauthorized", "pipeline short-circuit error");

var ctx3 = pipeline2.execute({ steps: [], authorized: true });
assertArrayEquals(ctx3.steps, ["check", "work"], "pipeline pass-through steps");

// ============================================================
// 10. Event Emitter (with once, removeListener)
// ============================================================

function EventEmitter() {
  return {
    _events: {},
    on: function(event, fn) {
      if (!this._events[event]) this._events[event] = [];
      this._events[event].push({ fn: fn, once: false });
      return this;
    },
    once: function(event, fn) {
      if (!this._events[event]) this._events[event] = [];
      this._events[event].push({ fn: fn, once: true });
      return this;
    },
    off: function(event, fn) {
      if (!this._events[event]) return this;
      this._events[event] = this._events[event].filter(function(e) { return e.fn !== fn; });
      return this;
    },
    emit: function(event) {
      if (!this._events[event]) return;
      var args = [];
      for (var i = 1; i < arguments.length; i++) {
        args.push(arguments[i]);
      }
      var handlers = this._events[event].slice();
      var toRemove = [];
      for (var j = 0; j < handlers.length; j++) {
        handlers[j].fn.apply(null, args);
        if (handlers[j].once) toRemove.push(handlers[j]);
      }
      for (var k = 0; k < toRemove.length; k++) {
        var idx = this._events[event].indexOf(toRemove[k]);
        if (idx >= 0) this._events[event].splice(idx, 1);
      }
    },
    listenerCount: function(event) {
      if (!this._events[event]) return 0;
      return this._events[event].length;
    }
  };
}

var emitter = EventEmitter();
var clicks = [];
var handler = function(x) { clicks.push(x); };
emitter.on("click", handler);
emitter.emit("click", 1);
emitter.emit("click", 2);
assertArrayEquals(clicks, [1, 2], "emitter on");

emitter.off("click", handler);
emitter.emit("click", 3);
assertArrayEquals(clicks, [1, 2], "emitter off");

// Test once
var onceVals = [];
emitter.once("ping", function(v) { onceVals.push(v); });
emitter.emit("ping", "a");
emitter.emit("ping", "b");
assertArrayEquals(onceVals, ["a"], "emitter once");
assertEquals(emitter.listenerCount("ping"), 0, "emitter once removed");

// ============================================================
// 11. Linked HashMap (insertion-ordered map)
// ============================================================

function LinkedHashMap() {
  return {
    _data: {},
    _order: [],
    set: function(key, value) {
      if (this._data[key] === undefined) {
        this._order.push(key);
      }
      this._data[key] = value;
      return this;
    },
    get: function(key) {
      return this._data[key];
    },
    has: function(key) {
      return this._data[key] !== undefined;
    },
    remove: function(key) {
      if (this._data[key] === undefined) return false;
      this._data[key] = undefined;
      var idx = this._order.indexOf(key);
      if (idx >= 0) this._order.splice(idx, 1);
      return true;
    },
    keys: function() { return this._order.slice(); },
    values: function() {
      var self = this;
      return this._order.map(function(k) { return self._data[k]; });
    },
    size: function() { return this._order.length; },
    forEach: function(fn) {
      for (var i = 0; i < this._order.length; i++) {
        var k = this._order[i];
        fn(k, this._data[k], i);
      }
    }
  };
}

var lhm = LinkedHashMap();
lhm.set("c", 3).set("a", 1).set("b", 2);
assertArrayEquals(lhm.keys(), ["c", "a", "b"], "LinkedHashMap order preserved");
assertArrayEquals(lhm.values(), [3, 1, 2], "LinkedHashMap values order");
assertEquals(lhm.size(), 3, "LinkedHashMap size");
assertEquals(lhm.get("a"), 1, "LinkedHashMap get");

lhm.remove("a");
assertArrayEquals(lhm.keys(), ["c", "b"], "LinkedHashMap after delete");
assertEquals(lhm.size(), 2, "LinkedHashMap size after delete");

// ============================================================
// 12. Trie data structure
// ============================================================

function createTrie() {
  return { children: {}, isEnd: false };
}

function trieInsert(trie, word) {
  var node = trie;
  for (var i = 0; i < word.length; i++) {
    var ch = word[i];
    if (!node.children[ch]) {
      node.children[ch] = { children: {}, isEnd: false };
    }
    node = node.children[ch];
  }
  node.isEnd = true;
}

function trieSearch(trie, word) {
  var node = trie;
  for (var i = 0; i < word.length; i++) {
    var ch = word[i];
    if (!node.children[ch]) return false;
    node = node.children[ch];
  }
  return node.isEnd;
}

function trieStartsWith(trie, prefix) {
  var node = trie;
  for (var i = 0; i < prefix.length; i++) {
    var ch = prefix[i];
    if (!node.children[ch]) return false;
    node = node.children[ch];
  }
  return true;
}

var trie = createTrie();
trieInsert(trie, "apple");
trieInsert(trie, "app");
trieInsert(trie, "banana");
trieInsert(trie, "band");

assert(trieSearch(trie, "apple"), "trie search apple");
assert(trieSearch(trie, "app"), "trie search app");
assert(!trieSearch(trie, "ap"), "trie search ap (not word)");
assert(trieStartsWith(trie, "ap"), "trie startsWith ap");
assert(trieStartsWith(trie, "ban"), "trie startsWith ban");
assert(!trieStartsWith(trie, "cat"), "trie startsWith cat (false)");
assert(trieSearch(trie, "band"), "trie search band");
assert(!trieSearch(trie, "bandana"), "trie search bandana (not inserted)");

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
