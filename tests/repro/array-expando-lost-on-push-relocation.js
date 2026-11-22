// Regression: relocating an array must preserve its named properties.
// Run: SUSPEND_PROBE=<this file> dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Node: "1:5,0|1|3|4|foo"
// Small arrays keep the companion pointer at +4 and its reserved element
// capacity in the companion's private alignment word. Promoting to the large
// layout carries the companion into the traced MapRef field.
var a = ['x', 'y']; a.foo = 1; a[3] = 'z'; a.push('w');
log(a.foo + ':' + a.length);
log(Object.keys(a).join('|'));
