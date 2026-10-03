/// Suspension conformance gate (stage S0 of docs/SUSPENSION-DESIGN.md).
/// A table of small self-contained generator / async / finally scripts, each
/// producing one string, checked against an expected string that was obtained
/// from Node 24 (see tools/suspend-conformance-oracle.sh). Cases the engine
/// cannot yet run are registered Xfail: they pass the gate while they fail and
/// fail the gate loudly the moment they start passing. Cases that would hang
/// are Skip and never executed.
module App.Sim.SuspendConformanceTests

type Status =
    | Run
    | Xfail
    | Skip of string

type Case =
    { Category: string
      Name: string
      Status: Status
      Script: string
      Expected: string }

/// Harness prefix: collects output in __log; `log` appends, `all` drains an iterator,
/// `gc` forces a collection (engine only).
/// Everything the cases observe goes through __log so sync and async cases look alike.
let prefix =
    "globalThis.__log = []; function log(x) { __log.push(String(x)); } "
    + "function all(it) { var o = []; var s = it.next(); while (!s.done) { o.push(s.value); s = it.next(); } return o.join('+'); } "
    // gc(): force a minor collection. `__forceMinorGC()` is the baseline tier's test hook
    // (it compiles to the force-GC word); under Node it is a ReferenceError and gc() is a no-op.
    + "function gc() { try { __forceMinorGC() } catch (e) {} }\n"

let private c cat name script expected =
    { Category = cat; Name = name; Status = Run; Script = script; Expected = expected }
let private x cat name script expected =
    { Category = cat; Name = name; Status = Xfail; Script = script; Expected = expected }
let private skip reason cat name script expected =
    { Category = cat; Name = name; Status = Skip reason; Script = script; Expected = expected }

