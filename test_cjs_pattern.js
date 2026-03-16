// Mimics the esm.sh CJS factory pattern used by react-dom
var uu = (t, o) => () => (o || t((o = {exports: {}}).exports, o), o.exports);

var fa = uu((fe, la) => {
    // Hoisted function declaration (like tu in react-dom)
    function MyRoot(internalRoot) {
        this._internalRoot = internalRoot;
    }
    MyRoot.prototype.render = function(children) {
        console.log("render called with:", typeof children);
    };

    // Like createRoot in react-dom
    fe.createRoot = function(container) {
        console.log("createRoot called, MyRoot is:", typeof MyRoot);
        var root = { containerInfo: container };
        return new MyRoot(root);
    };
});

// Like the devtools check wrapper
var ma = uu((zf, pa) => {
    pa.exports = fa();
});

// Like the ESM wrapper
var Ea = (t, o, e) => (
    e = t != null ? Object.create(Object.getPrototypeOf(t)) : {},
    ((o, e) => {
        if (o && typeof o == "object" || typeof o == "function")
            for (var r of Object.getOwnPropertyNames(o))
                if (!Object.prototype.hasOwnProperty.call(e, r) && r !== "default")
                    Object.defineProperty(e, r, {get: () => o[r], enumerable: true});
        return e;
    })(t, Object.defineProperty(e, "default", {value: t, enumerable: true}))
);

var br = Ea(ma());
var createRoot = br.createRoot;
console.log("br:", typeof br);
console.log("createRoot:", typeof createRoot);

try {
    var root = createRoot({nodeType: 1});
    console.log("root:", typeof root, root._internalRoot);
    root.render("hello");
    console.log("PASS");
} catch(e) {
    console.log("FAIL:", e.message);
}
