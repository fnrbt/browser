// Mini state management library (Redux-like pattern)
var passed = 0;
var failed = 0;
function test(name, fn) {
  try {
    var result = fn();
    if (result === true) { passed++; }
    else { console.log("FAIL: " + name + " => " + result); failed++; }
  } catch(e) { console.log("ERROR: " + name + " => " + e.message); failed++; }
}

// Store implementation
function createStore(reducer, initialState) {
  var state = initialState;
  var listeners = [];

  return {
    getState: function() { return state; },
    dispatch: function(action) {
      state = reducer(state, action);
      for (var i = 0; i < listeners.length; i++) listeners[i](state);
      return action;
    },
    subscribe: function(listener) {
      listeners.push(listener);
      return function unsubscribe() {
        var idx = listeners.indexOf(listener);
        if (idx >= 0) listeners.splice(idx, 1);
      };
    }
  };
}

// combineReducers
function combineReducers(reducerMap) {
  var keys = Object.keys(reducerMap);
  return function(state, action) {
    if (state === undefined) state = {};
    var nextState = {};
    var changed = false;
    for (var i = 0; i < keys.length; i++) {
      var key = keys[i];
      var reducer = reducerMap[key];
      var prevSlice = state[key];
      var nextSlice = reducer(prevSlice, action);
      nextState[key] = nextSlice;
      if (nextSlice !== prevSlice) changed = true;
    }
    return changed ? nextState : state;
  };
}

// Test reducers
function counterReducer(state, action) {
  if (state === undefined) state = 0;
  if (action.type === "INCREMENT") return state + 1;
  if (action.type === "DECREMENT") return state - 1;
  if (action.type === "ADD") return state + action.payload;
  return state;
}

function todosReducer(state, action) {
  if (state === undefined) state = [];
  if (action.type === "ADD_TODO") return state.concat([{ id: action.id, text: action.text, done: false }]);
  if (action.type === "TOGGLE_TODO") return state.map(function(t) {
    if (t.id === action.id) return { id: t.id, text: t.text, done: !t.done };
    return t;
  });
  return state;
}

// Tests
test("basic store", function() {
  var store = createStore(counterReducer, 0);
  store.dispatch({ type: "INCREMENT" });
  store.dispatch({ type: "INCREMENT" });
  store.dispatch({ type: "DECREMENT" });
  return store.getState() === 1;
});

test("subscribe + unsubscribe", function() {
  var store = createStore(counterReducer, 0);
  var log = [];
  var unsub = store.subscribe(function(state) { log.push(state); });
  store.dispatch({ type: "INCREMENT" });
  store.dispatch({ type: "INCREMENT" });
  unsub();
  store.dispatch({ type: "INCREMENT" });
  return log.join(",") === "1,2" && store.getState() === 3;
});

test("combineReducers", function() {
  var rootReducer = combineReducers({
    counter: counterReducer,
    todos: todosReducer
  });
  var store = createStore(rootReducer, undefined);
  store.dispatch({ type: "@@INIT" });

  store.dispatch({ type: "INCREMENT" });
  store.dispatch({ type: "ADD_TODO", id: 1, text: "Learn JS" });
  store.dispatch({ type: "ADD_TODO", id: 2, text: "Build app" });
  store.dispatch({ type: "TOGGLE_TODO", id: 1 });

  var state = store.getState();
  return state.counter === 1 &&
         state.todos.length === 2 &&
         state.todos[0].done === true &&
         state.todos[1].done === false;
});

test("dispatch returns action", function() {
  var store = createStore(counterReducer, 0);
  var action = store.dispatch({ type: "ADD", payload: 5 });
  return action.type === "ADD" && action.payload === 5 && store.getState() === 5;
});

// Middleware pattern
function applyMiddleware() {
  var middlewares = Array.prototype.slice.call(arguments);
  return function(createStoreFn) {
    return function(reducer, initialState) {
      var store = createStoreFn(reducer, initialState);
      var dispatch = store.dispatch;

      var middlewareAPI = {
        getState: store.getState,
        dispatch: function(action) { return dispatch(action); }
      };

      var chain = middlewares.map(function(middleware) {
        return middleware(middlewareAPI);
      });

      // Compose chain
      dispatch = chain.reduceRight(function(next, fn) {
        return fn(next);
      }, store.dispatch);

      return {
        getState: store.getState,
        dispatch: dispatch,
        subscribe: store.subscribe
      };
    };
  };
}

test("middleware", function() {
  var log = [];
  var logger = function(store) {
    return function(next) {
      return function(action) {
        log.push("before:" + action.type);
        var result = next(action);
        log.push("after:" + store.getState());
        return result;
      };
    };
  };

  var enhancedCreate = applyMiddleware(logger)(createStore);
  var store = enhancedCreate(counterReducer, 0);
  store.dispatch({ type: "INCREMENT" });
  store.dispatch({ type: "INCREMENT" });

  return log.join(",") === "before:INCREMENT,after:1,before:INCREMENT,after:2" && store.getState() === 2;
});

// Selector pattern
test("selectors", function() {
  var rootReducer = combineReducers({
    counter: counterReducer,
    todos: todosReducer
  });
  var store = createStore(rootReducer, undefined);
  store.dispatch({ type: "@@INIT" });
  store.dispatch({ type: "ADD_TODO", id: 1, text: "A" });
  store.dispatch({ type: "ADD_TODO", id: 2, text: "B" });
  store.dispatch({ type: "TOGGLE_TODO", id: 1 });

  // Selectors
  var getCounter = function(state) { return state.counter; };
  var getTodos = function(state) { return state.todos; };
  var getDoneTodos = function(state) {
    return getTodos(state).filter(function(t) { return t.done; });
  };

  var state = store.getState();
  return getCounter(state) === 0 &&
         getTodos(state).length === 2 &&
         getDoneTodos(state).length === 1 &&
         getDoneTodos(state)[0].text === "A";
});

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
if (failed > 0) console.log(failed + " FAILED");
else console.log("ALL PASSED");