let cases : Case list =
  [
    // ---- generators, basic ----
    c "gen-basic" "yield-sequence" """function* g(){yield 1;yield 2;yield 3} log(all(g()))""" "1+2+3"
    c "gen-basic" "return-value" """function* g(){yield 1;return 9} var it=g();var a=it.next(),b=it.next();log(a.value+':'+a.done);log(b.value+':'+b.done)""" "1:false,9:true"
    c "gen-basic" "done-flags" """function* g(){yield 'a'} var it=g(); log(it.next().done); log(it.next().done); log(it.next().done)""" "false,true,true"
    c "gen-basic" "parameters" """function* g(a,b){yield a;yield b;yield a+b} log(all(g(3,4)))""" "3+4+7"
    c "gen-basic" "closure-factory" """function mk(n){return function*(){for(var i=0;i<n;i++) yield i*n}} log(all(mk(3)()))""" "0+3+6"
    c "gen-basic" "independent-objects" """function* g(){yield 1;yield 2} var a=g(),b=g(); log(a.next().value);log(b.next().value);log(a.next().value);log(b.next().value);log(a.next().done)""" "1,1,2,2,true"
    c "gen-basic" "object-method-this" """var o={*g(){yield this.x;yield this.x+1},x:5}; log(all(o.g()))""" "5+6"
    c "gen-basic" "locals-persist" """function* g(){var s=0; s+=1; yield s; s+=10; yield s; s*=2; yield s} log(all(g()))""" "1+11+22"
    c "gen-basic" "iterator-is-self" """function* g(){yield 1} var it=g(); log(it[Symbol.iterator]()===it)""" "true"
    c "gen-basic" "lazy-start" """var started=false; function* g(){started=true; yield 1} var it=g(); log(started); it.next(); log(started)""" "false,true"
    x "gen-basic" "gen-class-method" """class A{*g(){yield 1;yield 2}} log(all(new A().g()))""" "1+2"
    c "gen-basic" "function-expression" """var g=function*(){yield 'x'}; log(all(g()))""" "x"

    // ---- generator state machine ----
    c "gen-state" "next-after-complete" """function* g(){yield 1} var it=g(); it.next();it.next(); var r=it.next(); log(r.value+':'+r.done)""" "undefined:true"
    c "gen-state" "reentrant-next-throws" """var it; function* g(){ try{ it.next() }catch(e){ log(e instanceof TypeError) } yield 1} it=g(); it.next()""" "true"
    c "gen-state" "return-on-suspended-start" """function* g(){log('body'); yield 1} var it=g(); var r=it.return(5); log(r.value+':'+r.done); var s=it.next(); log(s.value+':'+s.done)""" "5:true,undefined:true"
    c "gen-state" "throw-on-suspended-start" """function* g(){log('body');yield 1} var it=g(); try{it.throw(new Error('boom'))}catch(e){log(e.message)} log(it.next().done)""" "boom,true"
    c "gen-state" "return-on-completed" """function* g(){yield 1} var it=g(); it.next();it.next(); var r=it.return(7); log(r.value+':'+r.done)""" "7:true"
    c "gen-state" "throw-on-completed" """function* g(){yield 1} var it=g(); it.next();it.next(); try{it.throw('x')}catch(e){log(e)}""" "x"
    c "gen-state" "return-on-suspended-yield" """function* g(){yield 1;yield 2} var it=g(); it.next(); var r=it.return(3); log(r.value+':'+r.done); log(it.next().done)""" "3:true,true"
    c "gen-state" "throw-on-suspended-uncaught" """function* g(){yield 1; log('no')} var it=g();it.next(); try{it.throw('e')}catch(x){log('caught '+x)} log(it.next().done)""" "caught e,true"
    c "gen-state" "done-after-body-throws" """function* g(){ throw 'bad' } var it=g(); try{it.next()}catch(e){log(e)} var r=it.next(); log(r.done)""" "bad,true"
    c "gen-state" "return-no-argument" """function* g(){yield 1} var it=g(); var r=it.return(); log(r.value+':'+r.done)""" "undefined:true"

    // ---- sent values ----
    c "sent-values" "basic-exchange" """function* g(){var x=yield 1; log('got '+x); var y=yield x*2; log('got '+y); return x+y} var it=g(); log(it.next('ignored').value); log(it.next(10).value); var r=it.next(5); log(r.value+':'+r.done)""" "1,got 10,20,got 5,15:true"
    c "sent-values" "first-next-value-ignored" """function* g(){var x=yield 'a'; log(x)} var it=g(); it.next('FIRST'); it.next('second')""" "second"
    c "sent-values" "yield-as-operand" """function* g(){var a=10; var r=a+(yield 1); log(r)} var it=g(); it.next(); it.next(5)""" "15"
    c "sent-values" "yield-in-call-args" """function f(a,b,c){return a+'/'+b+'/'+c} function* g(){log(f(1,yield 2,3))} var it=g(); it.next(); it.next('X')""" "1/X/3"
    c "sent-values" "yield-in-template" """function* g(){log(`a${yield 1}b${yield 2}c`)} var it=g(); it.next(); it.next('X'); it.next('Y')""" "aXbYc"
    c "sent-values" "yield-in-array-literal" """function* g(){log([yield 1, yield 2, 3].join('-'))} var it=g(); it.next(); it.next('A'); it.next('B')""" "A-B-3"
    c "sent-values" "yield-in-object-literal" """function* g(){var o={a:yield 1,b:yield 2}; log(o.a+':'+o.b)} var it=g(); it.next(); it.next('A'); it.next('B')""" "A:B"
    c "sent-values" "two-yields-in-binary" """function* g(){log((yield 1)+(yield 2))} var it=g(); it.next(); it.next(3); it.next(4)""" "7"
    c "sent-values" "yield-as-condition" """function* g(){var v = (yield 1) ? 'yes':'no'; log(v)} var it=g(); it.next(); it.next(0)""" "no"
    c "sent-values" "yield-in-method-call-args" """var o={f:function(x,y){return this.k+x+y},k:'K'}; function* g(){log(o.f(yield 1, yield 2))} var it=g(); it.next(); it.next('a'); it.next('b')""" "Kab"
    c "sent-values" "bare-yield-receives" """function* g(){var x=yield; log(x)} var it=g(); it.next(); it.next(4)""" "4"

    // ---- control flow ----
    c "control-flow" "if-else" """function* g(n){if(n>1){yield 'big'}else{yield 'small'} yield 'end'} log(all(g(2))+'|'+all(g(0)))""" "big+end|small+end"
    c "control-flow" "while" """function* g(){var i=0; while(i<3){yield i; i++}} log(all(g()))""" "0+1+2"
    c "control-flow" "for" """function* g(){for(var i=0;i<3;i++) yield i*i} log(all(g()))""" "0+1+4"
    c "control-flow" "for-in" """function* g(o){for(var k in o) yield k} log(all(g({a:1,b:2})))""" "a+b"
    c "control-flow" "do-while" """function* g(){var i=0; do{yield i; i++}while(i<3)} log(all(g()))""" "0+1+2"
    c "control-flow" "switch-fallthrough" """function* g(x){switch(x){case 1: yield 'one'; case 2: yield 'two'; break; default: yield 'dflt'} yield 'end'} log(all(g(1))+'|'+all(g(2))+'|'+all(g(9)))""" "one+two+end|two+end|dflt+end"
    c "control-flow" "nested-break-continue" """function* g(){for(var i=0;i<4;i++){ if(i==1) continue; for(var j=0;j<4;j++){ if(j==2) break; yield i+''+j } }} log(all(g()))""" "00+01+20+21+30+31"
    c "control-flow" "labeled-break" """function* g(){outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j==1&&i==1) break outer; yield i+''+j } } yield 'done'} log(all(g()))""" "00+01+02+10+done"
    c "control-flow" "labeled-continue" """function* g(){outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j==1) continue outer; yield i+''+j } }} log(all(g()))""" "00+10+20"
    c "control-flow" "for-let-closures" """function* g(){for(let i=0;i<3;i++){ yield function(){return i} }} var fs=[]; var it=g(); var s; while(!(s=it.next()).done) fs.push(s.value); log(fs.map(function(f){return f()}).join('+'))""" "0+1+2"
    c "control-flow" "yield-in-conditional-expr" """function* g(){ var v = true ? yield 1 : yield 2; log(v)} var it=g(); it.next(); it.next('Z')""" "Z"
    c "control-flow" "yield-in-loop-condition" """function* g(){var n=0; while((yield n)!=='stop'){n++} return n} var it=g(); it.next();it.next('a');it.next('b'); var r=it.next('stop'); log(r.value+':'+r.done)""" "2:true"
    c "control-flow" "for-of-inside-generator" """function* g(a){for(var v of a) yield v*2} log(all(g([1,2,3])))""" "2+4+6"

    // ---- try/catch/finally with generators ----
    c "try-gen" "yield-in-try" """function* g(){try{yield 1;yield 2}catch(e){yield 'c'} yield 3} log(all(g()))""" "1+2+3"
    c "try-gen" "throw-caught-by-generator" """function* g(){try{yield 1}catch(e){log('caught '+e); yield 'after'} yield 'end'} var it=g(); it.next(); log(it.throw('E').value); log(it.next().value)""" "caught E,after,end"
    c "try-gen" "yield-in-catch" """function* g(){try{throw 'x'}catch(e){yield 'in catch '+e} yield 'z'} log(all(g()))""" "in catch x+z"
    c "try-gen" "yield-in-finally" """function* g(){try{yield 1}finally{yield 'fin'} yield 2} log(all(g()))""" "1+fin+2"
    c "try-gen" "return-runs-finally" """function* g(){try{yield 1;yield 2}finally{log('cleanup')}} var it=g(); it.next(); var r=it.return(9); log(r.value+':'+r.done)""" "cleanup,9:true"
    c "try-gen" "finally-yields-during-return" """function* g(){try{yield 1}finally{yield 'f'}} var it=g(); it.next(); var a=it.return(7); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done)""" "f:false,7:true"
    c "try-gen" "finally-overrides-return" """function* g(){try{return 1}finally{return 2}} var r=g().next(); log(r.value+':'+r.done)""" "2:true"
    c "try-gen" "return-value-finally-runs" """function* g(){try{return 'v'}finally{log('fin')}} var r=g().next(); log(r.value)""" "fin,v"
    c "try-gen" "throw-runs-finally-uncaught" """function* g(){try{yield 1}finally{log('fin')}} var it=g(); it.next(); try{it.throw('E')}catch(e){log('out '+e)}""" "fin,out E"
    c "try-gen" "nested-finally-on-return" """function* g(){try{try{yield 1}finally{log('inner')}}finally{log('outer')}} var it=g();it.next();it.return(0)""" "inner,outer"
    c "try-gen" "catch-rethrows" """function* g(){try{yield 1}catch(e){throw 'again '+e}} var it=g(); it.next(); try{it.throw('x')}catch(e){log(e)} log(it.next().done)""" "again x,true"
    c "try-gen" "try-catch-finally-in-loop" """function* g(){for(var i=0;i<3;i++){try{ if(i==1) throw 'e'+i; yield i}catch(e){yield e}finally{log('f'+i)}}} log(all(g()))""" "f0,f1,f2,0+e1+2"
    c "try-gen" "body-throws-uncaught" """function* g(){yield 1; throw new Error('inside')} var it=g(); it.next(); try{it.next()}catch(e){log(e.message)}""" "inside"

    // ---- shapes added with stage S2 (baseline-native suspend/resume; expectations from Node) ----
    c "control-flow" "deep-nesting" """function* g(){ for(var i=0;i<2;i++){ var j=0; while(j<2){ switch(j){ case 0: if(i==0){ do{ yield 'a'+i+j }while(false) } else { lbl:{ yield 'b'+i+j; break lbl } } break; default: try{ yield 'c'+i+j }finally{ yield 'f'+i+j } } j++ } } } log(all(g()))""" "a00+c01+f01+b10+c11+f11"
    c "gen-basic" "many-locals-live-across-yields" """function* g(){ var a=1,b=2,c=3,d=4,e=5,f=6,h=7,k=8,l=9,m=10,n=11,o=12,p='s',q=[1,2],r={z:3}; var x=yield a+b; a+=x; var y=yield c+d+e; q.push(y); r.z+=x; yield [a,b,c,d,e,f,h,k,l,m,n,o,p,q.join('|'),r.z].join(',') } var it=g(); it.next(); it.next(100); log(it.next(7).value)""" "101,2,3,4,5,6,7,8,9,10,11,12,s,1|2|7,103"
    c "try-gen" "return-through-nested-finally-that-yield" """function* g(){ try{ try{ yield 1 }finally{ log('i1'); yield 'if'; log('i2') } }finally{ log('o1'); yield 'of'; log('o2') } } var it=g(); it.next(); var a=it.return('R'); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done); var c=it.next(); log(c.value+':'+c.done); log(it.next().done)""" "i1,if:false,i2,o1,of:false,o2,R:true,true"
    c "try-gen" "throw-through-inner-finally-to-outer-catch" """function* g(){ try{ try{ yield 1 }finally{ log('inner fin') } }catch(e){ log('outer caught '+e); yield 'rec' } finally { log('outer fin') } return 'end' } var it=g(); it.next(); var a=it.throw('T'); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done)""" "inner fin,outer caught T,rec:false,outer fin,end:true"
    c "try-gen" "finally-return-overrides-injected-return" """function* g(){ try{ yield 1 }finally{ return 'fin-ret' } } var it=g(); it.next(); var r=it.return('R'); log(r.value+':'+r.done)""" "fin-ret:true"
    c "try-gen" "finally-throw-overrides-injected-return" """function* h(){ try{ yield 1 }finally{ throw 'fin-throw' } } var it2=h(); it2.next(); try{ it2.return('R') }catch(e){ log('caught '+e) } log(it2.next().done)""" "caught fin-throw,true"
    c "try-gen" "return-injected-mid-expression" """function f(a,b,c){ log('called'); return a+b+c } function* g(){ try{ log(f(1, yield 2, 3)) }finally{ log('fin') } } var it=g(); it.next(); var r=it.return(9); log(r.value+':'+r.done)""" "fin,9:true"
    c "try-gen" "throw-injected-mid-expression" """function* g(){ var a=[1]; try{ a.push(10+(yield 'y')) }catch(e){ log('c '+e+' '+a.length) } yield 'after' } var it=g(); it.next(); log(it.throw('X').value)""" "c X 1,after"
    c "try-gen" "throw-caught-in-loop-repeatedly" """function* g(){ var n=0; while(true){ try{ yield n++ }catch(e){ log('c'+e); if(e=='stop') return 'stopped' } } } var it=g(); it.next(); log(it.throw('a').value); log(it.throw('b').value); var r=it.throw('stop'); log(r.value+':'+r.done); log(it.next().done)""" "ca,1,cb,2,cstop,stopped:true,true"
    c "try-gen" "return-injected-into-catch-and-finally-bodies" """function* g(){ try{ throw 'x' }catch(e){ yield 'in-catch' }finally{ log('fin') } yield 'no' } var it=g(); log(it.next().value); var r=it.return('R'); log(r.value+':'+r.done); function* h(){ try{ yield 1 }finally{ yield 'in-fin'; log('fin-end') } yield 'tail' } var j=h(); j.next(); j.next(); var s=j.return('S'); log(s.value+':'+s.done)""" "in-catch,fin,R:true,S:true"
    c "gen-basic" "closure-shared-with-caller" """function* g(){ var n=0; var inc=function(){ n++ }; var get=function(){ return n }; yield {inc:inc,get:get}; yield n; inc(); yield n } var it=g(); var o=it.next().value; o.inc(); o.inc(); log(it.next().value); log(it.next().value); log(o.get())""" "2,3,3"
    c "gen-basic" "two-generators-share-captured-variable" """function mk(){ var total=0; function* g(k){ for(var i=1;i<=3;i++){ total+=i*k; yield total } } return {g:g, total:function(){return total}} } var m=mk(); var a=m.g(1), b=m.g(10); var o=[]; o.push(a.next().value); o.push(b.next().value); o.push(a.next().value); o.push(b.next().value); o.push(a.next().value); o.push(b.next().value); log(o.join('+')); log(m.total())""" "1+11+13+33+36+66,66"
    c "sent-values" "two-generators-interleaved" """function* ping(){ var v=0; while(v<3){ v=yield 'ping'+v } return 'pdone' } function* pong(){ var s=''; for(;;){ var x=yield s; if(x===undefined) return s; s+=x } } var a=ping(), b=pong(); b.next(); var r=a.next(); var i=0; while(!r.done){ b.next(r.value); r=a.next(++i) } log(r.value); log(b.next().value)""" "pdone,ping0ping1ping2"
    c "sent-values" "yield-as-callee-and-arguments" """function* g(){ var r=(yield 'f')(yield 'a', yield 'b'); log(r) } var it=g(); it.next(); it.next(function(x,y){return x+y}); it.next(3); it.next(4)""" "7"
    c "sent-values" "yield-in-compound-and-computed-assignment" """function* g(){ var o={n:1}; o.n += yield 'x'; var k = yield 'k'; o[k] = (yield 'v') * 2; log(o.n+':'+o.z) } var it=g(); it.next(); it.next(5); it.next('z'); it.next(21)""" "6:42"
    c "gen-state" "reentrant-return-and-throw-throw" """var it; function* g(){ try{ it.return(1) }catch(e){ log('r '+(e instanceof TypeError)) } try{ it.throw(1) }catch(e){ log('t '+(e instanceof TypeError)) } yield 1 } it=g(); log(it.next().value)""" "r true,t true,1"
    c "gen-state" "next-on-non-generator-throws" """function* g(){ yield 1 } var n=g().next; try{ n.call({}) }catch(e){ log(e instanceof TypeError) }""" "true"
    c "gen-basic" "prototype-from-callee-with-intrinsic-fallback" """function* g(){ yield 1 } var it=g(); var GP=Object.getPrototypeOf(g).prototype; log(Object.getPrototypeOf(it)===g.prototype); log(Object.getPrototypeOf(g.prototype)===GP); log(typeof it.next); g.prototype=null; var it2=g(); log(Object.getPrototypeOf(it2)===GP); log(it2.next().value)""" "true,true,function,true,1"
    c "gen-basic" "rest-and-default-parameters" """function* g(a, ...rest){ yield a; yield rest.length; for(var i=0;i<rest.length;i++) yield rest[i] } log(all(g(1,2,3))); function* h(a,b=a+1){ yield a+b } log(all(h(1)))""" "1+2+2+3,3"
    c "gen-basic" "recursive-generators-driven-by-hand" """function* walk(t){ if(!t) return; var l=walk(t.l), s; while(!(s=l.next()).done) yield s.value; yield t.v; var r=walk(t.r); while(!(s=r.next()).done) yield s.value } log(all(walk({v:2,l:{v:1},r:{v:4,l:{v:3}}})))""" "1+2+3+4"
    c "gen-basic" "nested-resume-depth" """function* chain(n){ if(n==0){ yield 'leaf'; return } var c=chain(n-1); var s=c.next(); yield n+':'+s.value } log(chain(40).next().value.length)""" "115"
    c "gen-basic" "arrow-in-generator-method-sees-this" """var o={k:3, *g(){ var f=()=>this.k; yield f(); yield this.k*2 }}; log(all(o.g()))""" "3+6"
    c "control-flow" "for-of-and-for-in-over-inner-generator" """function* inner(){ yield 1; yield 2 } function* outer(){ for(var v of inner()){ yield v*10 } for(var k in {a:1,b:2}){ yield k } } log(all(outer()))""" "10+20+a+b"
    c "iter-protocol" "spread-long-generator" """function* range(n){ for(var i=0;i<n;i++) yield i } var a=[...range(300)]; log(a.length+':'+a[299])""" "300:299"
    c "gen-gc" "suspended-across-collections" """function* g(){ var keep={v:'k'}; var arr=[]; for(var i=0;i<5;i++){ arr.push({i:i}); var got=yield {idx:i, keep:keep}; arr.push(got) } return arr.length+':'+keep.v+':'+arr[9].tag } var it=g(); var r=it.next(); var seen=[]; while(!r.done){ seen.push(r.value.idx); var junk=[]; for(var j=0;j<3000;j++) junk.push({j:j, s:'x'+j}); gc(); r=it.next({tag:seen.length}); gc() } log(seen.join('')); log(r.value)""" "01234,10:k:5"
    c "gen-gc" "collect-with-operands-on-eval-stack" """function mk(i){ return {n:i} } function sum(a,b,c){ return a.n+b.n+c.n } function* g(){ var t=0; for(var i=0;i<4;i++){ t+=sum(mk(i), yield i, (gc(), mk(i*2))) } return t } var it=g(); var r=it.next(); while(!r.done){ var pad=[]; for(var j=0;j<2000;j++) pad.push([j]); gc(); r=it.next(mk(100)) } log(r.value)""" "418"
    c "gen-gc" "fifty-suspended-generators" """function* g(id){ var o={id:id}; var s=0; while(true){ var x=yield o; if(x<0) return o.id+':'+s; s+=x } } var gens=[]; for(var i=0;i<50;i++){ var it=g(i); it.next(); gens.push(it) } for(var round=1;round<=3;round++){ gc(); var junk=[]; for(var j=0;j<2000;j++) junk.push({j:j}); for(var i=0;i<gens.length;i++) gens[i].next(round*i) } gc(); var out=[]; for(var i=0;i<gens.length;i+=7) out.push(gens[i].next(-1).value); log(out.join(','))""" "0:0,7:42,14:84,21:126,28:168,35:210,42:252,49:294"
    c "gen-gc" "only-the-iterator-keeps-the-frame-alive" """var it=(function(){ function* g(){ var big=[]; for(var i=0;i<100;i++) big.push('s'+i); yield big.length; yield big[99]; } return g() })(); log(it.next().value); gc(); var junk=[]; for(var j=0;j<5000;j++) junk.push({j:j}); gc(); log(it.next().value)""" "100,s99"
    c "gen-gc" "catch-in-generator-after-callee-collects" """function boom(o){ gc(); var j=[]; for(var i=0;i<500;i++) j.push({i:i}); gc(); throw 'boom'+o.v } function* g(){ var o={v:1}; var a=['a']; for(var i=0;i<3;i++){ try{ boom(o) }catch(e){ a.push(e); o.v++; yield a.join('+') } } return o.v } var it=g(); log(it.next().value); gc(); log(it.next().value); log(it.next().value); log(it.next().value)""" "a+boom1,a+boom1+boom2,a+boom1+boom2+boom3,4"
    c "gen-gc" "collect-inside-try-finally-around-yield" """function* g(){ var o={n:0}; try{ for(var i=0;i<3;i++){ try{ gc(); o.n+=(yield o.n) }finally{ gc(); o.n++ } } }finally{ log('end '+o.n) } return o } var it=g(); it.next(); gc(); it.next(10); gc(); it.next(20); gc(); var r=it.next(30); log(r.value.n+':'+r.done)""" "end 63,63:true"
    c "gen-gc" "heavy-allocation-between-resumes" """function* g(){ var parts=[]; for(var i=0;i<20;i++){ var s={i:i, t:'p'+i}; var x=yield s; parts.push(s.t+x.k) } return parts.join('') } var it=g(); var r=it.next(); var n=0; while(!r.done){ var junk=[]; for(var j=0;j<20000;j++) junk.push({j:j, a:[j, j+1], s:'q'+j}); r=it.next({k:n++}) } log(r.value.length+':'+r.value.slice(0,12))""" "80:p00p11p22p33"
    c "gc-roots" "catch-after-callee-collects" """function thrower(o){ var junk=[]; for(var i=0;i<3;i++){ gc(); junk.push({i:i}) } throw 'x' } function f(){ var obj={v:'obj'}; var arr=[1,2,3]; try{ thrower(obj) }catch(e){ } gc(); gc(); var pad=[]; for(var i=0;i<1000;i++) pad.push({p:i}); return obj.v+arr.join('') } log(f())""" "obj123"

    c "gen-gc" "outer-scope-chain-survives-collections" """function nop(){ return 'n' } function mk(){ var k=1; return function*(){ for(var i=0;i<3;i++){ gc(); var j=[]; for(var q=0;q<100;q++) j.push({q:q}); yield nop()+k+i } } } log(all(mk()()))""" "n10+n11+n12"
    c "gc-roots" "closure-scope-chain-survives-collections" """function nop(){ return 'n' } function mkIter(){ var i=0; return {next:function(){ gc(); var j=[]; for(var k=0;k<100;k++) j.push({k:k}); return nop()+(i++) }} } var it=mkIter(); log(it.next()); log(it.next()); log(it.next())""" "n0,n1,n2"
    c "iter-protocol" "spread-next-collects-and-defines-properties" """var n=0; var iter={[Symbol.iterator](){return {next(){ n++; gc(); var r={}; Object.defineProperty(r,'value',{value:n,enumerable:true}); r.done = n>2; return r }}}}; log([...iter,3].join('+'))""" "1+2+3"
    c "iter-protocol" "spread-generator-collecting-twice-per-step" """function* g(){ for(var i=0;i<4;i++){ gc(); var o={v:i}; gc(); yield o } } log([...g()].map(function(o){return o.v}).join('+'))""" "0+1+2+3"

    // ---- yield* ----
    c "yield-star" "delegate-to-generator" """function* inner(){yield 1;yield 2} function* outer(){yield 0; yield* inner(); yield 3} log(all(outer()))""" "0+1+2+3"
    x "yield-star" "delegate-to-array" """function* g(){yield* [1,2,3]} log(all(g()))""" "1+2+3"
    x "yield-star" "delegate-to-custom-iterator" """var iter={[Symbol.iterator](){var i=0;return {next(){return i<3?{value:i++,done:false}:{value:'R',done:true}}}}}; function* g(){var r=yield* iter; log('r='+r)} log(all(g()))""" "r=R,0+1+2"
    x "yield-star" "expression-value" """function* inner(){yield 1; return 'ret'} function* outer(){var v=yield* inner(); yield 'got '+v} log(all(outer()))""" "1+got ret"
    x "yield-star" "forwards-next-value" """function* inner(){var a=yield 'i1'; log('inner got '+a); var b=yield 'i2'; log('inner got '+b)} function* outer(){yield* inner()} var it=outer(); it.next('x'); it.next('A'); it.next('B')""" "inner got A,inner got B"
    x "yield-star" "forwards-throw" """function* inner(){try{yield 1}catch(e){log('inner caught '+e); yield 'recovered'}} function* outer(){yield* inner(); yield 'outer-end'} var it=outer(); it.next(); log(it.throw('T').value); log(it.next().value)""" "inner caught T,recovered,outer-end"
    x "yield-star" "forwards-return" """function* inner(){try{yield 1}finally{log('inner fin')}} function* outer(){try{yield* inner()}finally{log('outer fin')}} var it=outer(); it.next(); var r=it.return('R'); log(r.value+':'+r.done)""" "inner fin,outer fin,R:true"
    x "yield-star" "inner-without-throw" """var iter={[Symbol.iterator](){return {next(){return {value:1,done:false}}, return(){log('closed');return {}}}}}; function* g(){yield* iter} var it=g(); it.next(); try{it.throw('x')}catch(e){log(e instanceof TypeError)}""" "closed,true"
    x "yield-star" "delegate-to-string" """function* g(){yield* 'ab'} log(all(g()))""" "a+b"
    c "yield-star" "three-level-chain" """function* a(){yield 1; yield* b()} function* b(){yield 2; yield* c()} function* c(){yield 3} log(all(a()))""" "1+2+3"
    x "yield-star" "return-calls-custom-return" """var iter={[Symbol.iterator](){return {next(){return {value:1,done:false}}, return(v){log('ret '+v);return {value:v,done:true}}}}}; function* g(){yield* iter} var it=g(); it.next(); var r=it.return('Q'); log(r.value+':'+r.done)""" "ret Q,Q:true"
    x "yield-star" "delegate-to-empty" """function* g(){yield* []; yield 'x'} log(all(g()))""" "x"

    // ---- iteration protocol consumers ----
    c "iter-protocol" "for-of-generator" """function* g(){yield 1;yield 2;yield 3} var o=[]; for(var v of g()) o.push(v); log(o.join('+'))""" "1+2+3"
    x "iter-protocol" "for-of-break-calls-return" """function* g(){try{yield 1;yield 2;yield 3}finally{log('closed')}} for(var v of g()){ log(v); if(v==2) break }""" "1,2,closed"
    c "iter-protocol" "spread" """function* g(){yield 1;yield 2} log([...g(),3].join('+'))""" "1+2+3"
    x "iter-protocol" "destructuring-closes" """function* g(){try{yield 1;yield 2;yield 3}finally{log('closed')}} var [a,b]=g(); log(a+':'+b)""" "closed,1:2"
    c "iter-protocol" "array-from" """function* g(){yield 1;yield 2} log(Array.from(g()).join('+'))""" "1+2"
    skip "infinite generator: fails to compile today (unsupported generator body shape) but would hang on for-of/destructuring eager materialisation once it compiles" "iter-protocol" "for-of-infinite-break" """function* nat(){var i=0; while(true) yield i++} for(var v of nat()){ if(v>=3) break } log(v)""" "3"
    skip "infinite generator: fails to compile today (unsupported generator body shape) but would hang on for-of/destructuring eager materialisation once it compiles" "iter-protocol" "for-of-infinite-break-closes" """function* nat(){try{var i=0; while(true) yield i++}finally{log('closed')}} for(var v of nat()){ if(v>=2) break } log(v)""" "closed,2"
    skip "infinite generator: fails to compile today (unsupported generator body shape) but would hang on for-of/destructuring eager materialisation once it compiles" "iter-protocol" "destructure-infinite" """function* nat(){var i=0;while(true)yield i++} var [a,b]=nat(); log(a+':'+b)""" "0:1"
    c "iter-protocol" "for-of-return-closes" """function* g(){try{yield 1;yield 2}finally{log('closed')}} function f(){for(var v of g()){return v}} log(f())""" "closed,1"
    c "iter-protocol" "for-of-continue" """function* g(){yield 1;yield 2;yield 3} for(var v of g()){ if(v==2) continue; log(v)}""" "1,3"
    x "iter-protocol" "for-of-is-lazy" """function* g(){log('p1'); yield 1; log('p2'); yield 2} for(var v of g()){ log('v'+v) }""" "p1,v1,p2,v2"
    c "iter-protocol" "for-of-throw-closes" """function* g(){try{yield 1;yield 2}finally{log('closed')}} try{ for(var v of g()){ throw 'x' } }catch(e){log(e)}""" "closed,x"
    c "iter-protocol" "map-from-generator" """function* g(){yield ['a',1];yield ['b',2]} var m=new Map(g()); log(m.get('b'))""" "2"
    c "iter-protocol" "spread-call" """function f(a,b,c){return a+b+c} function* g(){yield 1;yield 2;yield 3} log(f(...g()))""" "6"
    skip "verified hang: eager forOfIter loops forever on an infinite custom iterator (10s timeout probe)" "iter-protocol" "for-of-custom-infinite-return" """var it={[Symbol.iterator](){var i=0;return{next(){return {value:i++,done:false}},return(){log('ret');return {}}}}}; for(var v of it){ if(v==2) break} log(v)""" "ret,2"

    // ---- plain finally semantics (no generators) ----
    c "plain-finally" "return-nested-in-block" """function f(){ try{ if(true){ { return 'r' } } }finally{ log('fin') } } log(f())""" "fin,r"
    c "plain-finally" "break-out-of-try" """for(var i=0;i<3;i++){ try{ if(i==1) break; log('b'+i) }finally{ log('f'+i) } } log('end')""" "b0,f0,f1,end"
    c "plain-finally" "continue-out-of-try" """for(var i=0;i<3;i++){ try{ if(i==1) continue; log('b'+i) }finally{ log('f'+i) } }""" "b0,f0,f1,b2,f2"
    c "plain-finally" "throw-inside-catch" """try{ try{ throw 'a' }catch(e){ throw 'b' }finally{ log('fin') } }catch(e){ log('outer '+e) }""" "fin,outer b"
    c "plain-finally" "nested-order" """try{ try{ log(1) }finally{ log(2) } log(3) }finally{ log(4) }""" "1,2,3,4"
    c "plain-finally" "overrides-return" """function f(){ try{ return 'try' }finally{ return 'fin' } } log(f())""" "fin"
    c "plain-finally" "runs-on-exception" """function f(){ try{ throw 'x' }finally{ log('fin') } } try{ f() }catch(e){ log('caught '+e) }""" "fin,caught x"
    c "plain-finally" "return-value-captured-first" """function f(){ var x=1; try{ return x }finally{ x=2; log('fin') } } log(f())""" "fin,1"
    c "plain-finally" "labeled-break-out" """outer: for(var i=0;i<2;i++){ for(var j=0;j<2;j++){ try{ if(j==1) break outer; log('b'+i+j) }finally{ log('f'+i+j) } } } log('end')""" "b00,f00,f01,end"
    c "plain-finally" "return-through-two-finallies" """function f(){ try{ try{ return 'r' }finally{ log('in') } }finally{ log('out') } } log(f())""" "in,out,r"
    c "plain-finally" "return-in-catch" """function f(){ try{ throw 'x' }catch(e){ return 'c' }finally{ log('fin') } } log(f())""" "fin,c"
    c "plain-finally" "return-in-loop-try" """function f(){ for(var i=0;i<3;i++){ try{ if(i==1) return 'ret'+i }finally{ log('f'+i) } } } log(f())""" "f0,f1,ret1"
    c "plain-finally" "finally-throw-overrides-return" """function f(){ try{ return 1 }finally{ throw 'fx' } } try{f()}catch(e){log(e)}""" "fx"
    c "plain-finally" "break-in-finally-swallows-throw" """function f(){ for(var i=0;i<2;i++){ try{ throw 'x' }finally{ break } } return 'done' } log(f())""" "done"
    c "plain-finally" "switch-break-through-finally" """switch(1){ case 1: try{ break }finally{ log('fin') } } log('after')""" "fin,after"
    // Shapes added with stage S1 (completion-record finally in baseline).
    c "plain-finally" "labeled-continue-outer-through-finally" """outer: for(var i=0;i<2;i++){ for(var j=0;j<3;j++){ try{ if(j==1) continue outer; log('b'+i+j) }finally{ log('f'+i+j) } } log('never') } log('end')""" "b00,f00,f01,b10,f10,f11,end"
    c "plain-finally" "return-in-nested-try-in-catch" """function f(){ try{ throw 'x' }catch(e){ try{ return 'r'+e }finally{ log('in') } }finally{ log('out') } } log(f())""" "in,out,rx"
    c "plain-finally" "finally-with-internal-loop-break" """function f(){ try{ return 'r' }finally{ for(var i=0;i<3;i++){ if(i==1) break; log('l'+i) } log('fin') } } log(f())""" "l0,fin,r"
    c "plain-finally" "break-through-two-finallies" """for(var i=0;i<2;i++){ try{ try{ break }finally{ log('in') } }finally{ log('out') } } log('end')""" "in,out,end"
    c "plain-finally" "outer-finally-continue-overrides-return" """function f(){ for(var i=0;i<2;i++){ try{ try{ return 'r' }finally{ log('in'+i) } }finally{ log('out'+i); continue } } return 'done' } log(f())""" "in0,out0,in1,out1,done"
    c "plain-finally" "catch-rethrow-then-outer-catch-returns" """function f(){ try{ try{ throw 'a' }catch(e){ log('c1'); throw 'b' }finally{ log('f1') } }catch(e2){ log('c2 '+e2); return 'ret' }finally{ log('f2') } } log(f())""" "c1,f1,c2 b,f2,ret"
    c "plain-finally" "return-object-survives-allocating-finally" """function f(){ try{ return {v:'obj'} }finally{ var a=[]; for(var i=0;i<2000;i++) a.push({i:i}); log('fin'+a.length) } } log(f().v)""" "fin2000,obj"
    c "plain-finally" "inner-catch-break-and-continue-through-finally" """for(var i=0;i<2;i++){ try{ try{ if(i==0) continue; throw 'x' }catch(e){ log('c'+i); break } }finally{ log('f'+i) } } log('end')""" "f0,c1,f1,end"
    c "plain-finally" "catch-then-finally-normal" """try{ throw 'a' }catch(e){ log('c') }finally{ log('f') } log('end')""" "c,f,end"
    c "plain-finally" "handler-chain-intact-after-return-through-finally" """function g(){ for(var i=0;i<3;i++){ try{ try{ if(i==1) return 'g'+i }catch(e){} }finally{ log('gf'+i) } } } try{ log(g()); throw 'after' }catch(e){ log('caught '+e) }""" "gf0,gf1,g1,caught after"
    c "plain-finally" "switch-continue-through-finally" """for(var i=0;i<3;i++){ switch(i){ case 1: try{ continue }finally{ log('f'+i) } default: log('d'+i) } }""" "d0,f1,d2"
    c "plain-finally" "rethrow-after-finally-caught-then-continue" """for(var i=0;i<2;i++){ try{ try{ throw 'e'+i }finally{ log('f'+i) } }catch(e){ log('c '+e); continue } log('no') }""" "f0,c e0,f1,c e1"
    c "plain-finally" "labeled-block-break-through-finally" """blk: { try{ break blk }finally{ log('fin') } log('no') } log('after')""" "fin,after"
    c "plain-finally" "inner-finally-return-swallows-throw-outer-runs" """function f(){ try{ try{ throw 'x' }finally{ return 'inner' } }finally{ log('out') } } log(f())""" "out,inner"
    c "plain-finally" "break-and-return-exits-of-one-try" """function f(n){ for(var i=0;i<3;i++){ try{ if(i==n) return 'r'+i; if(i==1) break; if(i==0) continue; log('b'+i) }finally{ log('f'+i) } } return 'end' } log(f(0)); log(f(5)); log(f(1))""" "f0,r0,f0,f1,end,f0,f1,r1"
    c "plain-finally" "throw-in-catch-without-binding" """function f(){ try{ throw 'a' }catch{ throw 'b' }finally{ log('fin') } } try{ f() }catch(e){ log(e) }""" "fin,b"

    // ---- async functions ----
    c "async" "return-resolves" """async function f(){return 5} f().then(function(v){log('v'+v)})""" "v5"
    x "async" "throw-rejects" """async function f(){throw 'bad'} f().then(null,function(e){log('rej '+e)})""" "rej bad"
    c "async" "await-non-promise" """async function f(){var x=await 3; log('x='+x); return x+1} f().then(function(v){log(v)})""" "x=3,4"
    c "async" "await-resolved-promise" """async function f(){var x=await Promise.resolve('p'); log(x)} f()""" "p"
    c "async" "await-rejected-caught" """async function f(){try{await Promise.reject('no')}catch(e){log('caught '+e)}} f()""" "caught no"
    c "async" "sequential-awaits" """async function f(){var a=await 1; var b=await (a+1); var c=await (b+1); log(a+'+'+b+'+'+c)} f()""" "1+2+3"
    c "async" "await-in-finally" """async function f(){try{await 1; log('try')}finally{await 2; log('fin')} return 'r'} f().then(log)""" "try,fin,r"
    x "async" "await-in-catch" """async function f(){try{throw 'e'}catch(x){var y=await 'in-catch'; log(x+':'+y)}} f()""" "e:in-catch"
    x "async" "await-in-call-args" """function g(a,b,c){return a+'/'+b+'/'+c} async function f(){log(g('a', await 'B', 'c'))} f()""" "a/B/c"
    c "async" "await-in-binary-operands" """async function f(){var r=(await 1)+(await 2)*(await 3); log(r)} f()""" "7"
    c "async" "await-in-for-loop" """async function f(){var s=0; for(var i=0;i<3;i++){ s+=await i } log(s)} f()""" "3"
    c "async" "await-in-condition" """async function f(x){ if(await x){ log('yes') } else { log('no') } } f(0)""" "no"
    x "async" "await-thenable" """async function f(){var v=await {then(res){res('thenable')}}; log(v)} f()""" "thenable"
    x "async" "await-rejecting-thenable" """async function f(){try{ await {then(res,rej){rej('tr')}} }catch(e){log('caught '+e)}} f()""" "caught tr"
    c "async" "async-arrow-block" """var f=async (x)=>{ var y=await x; return y*2 }; f(4).then(log)""" "8"
    c "async" "async-arrow-expression" """var f=async x=>x+1; f(1).then(log)""" "2"
    x "async" "async-object-method" """var o={async m(x){ var y=await x; return this.k+y }, k:'K'}; o.m('v').then(log)""" "Kv"
    c "async" "async-class-method" """class A{ constructor(){this.n=1} async m(){ await 0; return this.n } } new A().m().then(log)""" "1"
    x "async" "this-preserved" """var o={n:'obj', f:async function(){ var before=this.n; await 1; return before+this.n }}; o.f().then(log)""" "objobj"
    x "async" "arguments-preserved" """async function f(a,b){ await 1; return a+b+arguments.length } f(1,2,3).then(log)""" "6"
    c "async" "params-and-locals-preserved" """async function f(a){ var x=a*2; var o={k:x}; await 1; x+=1; await 2; return [a,x,o.k].join('+') } f(5).then(log)""" "5+11+10"
    x "async" "closure-captures-across-await" """async function f(){ var fs=[]; for(var i=0;i<3;i++){ await 0; fs.push(function(){return i}) } log(fs.map(function(g){return g()}).join('+')) } f()""" "3+3+3"
    c "async" "return-await" """async function f(){ return await Promise.resolve('ra') } f().then(log)""" "ra"
    c "async" "nested-async-calls" """async function inner(){ await 1; return 'in' } async function outer(){ var v=await inner(); return v+'-out' } outer().then(log)""" "in-out"
    c "async" "await-promise-all" """async function f(){ var r=await Promise.all([1,Promise.resolve(2),(async function(){await 0;return 3})()]); log(r.join('+')) } f()""" "1+2+3"
    x "async" "rest-parameters" """async function f(...r){ await 1; return r.length } f(1,2,3).then(log)""" "3"
    c "async" "default-parameters" """async function f(a,b=a+1){ await 0; return a+b } f(1).then(log)""" "3"
    c "async" "await-in-template" """async function f(){ log(`v=${await 'T'}`) } f()""" "v=T"
    x "async" "return-in-try-await-in-finally" """async function f(){ try{ return 'tr' }finally{ await 1; log('fin') } } f().then(log)""" "fin,tr"
    c "async" "await-in-object-literal" """async function f(){ var o={a:await 1,b:await 2}; log(o.a+o.b) } f()""" "3"
    x "async" "for-of-with-await" """async function f(){ var s=[]; for(var v of [1,2,3]){ s.push(await v*2) } log(s.join('+')) } f()""" "2+4+6"
    c "async" "rejection-from-awaited-propagates" """async function f(){ await Promise.reject('boom'); log('unreachable') } f().catch(function(e){log('rej '+e)})""" "rej boom"
    c "async" "return-in-try-sync-finally" """async function f(){ try{ return 'tr' }finally{ log('fin') } } f().then(log)""" "fin,tr"
    c "async" "return-in-nested-block-sync-finally" """async function f(x){ try{ if(x){ return 'tr' } }finally{ log('fin') } return 'no' } f(1).then(log)""" "fin,tr"
    x "async" "catch-and-rethrow-after-await" """async function f(){ try{ await 1; throw 'a' }catch(e){ await 2; throw e+'b' } } f().catch(log)""" "ab"

    // ---- microtask ordering ----
    c "ordering" "two-async-interleave" """async function a(){ log('a1'); await 0; log('a2'); await 0; log('a3') } async function b(){ log('b1'); await 0; log('b2'); await 0; log('b3') } a(); b(); log('sync')""" "a1,b1,sync,a2,b2,a3,b3"
    c "ordering" "await-resolved-still-yields" """async function f(){ log('f1'); await Promise.resolve(); log('f2') } f(); log('after')""" "f1,after,f2"
    c "ordering" "await-vs-then-order" """async function f(){ await 0; log('await') } f(); Promise.resolve().then(function(){ log('then1') }).then(function(){log('then2')})""" "await,then1,then2"
    c "ordering" "await-promise-vs-reaction" """var p=Promise.resolve(); async function f(){ await p; log('A') } f(); p.then(function(){log('B')})""" "A,B"
    x "ordering" "async-return-promise-extra-ticks" """async function f(){ return Promise.resolve('x') } f().then(function(){log('f')}); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,2,f,3"
    c "ordering" "await-non-promise-one-tick" """async function f(){ await 1; log('f') } f(); Promise.resolve().then(function(){log('t')})""" "f,t"
    c "ordering" "sync-prefix-runs-eagerly" """async function f(){ log('s1'); await 0; log('s2') } log('before'); f(); log('after')""" "before,s1,after,s2"
    x "ordering" "rejected-async-vs-then" """async function f(){ throw 'x' } f().catch(function(e){log('c')}); Promise.resolve().then(function(){log('t')})""" "c,t"
    x "ordering" "await-thenable-takes-extra-tick" """async function f(){ await {then(r){r(1)}}; log('thenable') } f(); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,thenable,2,3"
    c "ordering" "three-asyncs-round-robin" """async function w(n){ for(var i=0;i<2;i++){ log(n+i); await 0 } } w('a'); w('b'); w('c')""" "a0,b0,c0,a1,b1,c1"

    // ---- shadowed / interfered globals ----
    c "shadowed" "local-Promise-binding" """function main(){ var Promise={}; async function f(){ var x=await 5; log('x='+x); return x } f().then(function(v){log('then '+v)}) } main()""" "x=5,then 5"
    x "shadowed" "global-Promise-replaced-after-define" """async function f(){ await 1; log('a'); return 'ret' } var Orig=Promise; globalThis.Promise=function(){ log('FAKE') }; var p=f(); globalThis.Promise=Orig; p.then(log)""" "a,ret"
    c "shadowed" "Promise-resolve-patched" """var oldResolve=Promise.resolve; Promise.resolve=function(){ log('hijack'); return oldResolve.apply(this,arguments) }; async function f(){ await 1; log('ok') } f()""" "ok"
    c "shadowed" "Promise-prototype-then-patched" """var origThen=Promise.prototype.then; Promise.prototype.then=function(){ log('then-hijack'); return origThen.apply(this,arguments) }; async function f(){ await 1; log('ok') } f()""" "ok"
    c "shadowed" "generator-unaffected-by-array-iterator" """function* g(){ yield 1; yield 2 } var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('arr-iter'); return saved.call(this) }; log(all(g()))""" "1+2"
    x "shadowed" "yield-star-array-uses-patched-iterator" """var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('arr-iter'); var i=0, self=this; return {next(){return i<self.length?{value:self[i++]*10,done:false}:{value:undefined,done:true}}}}; function* g(){ yield* [1,2] } log(all(g()))""" "arr-iter,10+20"
    c "shadowed" "generator-next-patched-direct-call" """var GP=Object.getPrototypeOf(function*(){}).prototype; var orig=GP.next; GP.next=function(v){ log('patched'); return orig.call(this,v) }; function* g(){yield 1} var it=g(); it.next()""" "patched"
    x "shadowed" "for-of-uses-patched-next" """var GP=Object.getPrototypeOf(function*(){}).prototype; var orig=GP.next; GP.next=function(v){ log('patched'); return orig.call(this,v) }; function* g(){yield 1} for(var v of g()){ log('v'+v) }""" "patched,v1,patched"

    // ---- async generators and for await ----
    x "async-gen" "basic-next" """async function* g(){ yield 1; yield 2 } var it=g(); it.next().then(function(r){ log(r.value+':'+r.done) })""" "1:false"
    x "async-gen" "for-await-async-generator" """async function* g(){ yield 'a'; await 0; yield 'b' } (async function(){ var o=[]; for await (var x of g()) o.push(x); log(o.join('+')) })()""" "a+b"
    x "async-gen" "for-await-array-of-promises" """(async function(){ var o=[]; for await (var x of [Promise.resolve(1),2,Promise.resolve(3)]) o.push(x); log(o.join('+')) })()""" "1+2+3"
    x "async-gen" "ag-return-value" """async function* g(){ yield 1; return 'R' } var it=g(); it.next().then(function(){ return it.next() }).then(function(r){ log(r.value+':'+r.done) })""" "R:true"
    x "async-gen" "await-then-yield" """async function* g(){ var x=await Promise.resolve(7); yield x*2 } g().next().then(function(r){log(r.value)})""" "14"
    x "async-gen" "for-await-break-closes" """async function* g(){ try{ yield 1; yield 2 }finally{ log('closed') } } (async function(){ for await (var x of g()){ log(x); break } log('end') })()""" "1,closed,end"
    x "async-gen" "ag-object-method" """var o={async *g(){ yield 1 }}; o.g().next().then(function(r){log(r.value)})""" "1"
    x "async-gen" "yield-star-async" """async function* i(){yield 1;yield 2} async function* o(){ yield* i(); yield 3 } (async function(){ var a=[]; for await(var x of o()) a.push(x); log(a.join('+'))})()""" "1+2+3"
  ]

