// react.dev exited 139 (SIGSEGV) in https://www.googletagmanager.com/gtag/js, reduced
// from 476,052 bytes to the two statements below: any `fn.toString()` crashed.
// Cause: Function.prototype.toString was installed with a zero-argument *function*
// adapter (JsEntityDef.methodBuiltin0), which passes no receiver, so the `to_string`
// builtin read a parameter nobody set and - since to_string does ToPrimitive - used it
// as a heap reference. Fixed in js/Runtime/ObjectDef.fs (method adapter) and
// js/Runtime/Builtins.fs (function_proto_to_string).
// Run: SUSPEND_PROBE=tests/repro/react-dev/function-tostring.js dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Expected PROBE value: string,true   (before the fix: exit 139)
// The page-level form is index.html next to this file (loads this script from file://).
globalThis.__log = []; function log(x) { __log.push(String(x)); }
function Cc(a){return a.toString().indexOf("`")===-1}
log(typeof (function(a){return a(1)}).toString());
log(Cc(function(a){return a(1)}));
