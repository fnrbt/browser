// Test Object methods used by esm.sh shim
console.log("Object.create:", typeof Object.create);
console.log("Object.defineProperty:", typeof Object.defineProperty);
console.log("Object.getOwnPropertyDescriptor:", typeof Object.getOwnPropertyDescriptor);
console.log("Object.getOwnPropertyNames:", typeof Object.getOwnPropertyNames);
console.log("Object.getPrototypeOf:", typeof Object.getPrototypeOf);
console.log("Object.assign:", typeof Object.assign);
console.log("Object.prototype.hasOwnProperty:", typeof Object.prototype.hasOwnProperty);

// Test these actually work
try {
    var obj = {a: 1, b: 2};
    var names = Object.getOwnPropertyNames(obj);
    console.log("getOwnPropertyNames result:", names);

    var proto = Object.getPrototypeOf(obj);
    console.log("getPrototypeOf result:", typeof proto, proto === Object.prototype);

    var created = Object.create(proto);
    console.log("Object.create result:", typeof created);

    var desc = Object.getOwnPropertyDescriptor(obj, "a");
    console.log("getOwnPropertyDescriptor result:", typeof desc, desc ? desc.value : "null");

    Object.defineProperty(created, "x", {get: function() { return 42; }, enumerable: true});
    console.log("defineProperty with getter:", created.x);

    console.log("PASS");
} catch(e) {
    console.log("FAIL:", e.message);
}