// ---------------------------------------------------------------------------
// Runner
// ---------------------------------------------------------------------------

type Observed =
    | Value of string
    | Failure of string

let private flatten (s: string) =
    let t = s.Replace("\r", " ").Replace("\n", " ")
    if t.Length > 140 then t.Substring(0, 140) + "..." else t

let private envOn name = System.Environment.GetEnvironmentVariable name = "1"

/// Snapshot / restore of the globals some cases interfere with, so a case that
/// fails half way cannot poison the next one (the engine is not reset per case).
let private snapshotScript =
    "globalThis.__orig = { P: Promise, then: Promise.prototype.then, resolve: Promise.resolve, ai: Array.prototype[Symbol.iterator] }; 0"
let private snapshotGpScript =
    "globalThis.__origGp = Object.getPrototypeOf(function*(){}).prototype.next; 0"
let private restoreScript =
    "if (globalThis.__orig) { globalThis.Promise = __orig.P; Promise.prototype.then = __orig.then; Promise.resolve = __orig.resolve; Array.prototype[Symbol.iterator] = __orig.ai; } 0"
let private restoreGpScript =
    "if (globalThis.__origGp) { Object.getPrototypeOf(function*(){}).prototype.next = __origGp; } 0"

let private tryRun (code: string) =
    try Js.Program.runToString code |> ignore with _ -> ()

