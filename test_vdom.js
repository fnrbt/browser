// Virtual DOM implementation test
var passed = 0;
var failed = 0;
function test(name, fn) {
  try {
    var result = fn();
    if (result === true) { passed++; }
    else { console.log("FAIL: " + name + " => " + result); failed++; }
  } catch(e) { console.log("ERROR: " + name + " => " + e.message); failed++; }
}

// VNode creation
function h(type, props) {
  var children = Array.prototype.slice.call(arguments, 2);
  // Flatten children
  var flat = [];
  for (var i = 0; i < children.length; i++) {
    if (Array.isArray(children[i])) {
      for (var j = 0; j < children[i].length; j++) flat.push(children[i][j]);
    } else {
      flat.push(children[i]);
    }
  }
  return { type: type, props: props || {}, children: flat };
}

// Render VNode to string (simulated DOM)
function renderToString(vnode) {
  if (typeof vnode === "string" || typeof vnode === "number") return String(vnode);
  if (vnode === null || vnode === undefined) return "";

  var tag = vnode.type;
  var props = vnode.props;
  var children = vnode.children;

  // Handle function components
  if (typeof tag === "function") {
    var componentProps = {};
    var keys = Object.keys(props);
    for (var i = 0; i < keys.length; i++) componentProps[keys[i]] = props[keys[i]];
    componentProps.children = children;
    return renderToString(tag(componentProps));
  }

  var attrs = "";
  var propKeys = Object.keys(props);
  for (var i = 0; i < propKeys.length; i++) {
    var key = propKeys[i];
    if (key === "className") attrs += " class=\"" + props[key] + "\"";
    else if (key !== "onClick" && key !== "onChange") attrs += " " + key + "=\"" + props[key] + "\"";
  }

  var childStr = "";
  for (var i = 0; i < children.length; i++) {
    childStr += renderToString(children[i]);
  }

  return "<" + tag + attrs + ">" + childStr + "</" + tag + ">";
}

// Diff algorithm
function diff(oldVNode, newVNode) {
  var patches = [];

  function walk(oldNode, newNode, path) {
    if (oldNode === newNode) return;

    if (typeof oldNode === "string" || typeof newNode === "string") {
      if (oldNode !== newNode) patches.push({ type: "TEXT", path: path, value: newNode });
      return;
    }

    if (oldNode === null || oldNode === undefined || newNode === null || newNode === undefined) {
      patches.push({ type: "REPLACE", path: path, value: newNode });
      return;
    }

    if (oldNode.type !== newNode.type) {
      patches.push({ type: "REPLACE", path: path, value: newNode });
      return;
    }

    // Diff props
    var allKeys = {};
    var oldKeys = Object.keys(oldNode.props);
    var newKeys = Object.keys(newNode.props);
    for (var i = 0; i < oldKeys.length; i++) allKeys[oldKeys[i]] = true;
    for (var i = 0; i < newKeys.length; i++) allKeys[newKeys[i]] = true;
    var changedProps = {};
    var hasChanges = false;
    var ks = Object.keys(allKeys);
    for (var i = 0; i < ks.length; i++) {
      var k = ks[i];
      if (oldNode.props[k] !== newNode.props[k]) {
        changedProps[k] = newNode.props[k];
        hasChanges = true;
      }
    }
    if (hasChanges) patches.push({ type: "PROPS", path: path, props: changedProps });

    // Diff children
    var maxLen = Math.max(oldNode.children.length, newNode.children.length);
    for (var i = 0; i < maxLen; i++) {
      walk(
        i < oldNode.children.length ? oldNode.children[i] : null,
        i < newNode.children.length ? newNode.children[i] : null,
        path + "." + i
      );
    }
  }

  walk(oldVNode, newVNode, "root");
  return patches;
}

// Tests
test("h creates vnode", function() {
  var vnode = h("div", { id: "app" }, "hello");
  return vnode.type === "div" && vnode.props.id === "app" && vnode.children[0] === "hello";
});

test("nested vnodes", function() {
  var vnode = h("div", null,
    h("h1", null, "Title"),
    h("p", null, "Content")
  );
  return vnode.children.length === 2 &&
         vnode.children[0].type === "h1" &&
         vnode.children[1].type === "p";
});

test("renderToString basic", function() {
  var html = renderToString(h("div", { id: "app" }, "hello"));
  return html === '<div id="app">hello</div>';
});

test("renderToString nested", function() {
  var html = renderToString(
    h("ul", null,
      h("li", null, "one"),
      h("li", null, "two"),
      h("li", null, "three")
    )
  );
  return html === "<ul><li>one</li><li>two</li><li>three</li></ul>";
});

test("renderToString className", function() {
  var html = renderToString(h("div", { className: "container" }, "text"));
  return html === '<div class="container">text</div>';
});

test("function component", function() {
  function Greeting(props) {
    return h("span", null, "Hello, " + props.name + "!");
  }
  var html = renderToString(h(Greeting, { name: "World" }));
  return html === "<span>Hello, World!</span>";
});

test("nested function components", function() {
  function Item(props) { return h("li", null, props.text); }
  function List(props) {
    return h("ul", null,
      props.items.map(function(item) {
        return h(Item, { text: item });
      })
    );
  }
  var html = renderToString(h(List, { items: ["a", "b", "c"] }));
  return html === "<ul><li>a</li><li>b</li><li>c</li></ul>";
});

test("diff no changes", function() {
  var vnode = h("div", null, "hello");
  var patches = diff(vnode, vnode);
  return patches.length === 0;
});

test("diff text change", function() {
  var old = h("div", null, "hello");
  var next = h("div", null, "world");
  var patches = diff(old, next);
  return patches.length === 1 && patches[0].type === "TEXT" && patches[0].value === "world";
});

test("diff prop change", function() {
  var old = h("div", { className: "old" }, "text");
  var next = h("div", { className: "new" }, "text");
  var patches = diff(old, next);
  return patches.length === 1 && patches[0].type === "PROPS" && patches[0].props.className === "new";
});

test("diff type change", function() {
  var old = h("div", null, "text");
  var next = h("span", null, "text");
  var patches = diff(old, next);
  return patches.length === 1 && patches[0].type === "REPLACE";
});

test("diff add child", function() {
  var old = h("div", null, h("span", null, "a"));
  var next = h("div", null, h("span", null, "a"), h("span", null, "b"));
  var patches = diff(old, next);
  return patches.some(function(p) { return p.type === "REPLACE" && p.path === "root.1"; });
});

// State management with vdom
test("component with state", function() {
  var state = { count: 0 };

  function Counter(props) {
    return h("div", null,
      h("span", { className: "count" }, String(props.count)),
      h("button", { onClick: "increment" }, "+")
    );
  }

  var html1 = renderToString(h(Counter, { count: state.count }));
  state.count++;
  var html2 = renderToString(h(Counter, { count: state.count }));

  return html1.indexOf(">0<") >= 0 && html2.indexOf(">1<") >= 0;
});

// List reconciliation
test("list diff", function() {
  function makeList(items) {
    return h("ul", null,
      items.map(function(item) { return h("li", { key: item }, item); })
    );
  }
  var old = makeList(["a", "b", "c"]);
  var next = makeList(["a", "c", "d"]);
  var patches = diff(old, next);
  // Should have changes for children 1 and 2
  return patches.length > 0;
});

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
if (failed > 0) console.log(failed + " FAILED");
else console.log("ALL PASSED");
