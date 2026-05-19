#r "js/bin/Debug/net10.0/Js.dll"

let probe expr =
    let result = Js.Program.runPageScript expr
    let text =
        if result.IsString then Js.Runtime.LegacyManagedRuntime.valueToString result
        elif result.IsUndefined then "undefined"
        elif result.IsNull then "null"
        elif result.IsFunction then "function"
        elif result.IsObject then "object"
        else sprintf "bits=0x%X" (uint64 result.Bits)
    printfn "%s => %s" expr text

probe "(function(){ function f(){return {x:1}}; try{f(); return 'ok'}catch(e){return 'bad'} })()"
probe "(function(){ function f(){return {x:1}}; try{var x=f(); return 'ok'}catch(e){return 'bad'} })()"
probe "(function(){ var o={f:function(){return {x:1}}}; try{o.f('probe'); return 'ok'}catch(e){return 'bad'} })()"
probe "(function(){ var o={f:function(){return {x:1}}}; try{(function(){return o.f})()('probe'); return 'ok'}catch(e){return 'bad'} })()"
probe "(function(){ var o={}; o.f=function(a,b,c){if(true){var d={x:1},e;if(!e){e=d; return e}}}; try{o.f('probe'); return 'ok'}catch(e){return 'bad'} })()"
probe "(function(){ var o={}; o.f=function(a,b,c){if(true){var d={x:1},e;if(!e){e=d; var f=e; return f}}}; try{o.f('probe'); return 'ok'}catch(e){return 'bad'} })()"
probe "(function(){ var o={}; o.f=function(a,b,c){if(true){var d={x:1},e;if(!e){e=d; var f={}; f[a]=e; return e}}}; try{o.f('probe'); return 'ok'}catch(e){return 'bad'} })()"
probe "(function(){ try{performance.mark('probe-mark'); return 'ok'}catch(e){return 'bad:' + e.name} })()"
probe "(function(){ var o={f:function(){try{performance.mark('probe-mark-2')}catch(e){} return 1}}; try{o.f(); return 'ok'}catch(e){return 'bad'} })()"
probe "(function(){ var marker; function f(a){var e;if(a[0] !== '_' && (e=a, marker)){try{marker(e)}catch(l){marker(e)}} return 'after:' + e}; try{return f('probe')}catch(ex){return 'caught:' + ex.name + ':' + ex.message} })()"
probe "(function(){ var marker; function f(a){var e;if(a[0] !== '_' && (e=a, marker)){var x=1,y=2,z=3; try{marker(e,{x:x,y:y,z:z})}catch(l){marker(e)}} e={tick:{}}; e.tick[a]=1; return 'after:' + e.tick[a]}; try{return f('probe')}catch(ex){return 'caught:' + ex.name + ':' + ex.message} })()"
probe "(function(){ var marker; function f(a){var e;if(!e){if(a[0] !== '_' && (e=a, marker)){var x=1,y=2,z=3; try{marker(e,{x:x,y:y,z:z})}catch(l){marker(e)}} e={tick:{}}; e.tick[a]=1; return 'after:' + e.tick[a]}}; try{return f('probe')}catch(ex){return 'caught:' + ex.name + ':' + ex.message} })()"
probe "(function(){ var yterr=true; function ek(e){}; function fk(a){return a&&yterr?function(){try{return a.apply(this,arguments)}catch(b){ek(b)}}:a}; function Yq(a){ return 'tick:' + a; }; function er(a,b,c){return fk(Yq)(a,b,c)}; try{var r=er('mm_is'); return 'after:' + r;}catch(e){return 'caught:' + e.name + ':' + e.message;} })()"
probe "(function(){ var yterr=true; function ek(e){}; function fk(a){return a&&yterr?function(){try{return a.apply(this,arguments)}catch(b){ek(b)}}:a}; function Yq(a){ throw Error('boom'); }; function er(a,b,c){return fk(Yq)(a,b,c)}; try{var r=er('mm_is'); return 'after:' + r;}catch(e){return 'caught:' + e.name + ':' + e.message;} })()"
probe "(function(){ try{throw Error('x')}catch(e){}; return 'after'; })()"
probe "(function(){ try{throw Error('x')}catch(e){ var z = 1; }; return 'after'; })()"
probe "(function(){ try{throw Error('x')}catch(e){ noop(e); }; return 'after'; function noop(_){} })()"
probe "(function(){ function g(){throw Error('x')}; function h(){try{return g()}catch(e){}}; var r=h(); return 'after:' + r; })()"
probe "(function(){ function g(){throw Error('x')}; function h(){try{return g()}catch(e){ noop(e); }}; var r=h(); return 'after:' + r; function noop(_){} })()"
probe "(function(){ function g(){throw Error('x')}; function h(){try{return g.apply(this,arguments)}catch(e){ noop(e); }}; var r=h(); return 'after:' + r; function noop(_){} })()"
probe "(function(){ function g(){throw Error('x')}; function h(){try{var t=g(); return t}catch(e){}}; var r=h(); return 'after:' + r; })()"
probe "(function(){ function f(){}; return typeof f.apply + ',' + typeof f.call + ',' + typeof f.bind; })()"
probe "(function(){ function g(){throw Error('x')}; try{g.apply(null,[]); return 'after'}catch(e){return 'caught:' + e.name} })()"
probe "(function(){ function g(){throw Error('x')}; try{g.call(null); return 'after'}catch(e){return 'caught:' + e.name} })()"
probe "(function(){ var _={}; _.Zq={mark:function(){}}; _.Yq=function(){ return typeof _.Zq + ':' + typeof _.Zq.mark; }; return _.Yq(); })()"
probe "(function(){ var _={}; _.Yq=function(){ return typeof _.Zq + ':' + (_.Zq ? typeof _.Zq.mark : 'no'); }; _.Zq={mark:function(){}}; return _.Yq(); })()"
probe "(function(_){ _.Yq=function(){ return typeof _.Zq + ':' + (_.Zq ? typeof _.Zq.mark : 'no'); }; _.Zq={mark:function(){}}; return _.Yq(); })({})"
probe "(function(_){ _.Yq=function(a){ var e; if(!e){ if(a[0] !== '_' && (e=a, _.Zq.mark)) return 'mark'; } return 'no'; }; _.Zq={mark:function(){}}; return _.Yq('mm_is'); })({})"
probe "(function(_){ _.Yq=function(a){ var e; if(!e){ if(a[0] !== '_' && (e=a, _.Zq.mark)) return 'mark'; } return 'no'; }; _.Zq={mark:function(){}}; return _.Yq.apply(null, ['mm_is']); })({})"
probe "(function(_){ function fk(a){ return function(){ try { return a.apply(this, arguments); } catch(e) { return 'caught'; } } }; _.Yq=function(a){ var e; if(!e){ if(a[0] !== '_' && (e=a, _.Zq.mark)) return 'mark'; } return 'no'; }; _.Zq={mark:function(){}}; return fk(_.Yq)('mm_is'); })({})"
let manyProps =
    "(function(_){" +
    (String.concat "" [ for i in 0..900 -> sprintf "_.p%d=%d;" i i ]) +
    "_.Yq=function(a){ var e; if(!e){ if(a[0] !== '_' && (e=a, _.Zq.mark)) return 'mark'; } return 'no'; };" +
    (String.concat "" [ for i in 901..1400 -> sprintf "_.p%d=%d;" i i ]) +
    "_.Zq={mark:function(){}}; return _.Yq('mm_is'); })({})"
probe manyProps

probe "(function(_){ var a=1,b=2,c=3,d=4,e=5,f=6,g=7; function touch(){ return a+b+c+d+e+f+g; }; _.Yq=function(){ return typeof _.Zq + ':' + (_.Zq ? typeof _.Zq.mark : 'no') + ':' + touch(); }; _.Zq={mark:function(){}}; return _.Yq(); })({})"
probe "(function(_){ var a=1,b=2,c=3,d=4,e=5,f=6,g=7; function touch(){ a++; return a+b+c+d+e+f+g; }; _.Yq=function(){ return typeof _.Zq + ':' + (_.Zq ? typeof _.Zq.mark : 'no') + ':' + touch(); }; _.Zq={mark:function(){}}; return _.Yq(); })({})"
