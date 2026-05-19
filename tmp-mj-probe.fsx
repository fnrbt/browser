#r "js/bin/Debug/net10.0/Js.dll"

let run label source =
    printfn "-- %s --" label
    try
        let result = Js.Program.runPageScript source
        match Js.Runtime.Context.flushConsoleOutput() with
        | Some output -> printf "%s" output
        | None -> ()
        if result.IsString then printfn "result=%s" (Js.Runtime.LegacyManagedRuntime.valueToString result)
        elif result.IsUndefined then printfn "result=undefined"
        elif result.IsFunction then printfn "result=function"
        elif result.IsObject then printfn "result=object"
        else printfn "result bits=0x%X" (uint64 result.Bits)
    with ex ->
        match Js.Runtime.Context.flushConsoleOutput() with
        | Some output -> printf "%s" output
        | None -> ()
        printfn "threw %s: %s" (ex.GetType().Name) ex.Message

run "simple prototype function" """
try {
  var Mj = function() {};
  var Tj = Object.prototype.toString;
  Mj.prototype.push = function(a, b) { var c = this.wa, d = this.options.chunkSize; return Tj.call(a); };
  'ok:' + typeof Mj.prototype.push;
} catch (e) { console.log('caught ' + e.name + ':' + e.message); 'fail'; }
"""

run "captures undefined later vars" """
try {
  var Mj = function() {};
  var Tj = Object.prototype.toString;
  Mj.prototype.push = function(a, b) { var c = this.wa, d = this.options.chunkSize; c.input = Ri(a); c.output = new Qi.nf(d); a = Lj(c, b); return Uj(this, a); };
  var Qi = {}, Ri = function(x) { return x }, Lj = function() { return 0 }, Uj = function() {};
  'ok:' + typeof Mj.prototype.push;
} catch (e) { console.log('caught ' + e.name + ':' + e.message); 'fail'; }
"""

run "youtube push shape" """
try {
  var Qi = { nf: Array, pn: function(a,b){ return a; } };
  var Ri = function(a) { return a }, Lj = function() { return 0 }, Uj = function() {};
  var as = true;
  var Mj = function() {};
  var Tj = Object.prototype.toString;
  Mj.prototype.push=function(a,b){var c=this.wa,d=this.options.chunkSize;if(this.ended)return!1;var e=b===~~b?b:b===!0?4:0;typeof a==="string"?c.input=Ri(a):Tj.call(a)==="[object ArrayBuffer]"?c.input=new Uint8Array(a):c.input=a;c.Xe=0;c.Bb=c.input.length;do{c.za===0&&(c.output=new Qi.nf(d),c.pg=0,c.za=d);a=Lj(c,e);if(a!==1&&a!==0)return Uj(this,a),this.ended=!0,!1;if(c.za===0||c.Bb===0&&(e===4||e===2))if(this.options.to==="string"){var f=Qi.pn(c.output,c.pg);b=f;f=f.length;if(f<65537&&(b.subarray&&as||!b.subarray))b=String.fromCharCode.apply(null,Qi.pn(b,f));else{for(var g="",h=0;h<f;h++)g+=String.fromCharCode(b[h]);b=g}this.chunks.push(b)}else b=Qi.pn(c.output,c.pg),this.chunks.push(b)}while((c.Bb>0||c.za===0)&&a!==1);return!0};
  'ok:' + typeof Mj.prototype.push;
} catch (e) { console.log('caught ' + e.name + ':' + e.message); 'fail'; }
"""

run "ta split concat shape" """
try {
  var sa=function(a){var b=0;return function(){return b<a.length?{done:!1,value:a[b++]}:{done:!0}}};
  var _ = {};
  _.z=function(a){var b=typeof Symbol!="undefined"&&Symbol.iterator&&a[Symbol.iterator];if(b)return b.call(a);if(typeof a.length=="number")return{next:sa(a)};throw Error("c`"+String(a));};
  _.ta=function(a){if(!(a instanceof Array)){a=_.z(a);for(var b,c=[];!(b=a.next()).done;)c.push(b.value);a=c}return a};
  var ns="absolute_experiments client_dev_domain client_dev_expflag client_dev_regex_map client_dev_root_url client_rollout_override expflag forcedCapability jsfeat jsmode mods theme".split(" ");
  console.log('split length=' + ns.length + ' inst=' + (ns instanceof Array) + ' iter=' + typeof ns[Symbol.iterator]);
  var r = _.ta(ns);
  console.log('ta length=' + r.length + ' inst=' + (r instanceof Array));
  var c = [].concat(r,["client_dev_set_cookie"]);
  console.log('concat length=' + c.length);
  'ok';
} catch (e) { console.log('caught ' + e.name + ':' + e.message); 'fail'; }
"""

run "split instanceof only" """
var ns="absolute_experiments client_dev_domain client_dev_expflag client_dev_regex_map client_dev_root_url client_rollout_override expflag forcedCapability jsfeat jsmode mods theme".split(" ");
'len=' + ns.length + ',inst=' + (ns instanceof Array) + ',iter=' + typeof ns[Symbol.iterator];
"""

run "manual array iterator next" """
var ns="a b c".split(" ");
var it = ns[Symbol.iterator]();
var a = it.next();
var b = it.next();
var c = it.next();
var d = it.next();
'vals=' + a.value + b.value + c.value + ',done=' + d.done;
"""

run "ta without native iterator" """
var sa=function(a){var b=0;return function(){return b<a.length?{done:!1,value:a[b++]}:{done:!0}}};
var ns="a b c".split(" ");
var z={next:sa(ns)};
var b,c=[];
while(!(b=z.next()).done) c.push(b.value);
'len=' + c.length + ',vals=' + c.join(',');
"""