/// Run one case. The script runs, microtasks drain at the end of the run, then a
/// second snippet reads the collected log (how the existing async tests read results).
let private observe (cse: Case) : Observed =
    try
        Js.Program.runToString (prefix + cse.Script) |> ignore
        Value (Js.Program.runToString "__log.join(',')")
    with ex -> Failure (flatten ex.Message)

let private withTimeout (label: string) (seconds: int) (f: unit -> 'a) : 'a =
    use _timer =
        new System.Threading.Timer(
            System.Threading.TimerCallback(fun _ ->
                eprintfn "[suspend-conformance] TIMEOUT in case '%s' after %ds - the suite cannot continue (native code cannot be aborted); register this case as Skip" label seconds
                System.Console.Out.Flush()
                System.Environment.Exit 124),
            null, seconds * 1000, System.Threading.Timeout.Infinite)
    f ()

type private Outcome =
    | Pass
    | XfailOutcome of string
    | UnexpectedPass
    | Fail of string
    | Skipped of string

let private jsonString (s: string) = System.Text.Json.JsonSerializer.Serialize s

/// One JSON object per case: consumed by tools/suspend-conformance-oracle.sh.
let dumpCases (path: string) =
    let sb = System.Text.StringBuilder()
    sb.Append("[\n") |> ignore
    cases |> List.iteri (fun i k ->
        let status = match k.Status with Run -> "run" | Xfail -> "xfail" | Skip _ -> "skip"
        sb.AppendFormat("{0}{{\"name\":{1},\"category\":{2},\"status\":\"{3}\",\"script\":{4},\"expected\":{5}}}\n",
                        (if i = 0 then " " else ","), jsonString k.Name, jsonString k.Category, status,
                        jsonString (prefix + k.Script), jsonString k.Expected) |> ignore)
    sb.Append("]\n") |> ignore
    System.IO.File.WriteAllText(path, sb.ToString())
    printfn "wrote %d cases to %s" cases.Length path

let runAll () : bool =
    // Page scripts run on baseline V4 (BrowserApp sets useBaselineJIT), and the unified
    // suspension mechanism is baseline-native, so that is the only tier this gate measures.
    let baseline = true
    let discover = envOn "SUSPEND_ALL_RUN" // treat Xfail as Run: list what actually passes/fails
    let resetEach = envOn "SUSPEND_RESET"
    let filter = System.Environment.GetEnvironmentVariable "SUSPEND_FILTER"
    let timeoutSeconds =
        match System.Int32.TryParse(System.Environment.GetEnvironmentVariable "SUSPEND_CASE_TIMEOUT_S") with
        | true, n when n > 0 -> n
        | _ -> 30
    let names = cases |> List.map (fun k -> k.Name)
    if (names |> List.distinct).Length <> names.Length then failwith "duplicate case names in table"

    // Baseline setup mirrors the jsruntime testStrictBaselineV4 helper.
    let keys = [| "JS_MANAGED_BOUNDARY_STRICT"; "JS_BASELINE_V4"; "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    if baseline then
        for k in keys do System.Environment.SetEnvironmentVariable(k, "1")
        Js.Compile.Compile.useBaselineJIT <- true
        Js.Program.resetEngineForTesting()

    printfn ""
    printfn "Suspension conformance gate (tier: baseline V4 strict)"
    printfn "=========================================="
    tryRun snapshotScript
    tryRun snapshotGpScript

    // SUSPEND_PROBE=<file>: run one ad-hoc script under the gate's exact setup and print
    // what it logged (development aid; the table below is not run).
    let probe = System.Environment.GetEnvironmentVariable "SUSPEND_PROBE"
    if not (System.String.IsNullOrEmpty probe) then
        let k = { Category = "probe"; Name = probe; Status = Run; Script = System.IO.File.ReadAllText probe; Expected = "" }
        match withTimeout probe timeoutSeconds (fun () -> observe k) with
        | Value v -> printfn "PROBE value: %s" v
        | Failure m -> printfn "PROBE error: %s" m
        System.Console.Out.Flush()
        for (key, value) in saved do System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()
        true
    else

    let gcCountAtStart = Js.Runtime.Builtins.gcMinorCount()
    let outcomes = System.Collections.Generic.List<Case * Outcome>()
    try
        for k in cases do
            if not (isNull filter) && filter <> "" && not (k.Name.Contains filter) then ()
            else
            let outcome =
                match k.Status with
                | Skip reason when not (envOn "SUSPEND_RUN_SKIPPED") -> Skipped reason
                | status ->
                    if resetEach then Js.Program.resetEngineForTesting()
                    let obs = withTimeout k.Name timeoutSeconds (fun () -> observe k)
                    tryRun restoreScript
                    tryRun restoreGpScript
                    let matches = (obs = Value k.Expected)
                    let why =
                        match obs with
                        | Value v -> sprintf "got '%s', expected '%s'" (flatten v) k.Expected
                        | Failure m -> "error: " + m
                    match status, matches with
                    | Xfail, true when not discover -> UnexpectedPass
                    | Xfail, false when not discover -> XfailOutcome why
                    | _, true -> Pass
                    | _, false -> if discover && status = Xfail then XfailOutcome why else Fail why
            outcomes.Add((k, outcome))
            // Printed after the run in one piece: the engine writes its own diagnostics to stdout.
            let verdict =
                match outcome with
                | Pass -> "PASS"
                | XfailOutcome w -> sprintf "xfail  (%s)" w
                | UnexpectedPass -> "UNEXPECTED PASS: unexpected pass — remove xfail"
                | Fail w -> sprintf "FAIL: %s" w
                | Skipped r -> sprintf "skipped (%s)" r
            printfn "CASE %-14s %-46s %s" k.Category k.Name verdict
            System.Console.Out.Flush()
    finally
        if baseline then
            for (key, value) in saved do System.Environment.SetEnvironmentVariable(key, value)
            Js.Compile.Compile.useBaselineJIT <- prevBaseline
            Js.Program.resetEngineForTesting()

    let count f = outcomes |> Seq.filter (fun (_, o) -> f o) |> Seq.length
    let pass = count (function Pass -> true | _ -> false)
    let xfail = count (function XfailOutcome _ -> true | _ -> false)
    let unexpected = count (function UnexpectedPass -> true | _ -> false)
    let fail = count (function Fail _ -> true | _ -> false)
    let skipped = count (function Skipped _ -> true | _ -> false)

    let listGroup title pick =
        let items = outcomes |> Seq.choose (fun (k, o) -> pick o |> Option.map (fun w -> k, w)) |> List.ofSeq
        if not items.IsEmpty then
            printfn ""
            printfn "%s" title
            for (cat, group) in items |> List.groupBy (fun (k, _) -> k.Category) do
                printfn "  [%s] (%d)" cat group.Length
                for (k, w) in group do printfn "    - %s: %s" k.Name w
    listGroup "Expected failures (xfail) by category:" (function XfailOutcome w -> Some w | _ -> None)
    listGroup "Skipped (never executed) by category:" (function Skipped r -> Some r | _ -> None)
    listGroup "UNEXPECTED PASSES (remove xfail):" (function UnexpectedPass -> Some "unexpected pass — remove xfail" | _ -> None)
    listGroup "FAILURES:" (function Fail w -> Some w | _ -> None)

    printfn ""
    printfn "=========================================="
    printfn " Suspend conformance: total=%d pass=%d xfail=%d unexpected-pass=%d fail=%d skipped=%d"
        outcomes.Count pass xfail unexpected fail skipped
    // How hard the run exercised the collector (JS_B4_SUSPEND_GC_STRESS=1 forces one
    // collection at every suspend and every resume).
    printfn " minor collections during the run: %d" (Js.Runtime.Builtins.gcMinorCount() - gcCountAtStart)
    printfn "=========================================="
    unexpected = 0 && fail = 0
