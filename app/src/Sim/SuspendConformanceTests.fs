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
    c "gen-basic" "gen-class-method" """class A{*g(){yield 1;yield 2}} log(all(new A().g()))""" "1+2"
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
    c "yield-star" "delegate-to-array" """function* g(){yield* [1,2,3]} log(all(g()))""" "1+2+3"
    c "yield-star" "delegate-to-custom-iterator" """var iter={[Symbol.iterator](){var i=0;return {next(){return i<3?{value:i++,done:false}:{value:'R',done:true}}}}}; function* g(){var r=yield* iter; log('r='+r)} log(all(g()))""" "r=R,0+1+2"
    c "yield-star" "expression-value" """function* inner(){yield 1; return 'ret'} function* outer(){var v=yield* inner(); yield 'got '+v} log(all(outer()))""" "1+got ret"
    c "yield-star" "forwards-next-value" """function* inner(){var a=yield 'i1'; log('inner got '+a); var b=yield 'i2'; log('inner got '+b)} function* outer(){yield* inner()} var it=outer(); it.next('x'); it.next('A'); it.next('B')""" "inner got A,inner got B"
    c "yield-star" "forwards-throw" """function* inner(){try{yield 1}catch(e){log('inner caught '+e); yield 'recovered'}} function* outer(){yield* inner(); yield 'outer-end'} var it=outer(); it.next(); log(it.throw('T').value); log(it.next().value)""" "inner caught T,recovered,outer-end"
    c "yield-star" "forwards-return" """function* inner(){try{yield 1}finally{log('inner fin')}} function* outer(){try{yield* inner()}finally{log('outer fin')}} var it=outer(); it.next(); var r=it.return('R'); log(r.value+':'+r.done)""" "inner fin,outer fin,R:true"
    c "yield-star" "inner-without-throw" """var iter={[Symbol.iterator](){return {next(){return {value:1,done:false}}, return(){log('closed');return {}}}}}; function* g(){yield* iter} var it=g(); it.next(); try{it.throw('x')}catch(e){log(e instanceof TypeError)}""" "closed,true"
    c "yield-star" "delegate-to-string" """function* g(){yield* 'ab'} log(all(g()))""" "a+b"
    c "yield-star" "three-level-chain" """function* a(){yield 1; yield* b()} function* b(){yield 2; yield* c()} function* c(){yield 3} log(all(a()))""" "1+2+3"
    c "yield-star" "return-calls-custom-return" """var iter={[Symbol.iterator](){return {next(){return {value:1,done:false}}, return(v){log('ret '+v);return {value:v,done:true}}}}}; function* g(){yield* iter} var it=g(); it.next(); var r=it.return('Q'); log(r.value+':'+r.done)""" "ret Q,Q:true"
    c "yield-star" "delegate-to-empty" """function* g(){yield* []; yield 'x'} log(all(g()))""" "x"

    // ---- iteration protocol consumers ----
    c "iter-protocol" "for-of-generator" """function* g(){yield 1;yield 2;yield 3} var o=[]; for(var v of g()) o.push(v); log(o.join('+'))""" "1+2+3"
    c "iter-protocol" "for-of-break-calls-return" """function* g(){try{yield 1;yield 2;yield 3}finally{log('closed')}} for(var v of g()){ log(v); if(v==2) break }""" "1,2,closed"
    c "iter-protocol" "spread" """function* g(){yield 1;yield 2} log([...g(),3].join('+'))""" "1+2+3"
    c "iter-protocol" "destructuring-closes" """function* g(){try{yield 1;yield 2;yield 3}finally{log('closed')}} var [a,b]=g(); log(a+':'+b)""" "closed,1:2"
    c "iter-protocol" "array-from" """function* g(){yield 1;yield 2} log(Array.from(g()).join('+'))""" "1+2"
    c "iter-protocol" "for-of-infinite-break" """function* nat(){var i=0; while(true) yield i++} for(var v of nat()){ if(v>=3) break } log(v)""" "3"
    c "iter-protocol" "for-of-infinite-break-closes" """function* nat(){try{var i=0; while(true) yield i++}finally{log('closed')}} for(var v of nat()){ if(v>=2) break } log(v)""" "closed,2"
    c "iter-protocol" "destructure-infinite" """function* nat(){var i=0;while(true)yield i++} var [a,b]=nat(); log(a+':'+b)""" "0:1"
    c "iter-protocol" "for-of-return-closes" """function* g(){try{yield 1;yield 2}finally{log('closed')}} function f(){for(var v of g()){return v}} log(f())""" "closed,1"
    c "iter-protocol" "for-of-continue" """function* g(){yield 1;yield 2;yield 3} for(var v of g()){ if(v==2) continue; log(v)}""" "1,3"
    c "iter-protocol" "for-of-is-lazy" """function* g(){log('p1'); yield 1; log('p2'); yield 2} for(var v of g()){ log('v'+v) }""" "p1,v1,p2,v2"
    c "iter-protocol" "for-of-throw-closes" """function* g(){try{yield 1;yield 2}finally{log('closed')}} try{ for(var v of g()){ throw 'x' } }catch(e){log(e)}""" "closed,x"
    c "iter-protocol" "map-from-generator" """function* g(){yield ['a',1];yield ['b',2]} var m=new Map(g()); log(m.get('b'))""" "2"
    c "iter-protocol" "spread-call" """function f(a,b,c){return a+b+c} function* g(){yield 1;yield 2;yield 3} log(f(...g()))""" "6"
    c "iter-protocol" "for-of-custom-infinite-return" """var it={[Symbol.iterator](){var i=0;return{next(){return {value:i++,done:false}},return(){log('ret');return {}}}}}; for(var v of it){ if(v==2) break} log(v)""" "ret,2"

    // ---- stage S3: yield* delegation on baseline activations (expectations from Node) ----
    c "yield-star" "two-levels-forward-next-throw-return" """function* leaf(){ try{ var a=yield 'l1'; log('leaf got '+a); try{ yield 'l2' }catch(e){ log('leaf caught '+e); yield 'l3' } yield 'l4' }finally{ log('leaf fin') } } function* mid(){ try{ var r=yield* leaf(); log('mid r '+r) }finally{ log('mid fin') } } function* top(){ try{ yield* mid() }finally{ log('top fin') } } var it=top(); log(it.next().value); log(it.next('N').value); log(it.throw('T').value); var r=it.return('R'); log(r.value+':'+r.done); log(it.next().done)""" "l1,leaf got N,l2,leaf caught T,l3,leaf fin,mid fin,top fin,R:true,true"
    c "yield-star" "return-injected-inside-try-finally" """function* inner(){ try{ yield 1; yield 2 }finally{ log('inner fin') } } function* outer(){ try{ log('before'); yield* inner(); log('not reached') }finally{ log('outer fin'); yield 'cleanup' } } var it=outer(); log(it.next().value); var a=it.return('R'); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done); log(it.next().done)""" "before,1,inner fin,outer fin,cleanup:false,R:true,true"
    c "yield-star" "inner-yields-while-returning" """function* inner(){ try{ yield 1 }finally{ yield 'pending' } } function* outer(){ var v=yield* inner(); log('v '+v); yield 'after' } var it=outer(); it.next(); var a=it.return('R'); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done); log(it.next().done)""" "pending:false,v R,after:false,true"
    c "yield-star" "inner-result-object-passes-through" """var iter={[Symbol.iterator](){ var i=0; return {next(v){ i++; return i<3?{value:'v'+i,done:false,extra:'x'+i,sent:v}:{value:'fin',done:true,extra:'never'} }} }}; function* g(){ var r=yield* iter; log('r '+r) } var it=g(); var a=it.next('first'); log(a.value+':'+a.extra+':'+a.sent); var b=it.next('second'); log(b.value+':'+b.extra+':'+b.sent); var c=it.next(); log(c.value+':'+c.done+':'+c.extra)""" "v1:x1:undefined,v2:x2:second,r fin,undefined:true:undefined"
    c "yield-star" "value-mid-expression" """function* a(){ yield 'a1'; return 10 } function* b(){ yield 'b1'; return 5 } function f(x,y,z){ return x+'/'+y+'/'+z } function* g(){ var s=1+(yield* a()); log(s); log(f('p', yield* a(), yield* b())) } log(all(g()))""" "11,p/10/5,a1+a1+b1"
    c "yield-star" "throw-finishing-inner-continues-outer" """function* inner(){ try{ yield 1 }catch(e){ return 'handled '+e } } function* outer(){ var v=yield* inner(); log(v); yield 'next' } var it=outer(); it.next(); var r=it.throw('T'); log(r.value+':'+r.done)""" "handled T,next:false"
    c "yield-star" "inner-without-return-on-return" """var iter={[Symbol.iterator](){ return {next(){ return {value:1,done:false} }} }}; function* g(){ try{ yield* iter }finally{ log('fin') } } var it=g(); it.next(); var r=it.return('Q'); log(r.value+':'+r.done); log(it.next().done)""" "fin,Q:true,true"
    c "yield-star" "inner-return-not-done-keeps-delegating" """var n=0; var iter={[Symbol.iterator](){ return {next(){ return {value:'n'+(n++),done:false} }, return(v){ log('ret '+v); return n<3?{value:'still',done:false}:{value:'gone '+v,done:true} }} }}; function* g(){ yield* iter } var it=g(); it.next(); var a=it.return('A'); log(a.value+':'+a.done); it.next(); it.next(); var b=it.return('B'); log(b.value+':'+b.done)""" "ret A,still:false,ret B,gone B:true"
    c "yield-star" "non-iterable-operand-throws-inside" """function* g(){ try{ yield* 5 }catch(e){ log(e instanceof TypeError); yield 'recovered' } try{ yield* undefined }catch(e){ log(e instanceof TypeError) } } log(all(g()))""" "true,true,recovered"
    c "yield-star" "inner-next-result-not-object" """var iter={[Symbol.iterator](){ return {next(){ return 7 }} }}; function* g(){ try{ yield* iter }catch(e){ log(e instanceof TypeError) } } log(g().next().done)""" "true,true"
    c "yield-star" "inner-throws-propagates-through-outer-finally" """function* inner(){ yield 1; throw 'inner-boom' } function* outer(){ try{ yield* inner() }finally{ log('outer fin') } } var it=outer(); it.next(); try{ it.next() }catch(e){ log('caught '+e) } log(it.next().done)""" "outer fin,caught inner-boom,true"
    c "yield-star" "delegation-under-gc-pressure" """function mk(tag,n){ var i=0; return {[Symbol.iterator](){ return {next(v){ gc(); var j=[]; for(var k=0;k<300;k++) j.push({k:k,s:tag+k}); gc(); return i<n?{value:{t:tag+(i++),v:v},done:false}:{value:{r:tag+'-ret'},done:true} }} }} } function* mid(tag){ var r=yield* mk(tag,3); gc(); return r.r } function* top(){ var a=yield* mid('a'); var b=yield* mid('b'); return a+'+'+b } var it=top(); var out=[]; var r=it.next({s:0}); var n=0; while(!r.done){ out.push(r.value.t+(r.value.v?r.value.v.s:'')); var pad=[]; for(var q=0;q<500;q++) pad.push([q]); gc(); r=it.next({s:++n}) } log(out.join(',')); log(r.value)""" "a0,a11,a22,b0,b14,b25,a-ret+b-ret"
    c "yield-star" "recursive-tree-walk" """function* walk(t){ if(!t) return 0; var l=yield* walk(t.l); yield t.v; var r=yield* walk(t.r); return l+r+1 } var it=walk({v:2,l:{v:1},r:{v:4,l:{v:3},r:{v:5}}}); var o=[]; var s=it.next(); while(!s.done){ o.push(s.value); s=it.next() } log(o.join('+')); log(s.value)""" "1+2+3+4+5,5"
    c "gen-basic" "class-static-and-computed-generator-methods" """class S3Coll{ constructor(){ this.a=[1,2,3] } *[Symbol.iterator](){ yield* this.a } static *range(n){ for(var i=0;i<n;i++) yield i } *pairs(){ for(var v of this.a) yield v+':'+v*v } } log([...new S3Coll()].join('+')); log(all(S3Coll.range(3))); log(all(new S3Coll().pairs())); var o=[]; for(var v of new S3Coll()) o.push(v*2); log(o.join('+'))""" "1+2+3,0+1+2,1:1+2:4+3:9,2+4+6"

    // ---- stage S3: lazy, closing iteration protocol (expectations from Node) ----
    c "iter-protocol" "for-of-return-closes-before-later-values" """function* g(){ try{ log('y1'); yield 1; log('y2'); yield 2 }finally{ log('closed') } } function f(){ for(var v of g()){ log('body '+v); return v } } log(f())""" "y1,body 1,closed,1"
    c "iter-protocol" "for-of-throw-closes-before-later-values" """function* g(){ try{ log('y1'); yield 1; log('y2'); yield 2 }finally{ log('closed') } } try{ for(var v of g()){ log('body '+v); throw 'x' } }catch(e){ log(e) }""" "y1,body 1,closed,x"
    c "iter-protocol" "next-observes-loop-body-effects" """var limit=2; var it={[Symbol.iterator](){ var i=0; return {next(){ return i<limit?{value:i++,done:false}:{value:undefined,done:true} }} }}; var seen=[]; for(var v of it){ seen.push(v); if(v==1 && limit<5) limit=5 } log(seen.join('+'))""" "0+1+2+3+4"
    c "iter-protocol" "side-effects-interleave-per-iteration" """var it={[Symbol.iterator](){ var i=0; return {next(){ log('next'+i); return i<3?{value:i++,done:false}:{value:undefined,done:true} }} }}; for(var v of it){ log('body'+v) } log('end')""" "next0,body0,next1,body1,next2,body2,next3,end"
    c "iter-protocol" "for-of-break-in-nested-try-finally" """function* g(){ try{ yield 1; yield 2; yield 3 }finally{ log('gen closed') } } function f(){ for(var v of g()){ try{ try{ if(v==2) break; log('v'+v) }finally{ log('inner fin '+v) } }finally{ log('outer fin '+v) } } log('after') } f()""" "v1,inner fin 1,outer fin 1,inner fin 2,outer fin 2,gen closed,after"
    c "iter-protocol" "for-of-inside-try-finally-break-and-return" """function* g(){ try{ yield 1; yield 2 }finally{ log('closed') } } function f(mode){ try{ for(var v of g()){ if(mode=='b') break; if(mode=='r') return 'ret'; if(mode=='t') throw 'thr' } return 'normal' }finally{ log('fin '+mode) } } log(f('b')); log(f('r')); try{ f('t') }catch(e){ log(e) } log(f('n'))""" "closed,fin b,normal,closed,fin r,ret,closed,fin t,thr,closed,fin n,normal"
    c "iter-protocol" "labeled-continue-closes-inner-only" """function* mk(tag,n){ try{ for(var i=0;i<n;i++) yield tag+i }finally{ log('closed '+tag) } } outer: for(var a of mk('o',2)){ for(var b of mk('i',3)){ if(b=='i1') continue outer; log(a+b) } log('never') } log('end')""" "o0i0,closed i,o1i0,closed i,closed o,end"
    c "iter-protocol" "labeled-break-closes-inner-then-outer" """function* mk(tag,n){ try{ for(var i=0;i<n;i++) yield tag+i }finally{ log('closed '+tag) } } outer: for(var a of mk('o',3)){ for(var b of mk('i',3)){ if(a=='o1') break outer; if(b=='i1') break; log(a+b) } log('tail '+a) } log('end')""" "o0i0,closed i,tail o0,closed i,closed o,end"
    c "iter-protocol" "nested-return-closes-inner-then-outer" """function* mk(tag){ try{ yield tag+1; yield tag+2 }finally{ log('closed '+tag) } } function f(){ for(var a of mk('o')){ for(var b of mk('i')){ return a+b } } } log(f())""" "closed i,closed o,o1i1"
    c "iter-protocol" "continue-and-exhaustion-do-not-close" """var it={[Symbol.iterator](){ var i=0; return {next(){ return i<3?{value:i++,done:false}:{value:undefined,done:true} }, return(){ log('return'); return {} }} }}; for(var v of it){ if(v==1) continue; log('v'+v) } log('end')""" "v0,v2,end"
    c "iter-protocol" "return-method-throwing" """function mk(){ return {[Symbol.iterator](){ return this }, next(){ return {value:1,done:false} }, return(){ log('return'); throw 'from-return' }} } try{ for(var v of mk()){ throw 'body' } }catch(e){ log('1 '+e) } try{ for(var v of mk()){ break } }catch(e){ log('2 '+e) } function f(){ for(var v of mk()){ return 'r' } } try{ log(f()) }catch(e){ log('3 '+e) }""" "return,1 body,return,2 from-return,return,3 from-return"
    c "iter-protocol" "return-result-not-object" """function mk(){ return {[Symbol.iterator](){ return this }, next(){ return {value:1,done:false} }, return(){ log('return'); return 5 }} } try{ for(var v of mk()){ break } }catch(e){ log('1 '+(e instanceof TypeError)) } try{ for(var v of mk()){ throw 'body' } }catch(e){ log('2 '+e) }""" "return,1 true,return,2 body"
    c "iter-protocol" "next-throwing-does-not-close" """var n=0; var it={[Symbol.iterator](){ return this }, next(){ if(++n==2) throw 'next-boom'; return {value:n,done:false} }, return(){ log('return'); return {} }}; try{ for(var v of it){ log('v'+v) } }catch(e){ log(e) }""" "v1,next-boom"
    c "iter-protocol" "result-done-getter-throwing-does-not-close" """var it2={[Symbol.iterator](){ return this }, next(){ return {get done(){ throw 'done-boom' }, value:1} }, return(){ log('return'); return {} }}; try{ for(var v of it2){ log('never') } }catch(e){ log(e) }""" "done-boom"
    c "iter-protocol" "accessor-done-and-value-on-results" """var n=0; var it={[Symbol.iterator](){ return this }, get next(){ log('get next'); return function(){ return {get done(){ log('gd'); return n++>=2 }, get value(){ log('gv'); return 'val'+n }} } }}; for(var v of it){ log('body '+v) } log([...it].length); n=0; var [a]=it; log(a)""" "get next,gd,gv,body val1,gd,gv,body val2,gd,get next,gd,0,get next,gd,gv,val1"
    c "iter-protocol" "non-iterable-is-typeerror" """try{ for(var v of {a:1,[Symbol.iterator]:5}){ log('never') } }catch(e){ log(e instanceof TypeError) } try{ for(var v of {[Symbol.iterator](){ return 3 }}){ log('never') } }catch(e){ log(e instanceof TypeError) } try{ for(var v of {[Symbol.iterator](){ return {next(){ return 1 }} }}){ log('never') } }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    c "iter-protocol" "for-of-in-generator-suspends-mid-loop" """function* src(){ try{ yield 1; yield 2; yield 3 }finally{ log('src closed') } } function* g(){ try{ for(var v of src()){ var got=yield v*10; log('got '+got) } }finally{ log('g fin') } } var it=g(); log(it.next().value); gc(); log(it.next('a').value); gc(); var r=it.return('R'); log(r.value+':'+r.done); var it2=g(); it2.next(); try{ it2.throw('X') }catch(e){ log('caught '+e) } log(all(g()))""" "10,got a,20,src closed,g fin,R:true,src closed,g fin,caught X,got undefined,got undefined,got undefined,src closed,g fin,10+20+30"
    c "iter-protocol" "nested-for-of-in-generator-across-suspends" """function* mk(tag,n){ try{ for(var i=0;i<n;i++){ gc(); yield tag+i } }finally{ log('closed '+tag) } } function* g(){ for(var a of mk('o',2)){ for(var b of mk('i',2)){ var junk=[]; for(var k=0;k<200;k++) junk.push({k:k}); yield a+b } } } var it=g(); var o=[]; o.push(it.next().value); gc(); o.push(it.next().value); gc(); o.push(it.next().value); log(o.join('+')); var r=it.return('R'); log(r.value+':'+r.done)""" "closed i,o0i0+o0i1+o1i0,closed i,closed o,R:true"
    c "iter-protocol" "arrays-mutated-during-for-of" """var a=[1,2,3]; var n=0; for(var v of a){ if(n++<3) a.push(v*10) } log(a.join('+')+':'+n); var b=[1,2,3,4]; var s=[]; for(var v of b){ s.push(v); b.length=2 } log(s.join('+')); var c=[1,,3]; var t=[]; for(var v of c){ t.push(String(v)) } log(t.join('+')); var d=[]; for(var i=0;i<100;i++) d.push(i); var sum=0; for(var v of d){ sum+=v } log(sum)""" "1+2+3+10+20+30:6,1+2,1+undefined+3,4950"
    c "iter-protocol" "large-arrays" """var a=[]; for(var i=0;i<70000;i++) a.push(1); var n=0, s=0; for(var v of a){ n++; s+=v } log(n+':'+s); var b=new Array(70000).fill(2); n=0; s=0; for(var v of b){ n++; s+=v } log(n+':'+s)""" "70000:70000,70000:140000"
    c "iter-protocol" "for-of-destructuring-patterns" """var o=[]; for(var [k,v] of new Map([['a',1],['b',2]])) o.push(k+'='+v); for(const {x,y} of [{x:1,y:2},{x:3,y:4}]) o.push(x+y); for(let [p,[q,r]] of [[1,[2,3]]]) o.push(p+q+r); log(o.join('+')); function* g(){ try{ yield [1,2]; yield [3,4] }finally{ log('closed') } } for(var [m,n] of g()){ log(m+':'+n); break }""" "a=1+b=2+3+7+6,1:2,closed"
    c "iter-protocol" "for-of-strings-sets-maps" """var o=[]; for(var ch of 'abc') o.push(ch); for(var v of new Set([1,2,2,3])) o.push(v); for(var e of new Map([['k','v']])) o.push(e[0]+e[1]); log(o.join('+'))""" "a+b+c+1+2+3+kv"
    c "iter-protocol" "destructuring-does-not-close-when-exhausted" """function mk(n){ var i=0; return {[Symbol.iterator](){ return this }, next(){ log('next'); return i<n?{value:i++,done:false}:{value:undefined,done:true} }, return(){ log('return'); return {} }} } var [a,b,c]=mk(2); log(a+':'+b+':'+c); var [d]=mk(2); log(d); var [e,...rest]=mk(3); log(e+':'+rest.join('|')); var []=mk(1); log('empty')""" "next,next,next,0:1:undefined,next,return,0,next,next,next,next,0:1|2,return,empty"
    c "iter-protocol" "destructuring-assignment-parameters-nested" """function* g(){ try{ yield 1; yield [2,3]; yield 4 }finally{ log('closed') } } var x,y,z; [x,[y,z]]=g(); log(x+':'+y+':'+z); function f([p,q],{r:[s]}){ return p+':'+String(q)+':'+s } log(f(g(),{r:g()})); var [h=7,i=8]=(function*(){ yield undefined })(); log(h+':'+i)""" "closed,1:2:3,closed,closed,1:2,3:1,7:8"
    c "iter-protocol" "destructuring-arrays-and-strings" """var [a,b,...c]=[1,2,3,4]; log(a+':'+b+':'+c.join('|')); var [d,,e]='xyz'; log(d+e); var [f,g]=[1]; log(f+':'+g); var arr=[5,6]; var [h,i]=arr; arr.push(7); log(h+':'+i+':'+arr.length)""" "1:2:3|4,xz,1:undefined,5:6:3"
    c "iter-protocol" "spread-and-array-from-custom-iterators" """function mk(n){ var i=0; return {[Symbol.iterator](){ return this }, next(){ return i<n?{value:i++,done:false}:{value:undefined,done:true} }, return(){ log('return'); return {} }} } log([...mk(3)].join('+')); log(Math.max(...mk(4))); log(Array.from(mk(3),function(v,i){ return v*10+i }).join('+')); log(Array.from({length:2,0:'a',1:'b'}).join('+')); log(Array.from('hi').join('+')); log([...'yo',...[1,2],...new Set([3])].join('+'))""" "0+1+2,3,0+11+22,a+b,h+i,y+o+1+2+3"
    c "iter-protocol" "infinite-iterators-terminate" """function* nat(){ var i=0; while(true) yield i++ } var s=0; outer: for(var a of nat()){ for(var b of nat()){ if(b>a) continue outer; if(a>3) break outer; s+=a*b } } log(s); var [x,y,z]=nat(); log(x+':'+y+':'+z); function first(n){ var o=[]; for(var v of nat()){ if(o.length==n) return o; o.push(v) } } log(first(4).join('+'))""" "25,0:1:2,0+1+2+3"
    c "gc-roots" "spread-nested-in-spread-under-gc" """function mk2(tag){ var i=0; return {[Symbol.iterator](){ return {next(){ gc(); var j=[]; for(var k=0;k<200;k++) j.push({k:k}); return i<2?{value:tag+'.'+(i++),done:false}:{value:undefined,done:true} }} }} } var o={[Symbol.iterator](){ var i=0; return {next(){ gc(); if(i<3){ i++; var inner=[...mk2('t'+i)]; gc(); return {value:inner.join('|'),done:false} } return {done:true,value:undefined} }} }}; log(['head',...o,'tail'].join('+')); function cat(){ return Array.prototype.slice.call(arguments).join('/') } log(cat(...o,...mk2('z')))""" "head+t1.0|t1.1+t2.0|t2.1+t3.0|t3.1+tail,t1.0|t1.1/t2.0|t2.1/t3.0|t3.1/z.0/z.1"
    c "gc-roots" "array-from-custom-iterator-under-gc" """function mk(n){ return {[Symbol.iterator](){ var i=0; return {next(){ gc(); var j=[]; for(var k=0;k<400;k++) j.push({k:k,s:'x'+k}); gc(); return i<n?{value:{v:i++},done:false}:{value:undefined,done:true} }} }} } log(Array.from(mk(5)).map(function(o){ return o.v }).join('+')); log(Array.from(mk(4),function(o){ gc(); var pad=[]; for(var q=0;q<300;q++) pad.push([q]); return {w:o.v*2} }).map(function(o){ return o.w }).join('+'))""" "0+1+2+3+4,0+2+4+6"
    c "gc-roots" "for-of-record-survives-collections" """function mk(n){ return {[Symbol.iterator](){ var i=0; return {next(){ gc(); return i<n?{value:{v:i++},done:false}:{value:undefined,done:true} }, return(){ log('return'); return {} }} }} } var t=0; for(var o of mk(6)){ var junk=[]; for(var k=0;k<1500;k++) junk.push({k:k,a:[k]}); gc(); t+=o.v; gc() } log(t); for(var o of mk(6)){ var junk2=[]; for(var k=0;k<1500;k++) junk2.push({k:k}); gc(); if(o.v==3) break } log(o.v)""" "15,return,3"
    c "gc-roots" "destructuring-iterator-under-gc" """function mk(n){ return {[Symbol.iterator](){ var i=0; return {next(){ gc(); var j=[]; for(var k=0;k<400;k++) j.push({k:k}); gc(); return i<n?{value:{v:'e'+(i++)},done:false}:{value:undefined,done:true} }, return(){ gc(); log('return'); return {} }} }} } var [a,b,c]=mk(5); gc(); log(a.v+b.v+c.v); var [d,...rest]=mk(4); gc(); log(d.v+':'+rest.map(function(o){ return o.v }).join('|'))""" "return,e0e1e2,e0:e1|e2|e3"
    c "shadowed" "patched-array-iterator-honoured-by-all-consumers" """var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('patched'); var i=0, self=this; return {next(){ return i<self.length?{value:self[i++]+100,done:false}:{value:undefined,done:true} }} }; var o=[]; for(var v of [1,2]) o.push(v); var sp=[...[3,4]]; var [p,q]=[5,6]; var af=Array.from([7,8]); function f(a,b){ return a+'&'+b } var call=f(...[9,10]); Array.prototype[Symbol.iterator]=saved; log(o.join('+')); log(sp.join('+')); log(p+':'+q); log(af.join('+')); log(call); var o2=[]; for(var v of [1,2]) o2.push(v); log(o2.join('+'))""" "patched,patched,patched,patched,patched,101+102,103+104,105:106,107+108,109&110,1+2"
    c "shadowed" "patched-array-iterator-prototype-next" """var AIP=Object.getPrototypeOf([][Symbol.iterator]()); var orig=AIP.next; AIP.next=function(){ var r=orig.call(this); if(!r.done) r.value=r.value*2; return r }; var o=[], sp, a, b; try{ for(var v of [1,2,3]) o.push(v); sp=[...[4,5]]; [a,b]=[6,7] }finally{ AIP.next=orig } log(o.join('+')); log(sp.join('+')); log(a+':'+b); var o2=[]; for(var v of [1,2]) o2.push(v); log(o2.join('+'))""" "2+4+6,8+10,12:14,1+2"
    // xfail: an @@iterator defined on an array *instance* is found by a JS-level read
    // (`a[Symbol.iterator]`) but not by the runtime's property-read builtins the protocol uses
    // (they answer with Array.prototype's), so the array still counts as pristine. Assigning
    // `a[Symbol.iterator] = f` is worse still: it overwrites element 0. Both predate S3.
    c "shadowed" "own-iterator-on-array-instance" """var a=[1,2,3]; Object.defineProperty(a,Symbol.iterator,{value:function*(){ yield 'x'; yield 'y' }}); var o=[]; for(var v of a) o.push(v); log(o.join('+')); log([...a].join('+')); var [p,q,r]=a; log(p+':'+q+':'+r)""" "x+y,x+y,x:y:undefined"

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

    // ---- ordinary (non-suspending) JavaScript: closures, this, parameters, destructuring, labels,
    //      switch, loops, accessors, operators, try/catch (added with the HL-tier mode; expectations from Node) ----
    c "plain-closure" "counter-and-independent-instances" """function mk(){ var n=0; return function(){ return ++n } } var c=mk(); c(); log(c()); var d=mk(); log(d()); log(c())""" "2,1,3"
    c "plain-closure" "var-captured-in-loop-is-shared" """var fs=[]; for(var i=0;i<3;i++){ fs.push(function(){ return i }) } log(fs.map(function(f){ return f() }).join('+'))""" "3+3+3"
    c "plain-closure" "let-captured-per-iteration" """var fs=[]; for(let i=0;i<3;i++){ fs.push(function(){ return i }) } log(fs.map(function(f){ return f() }).join('+'))""" "0+1+2"
    c "plain-closure" "two-closures-share-one-variable" """function mk(){ var v=1; return {inc:function(){ v+=10 }, get:function(){ return v }} } var o=mk(); o.inc(); o.inc(); log(o.get())""" "21"
    c "plain-closure" "hoisted-inner-functions" """log(f()); function f(){ return g()+h(2); function g(){ return 'g' } function h(n){ return n*2 } }""" "g4"
    c "plain-closure" "recursion-and-mutual-recursion" """function fib(n){ return n<2?n:fib(n-1)+fib(n-2) } function ev(n){ return n==0?true:od(n-1) } function od(n){ return n==0?false:ev(n-1) } log(fib(15)); log(ev(10)); log(od(7))""" "610,true,true"
    c "plain-closure" "three-level-capture" """function a(x){ return function(y){ return function(z){ x++; return x+y+z } } } var f=a(1)(10); log(f(100)); log(f(100))""" "112,113"
    c "plain-closure" "iife-and-captured-parameter" """var r=(function(a,b){ var t=a; a=b; b=t; return function(){ return a+':'+b } })(1,2); log(r())""" "2:1"
    c "plain-closure" "named-function-expression-self-reference" """var f=function fact(n){ return n<=1?1:n*fact(n-1) }; var g=f; f=null; log(g(5))""" "120"
    c "plain-this" "method-call-and-detached" """var o={k:'K', m:function(){ return this.k }}; log(o.m()); var d=o.m; globalThis.k='G'; log(d()); log((0,o.m)())""" "K,G,G"
    c "plain-this" "call-apply-bind" """function f(a,b){ return this.p+a+b } log(f.call({p:'c'},1,2)); log(f.apply({p:'a'},[3,4])); var b=f.bind({p:'b'},5); log(b(6)); log(b.call({p:'x'},7))""" "c12,a34,b56,b57"
    c "plain-this" "arrow-captures-lexical-this" """var o={k:'K', m:function(){ var a=()=>this.k; var inner={k:'I', run:a}; return inner.run()+[1].map(()=>this.k).join('') }}; log(o.m())""" "KK"
    c "plain-this" "constructor-and-prototype" """function P(n){ this.n=n } P.prototype.get=function(){ return 'p'+this.n }; var a=new P(1), b=new P(2); log(a.get()+b.get()); log(a instanceof P); log(a.constructor===P); log(Object.getPrototypeOf(a)===P.prototype)""" "p1p2,true,true,true"
    c "plain-this" "constructor-returning-object" """function A(){ this.x=1; return {x:2} } function B(){ this.x=1; return 5 } log(new A().x); log(new B().x)""" "2,1"
    c "plain-this" "class-fields-methods-static" """class A{ constructor(n){ this.n=n } get(){ return this.n } static make(n){ return new A(n*2) } } log(new A(3).get()); log(A.make(3).get()); log(typeof A)""" "3,6,function"
    c "plain-this" "class-inheritance-and-super" """class A{ constructor(n){ this.n=n } who(){ return 'A'+this.n } } class B extends A{ constructor(n){ super(n+1); this.m=n } who(){ return 'B'+this.m+'>'+super.who() } } var b=new B(1); log(b.who()); log(b instanceof A); log(b instanceof B)""" "B1>A2,true,true"
    c "plain-this" "method-on-prototype-chain" """var base={hi:function(){ return 'hi '+this.name }}; var o=Object.create(base); o.name='o'; log(o.hi()); log(Object.prototype.hasOwnProperty.call(o,'hi'))""" "hi o,false"
    c "plain-params" "plain-rest-parameters" """function f(a,...r){ return a+':'+r.length+':'+r.join('|') } log(f(1)); log(f(1,2,3)); log(((...xs)=>xs.length)(1,2,3,4))""" "1:0:,1:2:2|3,4"
    c "plain-params" "plain-default-parameters" """function f(a,b=a+1,c=b*2){ return a+','+b+','+c } log(f(1)); log(f(1,5)); log(f(1,undefined,9)); log(f(1,null))""" "1,2,4,1,5,10,1,2,9,1,null,0"
    c "plain-params" "default-evaluated-per-call" """var n=0; function f(x=++n){ return x } f(); f(7); log(f()); log(n)""" "2,2"
    c "plain-params" "arguments-object" """function f(a){ return arguments.length+':'+arguments[1]+':'+Array.prototype.slice.call(arguments).join('|') } log(f(1,2,3)); log(f())""" "3:2:1|2|3,0:undefined:"
    c "plain-params" "missing-and-extra-arguments" """function f(a,b,c){ return String(a)+String(b)+String(c) } log(f(1)); log(f(1,2,3,4))""" "1undefinedundefined,123"
    c "plain-destructure" "object-pattern-defaults-rename-nested" """var {a,b:bb,c=3,d:{e,f=6}}={a:1,b:2,d:{e:5}}; log([a,bb,c,e,f].join('+'))""" "1+2+3+5+6"
    c "plain-destructure" "array-pattern-swap-holes-rest" """var x=1,y=2; [x,y]=[y,x]; log(x+':'+y); var [p,,q=9,...r]=[1,2,undefined,4,5]; log(p+':'+q+':'+r.join('|'))""" "2:1,1:9:4|5"
    c "plain-destructure" "parameter-patterns" """function f({a,b=2},[c,d]=[3,4]){ return a+b+c+d } log(f({a:1})); log(f({a:1,b:10},[20,30])); var g=({x},[y,z])=>x+y+z; log(g({x:1},[2,3]))""" "10,61,6"
    c "plain-destructure" "assignment-to-members-and-object-rest" """var o={}; ({a:o.x,b:o['y']}={a:1,b:2}); log(o.x+':'+o.y); var {k,...others}={k:1,m:2,n:3}; log(k+':'+Object.keys(others).sort().join('|'))""" "1:2,1:m|n"
    c "plain-label" "labeled-break-nested-loops" """var o=[]; outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(i==1&&j==1) break outer; o.push(i+''+j) } } log(o.join('+')); log(i+':'+j)""" "00+01+02+10,1:1"
    c "plain-label" "labeled-continue-nested-loops" """var o=[]; outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j==1) continue outer; o.push(i+''+j) } o.push('never') } log(o.join('+'))""" "00+10+20"
    c "plain-label" "labeled-block-break" """var o=[]; blk: { o.push('a'); if(o.length) break blk; o.push('no') } o.push('b'); log(o.join('+'))""" "a+b"
    c "plain-label" "unlabeled-break-inside-labeled-block-in-loop" """var o=[]; for(var i=0;i<3;i++){ blk: { if(i==1) break; o.push('in'+i) } o.push('after'+i) } log(o.join('+'))""" "in0+after0"
    c "plain-label" "labeled-continue-in-while-and-do" """var o=[]; var i=0; a: while(i<3){ i++; var j=0; do{ j++; if(j==2) continue a; o.push(i+''+j) }while(j<3) } log(o.join('+'))""" "11+21+31"
    c "plain-switch" "fallthrough-and-default" """function f(x){ var o=[]; switch(x){ case 1: o.push('one'); case 2: o.push('two'); break; case 3: o.push('three'); default: o.push('dflt') } return o.join('+') } log(f(1)); log(f(2)); log(f(3)); log(f(9))""" "one+two,two,three+dflt,dflt"
    c "plain-switch" "default-in-the-middle" """function f(x){ var o=[]; switch(x){ case 1: o.push('one'); break; default: o.push('dflt'); case 2: o.push('two') } return o.join('+') } log(f(1)); log(f(2)); log(f(9))""" "one,two,dflt+two"
    c "plain-switch" "strict-matching-and-expression-cases" """function f(x){ switch(x){ case '1': return 'str'; case 1: return 'num'; case 1+1: return 'two'; case null: return 'null' } return 'none' } log(f(1)); log(f('1')); log(f(2)); log(f(null)); log(f(undefined))""" "num,str,two,null,none"
    c "plain-switch" "continue-inside-switch-in-loop" """var o=[]; for(var i=0;i<4;i++){ switch(i){ case 1: continue; case 2: break; default: o.push('d'+i) } o.push('a'+i) } log(o.join('+'))""" "d0+a0+a2+d3+a3"
    c "plain-switch" "return-and-nested-switch" """function f(a,b){ switch(a){ case 1: switch(b){ case 1: return 'x'; default: break } return 'y'; default: return 'z' } } log(f(1,1)+f(1,2)+f(2,1))""" "xyz"
    c "plain-switch" "case-tests-evaluated-lazily-in-order" """var o=[]; function t(v){ o.push('t'+v); return v } switch(2){ case t(1): o.push('b1'); break; case t(2): o.push('b2'); break; case t(3): o.push('b3') } log(o.join('+'))""" "t1+t2+b2"
    c "plain-loop" "for-continue-runs-update" """var o=[]; for(var i=0;i<5;i++){ if(i%2) continue; o.push(i) } log(o.join('+')); log(i)""" "0+2+4,5"
    c "plain-loop" "while-and-do-while-break-continue" """var o=[]; var i=0; while(true){ i++; if(i==2) continue; if(i>4) break; o.push(i) } var j=0; do{ j++; if(j==2) continue; o.push('d'+j) }while(j<3); log(o.join('+'))""" "1+3+4+d1+d3"
    c "plain-loop" "nested-loops-inner-break-only" """var o=[]; for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j>i) break; o.push(i+''+j) } } log(o.join('+'))""" "00+10+11+20+21+22"
    c "plain-loop" "for-in-own-and-inherited" """var p={inh:1}; var o=Object.create(p); o.a=1; o.b=2; var ks=[]; for(var k in o) ks.push(k); log(ks.join('+')); var arr=[]; for(var i in {x:1,y:2}) arr.push(typeof i+i); log(arr.join('+'))""" "a+b+inh,stringx+stringy"
    c "plain-loop" "for-with-empty-clauses-and-multiple-vars" """var o=[]; for(var i=0,j=10;;i++,j--){ if(i>=j) break; if(i==1) continue; o.push(i+':'+j) } log(o.length+':'+o[0]+':'+o[3])""" "4:0:10:4:6"
    c "plain-loop" "for-of-plain-array-break-continue" """var o=[]; for(var v of [1,2,3,4,5]){ if(v==2) continue; if(v==4) break; o.push(v) } log(o.join('+')); for(const ch of 'ab') o.push(ch); log(o.join('+'))""" "1+3,1+3+a+b"
    c "plain-loop" "for-of-in-function-with-return" """function find(a,p){ for(var v of a){ if(p(v)) return v } return 'none' } log(find([1,2,3],function(v){ return v>1 })); log(find([],function(){ return true }))""" "2,none"
    c "plain-accessor" "object-literal-getter-setter" """var o={_v:1, get v(){ return this._v*2 }, set v(x){ this._v=x+1 }}; log(o.v); o.v=10; log(o.v); o.v+=1; log(o._v)""" "2,22,24"
    c "plain-accessor" "class-getter-setter" """class A{ constructor(){ this._n=1 } get n(){ return 'g'+this._n } set n(v){ this._n=v*2 } } var a=new A(); log(a.n); a.n=4; log(a.n)""" "g1,g8"
    c "plain-accessor" "define-property-accessor-and-inheritance" """var calls=[]; var p={}; Object.defineProperty(p,'x',{get:function(){ calls.push('get'); return 7 }, set:function(v){ calls.push('set'+v) }, configurable:true}); var c=Object.create(p); log(c.x); c.x=3; log(Object.keys(c).length); log(calls.join('+'))""" "7,0,get+set3"
    c "plain-expr" "short-circuit-side-effects" """var o=[]; function t(v,n){ o.push(n); return v } t(0,'a')&&t(1,'b'); t(1,'c')||t(1,'d'); t(null,'e')??t(1,'f'); t(0,'g')??t(1,'h'); log(o.join('+')); log((0||'x')+(1&&'y')+(null??'z')+(0??'w'))""" "a+c+e+f+g,xyz0"
    c "plain-expr" "compound-assignment-and-increments" """var o={n:1,a:[1,2]}; o.n+=2; o.n*=3; o.a[1]-=5; var i=0; var a=i++ + ++i; var k='n'; o[k]++; --o.a[0]; log([o.n,o.a.join('|'),i,a].join('+')); var u; u??=5; var z=0; z||=7; var w=1; w&&=9; log(u+':'+z+':'+w)""" "10+0|-3+2+2,5:7:9"
    c "plain-expr" "conditional-comma-typeof-void" """var x=5; log(x>3?(x>4?'a':'b'):'c'); log((1,2,3)); log(typeof undeclaredName); log(typeof null+typeof function(){}+typeof 1+typeof 's'+typeof undefined+typeof {}); log(void 0)""" "a,3,undefined,objectfunctionnumberstringundefinedobject,undefined"
    c "plain-expr" "delete-in-instanceof" """var o={a:1,b:2}; log(delete o.a); log('a' in o); log('b' in o); log([] instanceof Array); log({} instanceof Array); log(Object.keys(o).join())""" "true,false,true,true,false,b"
    c "plain-expr" "arithmetic-and-bitwise" """log(7%3); log(-7%3); log(2**10); log(7/2); log(5&3); log(5|3); log(5^3); log(~5); log(1<<4); log(-16>>2); log(-16>>>28); log(0.1+0.2==0.3); log(1/0); log(0/0)""" "1,-1,1024,3.5,1,7,6,-6,16,-4,15,false,Infinity,NaN"
    c "plain-expr" "equality-and-relational" """log(1=='1'); log(1==='1'); log(null==undefined); log(null===undefined); log(NaN==NaN); log('a'<'b'); log('10'<'9'); log(10<9); log('10'<9); log(1+'2'); log('3'*'4')""" "true,false,true,false,false,true,true,false,false,12,12"
    c "plain-expr" "template-optional-chaining-spread" """var o={a:{b:[1,2]}}; log(`x${o.a.b[1]}y${1+1}`); log(o.z?.b); log(o.a?.b?.[0]); log(o.f?.()); function s(a,b,c){ return a+b+c } log(s(...[1,2],3)); log([0,...[1,2],3].join('')); var c={...o,k:1}; log(Object.keys(c).sort().join())""" "x2y2,undefined,1,undefined,6,0123,a,k"
    c "plain-expr" "evaluation-order-of-call-and-member" """var o=[]; function t(n){ o.push(n); return n } var obj={f:function(a,b){ return a+b }}; (t('obj'),obj)[(t('key'),'f')](t(1),t(2)); var arr=[]; arr[t(0)]=t('rhs'); log(o.join('+'))""" "obj+key+1+2+0+rhs"
    c "plain-expr" "object-literal-forms" """var k='dyn'; var v=5; var o={v, [k+'1']:1, m(){ return this.v }, 'q r':2, 3:'three'}; log(o.v+':'+o.dyn1+':'+o.m()+':'+o['q r']+':'+o[3]); log(Object.keys(o).sort().join('|'))""" "5:1:5:2:three,3|dyn1|m|q r|v"
    c "plain-try" "catch-thrown-value-and-error-object" """try{ throw 'v' }catch(e){ log(e) } try{ throw new Error('m') }catch(e){ log(e.message+':'+(e instanceof Error)) } log('end')""" "v,m:true,end"
    c "plain-try" "runtime-type-errors" """try{ var und=undefined; und.x }catch(e){ log(e instanceof TypeError) } try{ null() }catch(e){ log(e instanceof TypeError) } try{ (void 0).f() }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    c "plain-try" "throw-in-callee-caught-in-caller" """function a(){ throw 'deep' } function b(){ a(); log('no') } function c(){ try{ b() }catch(e){ return 'c:'+e } } log(c()); log(c())""" "c:deep,c:deep"
    c "plain-try" "nested-catch-and-rethrow" """try{ try{ throw 'a' }catch(e){ log('in '+e); throw e+'b' } }catch(e2){ log('out '+e2) } log('end')""" "in a,out ab,end"
    c "plain-try" "catch-parameter-scope" """var e='outer'; try{ throw 'inner' }catch(e){ log(e); var v='hoisted' } log(e); log(v);""" "inner,outer,hoisted"
    c "plain-try" "break-continue-return-out-of-try-catch" """function f(){ var o=[]; for(var i=0;i<4;i++){ try{ if(i==0) continue; if(i==2) break; o.push('t'+i) }catch(e){ o.push('no') } } try{ return o.join('+') }catch(e){} } log(f()); try{ throw 'after' }catch(e){ log(e) }""" "t1,after"
    c "plain-try" "handler-chain-intact-after-many-exits" """function g(n){ for(var i=0;i<n;i++){ try{ try{ if(i%3==0) continue; if(i==7) break; if(i==5) throw 'x' }catch(e){ continue } }catch(e){ } } return i } log(g(9)); function h(){ try{ try{ return 'h' }catch(e){} }catch(e){} } log(h()); try{ throw 'still caught' }catch(e){ log(e) }""" "7,h,still caught"
    c "plain-try" "exception-through-native-callback" """try{ [1,2,3].forEach(function(v){ if(v==2) throw 'cb'+v }) }catch(e){ log(e) } try{ [3,1,2].sort(function(){ throw 'cmp' }) }catch(e){ log(e) } log('end')""" "cb2,cmp,end"
    c "plain-try" "catch-in-loop-resumes" """var o=[]; for(var i=0;i<3;i++){ try{ if(i==1) throw 'e'; o.push('ok'+i) }catch(e){ o.push('c'+i) } } log(o.join('+'))""" "ok0+c1+ok2"
    c "plain-finally" "finally-normal-completion-in-loop" """var o=[]; for(var i=0;i<2;i++){ try{ o.push('t'+i) }finally{ o.push('f'+i) } } log(o.join('+'))""" "t0+f0+t1+f1"
    c "plain-finally" "throw-through-two-finallies-preserves-value" """function f(){ try{ try{ throw {tag:'T'} }finally{ log('in') } }finally{ log('out') } } try{ f() }catch(e){ log(e.tag) }""" "in,out,T"
    c "plain-finally" "runtime-error-through-finally" """function f(){ try{ null.x }finally{ log('fin') } } try{ f() }catch(e){ log(e instanceof TypeError) }""" "fin,true"
    c "plain-finally" "callee-throw-through-caller-finally" """function t(){ throw 'callee' } function f(){ try{ t() }finally{ log('fin') } } try{ f() }catch(e){ log(e) }""" "fin,callee"
    c "plain-finally" "finally-return-swallows-throw" """function f(){ try{ throw 'x' }finally{ return 'fin' } } log(f())""" "fin"
    c "plain-finally" "continue-in-finally-swallows-return" """function f(){ var o=[]; for(var i=0;i<2;i++){ try{ return 'r' }finally{ o.push(i); continue } } return o.join('+') } log(f())""" "0+1"
    c "plain-finally" "finally-in-switch-in-loop-with-labels" """var o=[]; a: for(var i=0;i<3;i++){ switch(i){ case 0: try{ continue a }finally{ o.push('f0') } case 1: try{ break }finally{ o.push('f1') } default: try{ break a }finally{ o.push('f2') } } o.push('after'+i) } log(o.join('+'))""" "f0+f1+after1+f2"
    c "plain-finally" "nested-functions-each-with-finally" """function inner(){ try{ return 'i' }finally{ log('inner fin') } } function outer(){ try{ return inner()+'o' }finally{ log('outer fin') } } log(outer())""" "inner fin,outer fin,io"
    c "plain-finally" "catch-param-visible-finally-sees-updates" """function f(){ var s=''; try{ throw 'e' }catch(x){ s+=x; return s }finally{ s+='F'; log(s) } } log(f())""" "eF,e"
    c "plain-finally" "three-nested-finallies-break-to-middle-label" """var o=[]; a: { try{ b: { try{ try{ break b }finally{ o.push(1) } }finally{ o.push(2) } o.push('no') } o.push('mid') }finally{ o.push(3) } } log(o.join('+'))""" "1+2+mid+3"

    // ---- known gaps in ordinary JS, tracked here instead of in a report (expectations from Node).
    //      Not fixed yet; each is xfail on the tier(s) where it fails, with the observed failure. ----
    // baseline: got 'undefined,undefined,undefined'
    x "plain-baseline-gaps" "function-length-property" """function f3(a,b,c){} log(f3.length); log((function(){}).length); log(((a,b)=>0).length)""" "3,0,2"
    c "plain-baseline-gaps" "object-rest-key-order" """var {k,...others}={k:1,m:2,n:3}; log(Object.keys(others).join('|'))""" "m|n"
    c "plain-baseline-gaps" "object-spread-key-order" """var src={a:1,b:2}; var c={...src,k:1}; log(Object.keys(c).join())""" "a,b,k"
    c "plain-baseline-gaps" "object-literal-key-order-with-integer-keys" """var dk='dyn'; var sv=5; var o={sv, [dk+'1']:1, m(){ return 1 }, 'q r':2, 3:'three'}; log(Object.keys(o).join('|'))""" "3|sv|dyn1|m|q r"
    c "plain-baseline-gaps" "for-in-over-array-yields-only-indices" """var seen=[]; for(var i in ['x','y']) seen.push(typeof i+i); log(seen.join('+'))""" "string0+string1"
    c "plain-baseline-gaps" "class-static-getter" """class SG{ static get S(){ return 'static' } } log(SG.S)""" "static"
    c "plain-baseline-gaps" "array-to-string-in-concatenation" """log([1,2]+''); log('a'+[3,[4,5]])""" "1,2,a3,4,5"
    // passes on baseline; HL tier only (see HlTierExpectations)
    c "plain-baseline-gaps" "undeclared-name-throws-reference-error" """try{ notDefinedAnywhere; log('no') }catch(e){ log(e instanceof ReferenceError) }""" "true"
    c "plain-baseline-gaps" "destructured-catch-parameter" """try{ throw {a:1} }catch({a}){ log(a) }""" "1"
    c "plain-baseline-gaps" "rest-element-pattern-parameter" """var g=({x},...[y,z])=>x+y+z; log(g({x:1},2,3))""" "6"

    // ---- plain-keys (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-keys" "keys-literal-int-then-string" """var o={b:1,2:1,a:1,1:1}; log(Object.keys(o).join('|'))""" "1|2|b|a"
    c "plain-keys" "keys-assigned-order" """var o={}; o.z=1; o.a=2; o[5]=3; o.m=4; o[1]=5; log(Object.keys(o).join('|'))""" "1|5|z|a|m"
    c "plain-keys" "keys-twelve-computed" """var o={}; for(var i=0;i<12;i++){ o['p'+i+'_x']=i } var ks=Object.keys(o); log(ks.join('|')); log(ks[11])""" "p0_x|p1_x|p2_x|p3_x|p4_x|p5_x|p6_x|p7_x|p8_x|p9_x|p10_x|p11_x,p11_x"
    c "plain-keys" "keys-forty-computed" """var o={}; for(var i=0;i<40;i++){ o['k'+i]=i } log(Object.keys(o).join(''))""" "k0k1k2k3k4k5k6k7k8k9k10k11k12k13k14k15k16k17k18k19k20k21k22k23k24k25k26k27k28k29k30k31k32k33k34k35k36k37k38k39"
    c "plain-keys" "keys-twenty-literal" """var o={a:1,b:2,c:3,d:4,e:5,f:6,g:7,h:8,i:9,j:10,k:11,l:12,m:13,n:14,o:15,p:16,q:17,r:18,s:19,t:20}; log(Object.keys(o).join(''))""" "abcdefghijklmnopqrst"
    // baseline: got 'a|b|c,a|c', expected 'b|c|a,c|a'
    x "plain-keys" "keys-delete-readd" """var o={a:1,b:2,c:3}; delete o.a; o.a=9; log(Object.keys(o).join('|')); delete o.b; log(Object.keys(o).join('|'))""" "b|c|a,c|a"
    c "plain-keys" "keys-undefined-valued" """var o={a:undefined,b:1}; o.c=undefined; log(Object.keys(o).join('|')); log('a' in o); log(o.hasOwnProperty('c'))""" "a|b|c,true,true"
    c "plain-keys" "for-in-order-own-then-proto" """var p={z:1,1:1,y:1}; var o=Object.create(p); o.b=1; o[3]=1; o.a=1; o[0]=1; var s=[]; for(var k in o) s.push(k); log(s.join('|'))""" "0|3|b|a|1|z|y"
    c "plain-keys" "for-in-shadowed-and-nonenumerable" """var p={a:1,b:2}; var o=Object.create(p); Object.defineProperty(o,'a',{value:1,enumerable:false}); o.c=3; var s=[]; for(var k in o) s.push(k); log(s.join('|'))""" "c|b"
    c "plain-keys" "json-stringify-order" """var o={b:1,10:'x',a:{d:1,2:2,c:3},1:'y'}; log(JSON.stringify(o))""" "{\"1\":\"y\",\"10\":\"x\",\"b\":1,\"a\":{\"2\":2,\"d\":1,\"c\":3}}"
    c "plain-keys" "entries-values-order" """var o={y:1,2:'two',x:3,1:'one'}; log(Object.entries(o).join(';')); log(Object.values(o).join(';'))""" "1,one;2,two;y,1;x,3,one;two;1;3"
    c "plain-keys" "assign-order" """var t=Object.assign({q:0},{b:1,3:3,a:2},{1:1,c:3}); log(Object.keys(t).join('|'))""" "1|3|q|b|a|c"
    c "plain-keys" "spread-order-overrides" """var a={x:1,y:2,3:3}; var b={...a,x:9,1:1,z:0,...{y:5,w:1}}; log(Object.keys(b).join('|')); log(JSON.stringify(b))""" "1|3|x|y|z|w,{\"1\":1,\"3\":3,\"x\":9,\"y\":5,\"z\":0,\"w\":1}"
    c "plain-keys" "rest-order" """var {b,...r}={c:1,b:2,2:2,a:3,1:1}; log(Object.keys(r).join('|'))""" "1|2|c|a"
    c "plain-keys" "own-property-names-order" """var o={b:1,2:2}; Object.defineProperty(o,'h',{value:1,enumerable:false}); o.a=1; o[1]=1; log(Object.getOwnPropertyNames(o).join('|'))""" "1|2|b|h|a"
    c "plain-keys" "symbols-last-and-separate" """var s1=Symbol('s1'), s2=Symbol('s2'); var o={[s1]:1,b:2,[s2]:3,1:1,a:4}; log(Object.keys(o).join('|')); log(Object.getOwnPropertySymbols(o).length); log(Object.getOwnPropertySymbols(o)[0]===s1); log(Object.getOwnPropertySymbols(o)[1]===s2); log(JSON.stringify(o))""" "1|b|a,2,true,true,{\"1\":1,\"b\":2,\"a\":4}"
    c "plain-keys" "integer-like-key-forms" """var o={}; o['01']=1; o['1']=2; o['-1']=3; o['1.5']=4; o['4294967295']=5; o['4294967294']=6; o[0]=7; log(Object.keys(o).join('|'))""" "0|1|4294967294|01|-1|1.5|4294967295"
    c "plain-keys" "class-instance-field-order" """class A{ constructor(){ this.z=1; this.a=2 } } class B extends A{ constructor(){ super(); this.m=3; this[0]=4 } } log(Object.keys(new B()).join('|'))""" "0|z|a|m"
    // baseline: got '0|1|2|3|foo|bar,0|1|2|3|length|foo|bar,0,x;1,y;2,;3,z;foo,1;bar,2', expected '0|1|3|foo|bar,0|1|3|length|foo|bar,0,x;1,y;3,z;foo,1;bar,2'
    x "plain-keys" "keys-of-array-with-props" """var a=['x','y',,'z']; a.foo=1; a.bar=2; log(Object.keys(a).join('|')); log(Object.getOwnPropertyNames(a).join('|')); log(Object.entries(a).join(';'))""" "0|1|3|foo|bar,0|1|3|length|foo|bar,0,x;1,y;3,z;foo,1;bar,2"
    c "plain-keys" "for-in-array-with-props" """var a=['x','y']; a.foo=1; var s=[]; for(var k in a) s.push(k); log(s.join('|'))""" "0|1|foo"
    // baseline: got 'undefined:5,0|1|3|4', expected '1:5,0|1|3|4|foo'
    x "plain-keys" "array-expando-survives-growth" """var a=['x','y']; a.foo=1; a[3]='z'; a.push('w'); log(a.foo+':'+a.length); log(Object.keys(a).join('|'))""" "1:5,0|1|3|4|foo"
    // baseline: got '3,1|b|h,false', expected '4,1|b|h,true'
    x "plain-keys" "reflect-ownkeys-strings-then-symbols" """var s1=Symbol('s1'); var o={[s1]:1,b:2,1:1}; Object.defineProperty(o,'h',{value:1}); var k=Reflect.ownKeys(o); log(k.length); log(k.slice(0,3).join('|')); log(k[3]===s1)""" "4,1|b|h,true"
    c "plain-keys" "keys-of-string-and-function" """log(Object.keys('ab').join('|')); function f(){} f.b=1; f.a=2; log(Object.keys(f).join('|'))""" "0|1,b|a"
    c "plain-keys" "keys-many-objects-same-shape" """function mk(i){ var o={}; o.b=i; o.a=i; o[i]=i; return o } var r=[]; for(var i=0;i<3;i++) r.push(Object.keys(mk(i)).join('')); log(r.join('|'))""" "0ba|1ba|2ba"
    c "plain-keys" "define-property-order" """var o={}; Object.defineProperty(o,'b',{value:1,enumerable:true}); Object.defineProperty(o,'a',{get(){return 1},enumerable:true}); o.c=1; log(Object.keys(o).join('|'))""" "b|a|c"
    // baseline: got 'a|b|c', expected 'a|c'
    x "plain-keys" "for-in-mutation-during" """var o={a:1,b:2,c:3}; var s=[]; for(var k in o){ s.push(k); delete o.b; o.d=4 } log(s.join('|'))""" "a|c"
    c "plain-keys" "keys-literal-duplicate-and-computed" """var k='b'; var o={a:1,[k]:2,a:3,c:4,[k]:5}; log(Object.keys(o).join('|')+':'+o.a+o.b)""" "a|b|c:35"
    c "plain-keys" "named-and-computed-interleaved" """var o={a:1}; var k='x'; o[k+1]=2; o.b=3; o[k+2]=4; o.c=5; log(Object.keys(o).join('|')); log(JSON.stringify(o))""" "a|x1|b|x2|c,{\"a\":1,\"x1\":2,\"b\":3,\"x2\":4,\"c\":5}"
    c "plain-keys" "computed-delete-readd-moves-to-end" """var o={}; var ks=['p','q','r']; for(var i=0;i<3;i++) o[ks[i]+'_']=i; delete o[ks[0]+'_']; o[ks[0]+'_']=9; log(Object.keys(o).join('|')); log(JSON.stringify(o))""" "q_|r_|p_,{\"q_\":1,\"r_\":2,\"p_\":9}"
    c "plain-keys" "many-computed-with-deletes" """var o={}; for(var i=0;i<200;i++){ o['k'+i]=i } for(var i=0;i<200;i+=3){ delete o['k'+i] } o['k0']=0; var ks=Object.keys(o); log(ks.length+':'+ks[0]+':'+ks[1]+':'+ks[ks.length-1])""" "134:k1:k2:k0"
    c "plain-keys" "integer-keys-sorted-numerically" """var o={}; [10,9,100,1,0,33,2].forEach(function(n){ o[n]=n; o['s'+n]=n }); log(Object.keys(o).join('|'))""" "0|1|2|9|10|33|100|s10|s9|s100|s1|s0|s33|s2"
    c "plain-keys" "object-values-entries-run-getters" """var n=0; var o={get a(){ n++; return 'A' }, b:2}; log(Object.values(o).join('|')); log(Object.entries(o).join(';')); log(n); log(JSON.stringify(Object.assign({},o)))""" "A|2,a,A;b,2,2,{\"a\":\"A\",\"b\":2}"
    c "plain-keys" "for-in-prototype-methods-enumerable" """function F(){ this.a=1; this.b=2 } F.prototype.m=function(){}; F.prototype.b=0; F.prototype.z=1; var t=[]; for(var k in new F()) t.push(k); log(t.join('|'))""" "a|b|m|z"
    c "plain-keys" "descriptor-object-key-order" """var o={a:1,get b(){return 1}}; log(Object.keys(Object.getOwnPropertyDescriptor(o,'a')).join('|')); log(Object.keys(Object.getOwnPropertyDescriptor(o,'b')).join('|'))""" "value|writable|enumerable|configurable,get|set|enumerable|configurable"
    c "plain-keys" "spread-array-and-string-into-object" """var o={...['a','b'],...'xyz',k:1}; log(JSON.stringify(o)); log(JSON.stringify(Object.assign({},'hi',[7])))""" "{\"0\":\"x\",\"1\":\"y\",\"2\":\"z\",\"k\":1},{\"0\":7,\"1\":\"i\"}"
    c "plain-keys" "json-stringify-array-of-objects-order" """var a=[{b:1,a:2},{2:1,1:2,x:{z:1,y:2}}]; log(JSON.stringify(a))""" "[{\"b\":1,\"a\":2},{\"1\":2,\"2\":1,\"x\":{\"z\":1,\"y\":2}}]"

    // ---- plain-accessor (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-accessor" "static-getter-setter" """class S{ static get v(){ return S._v||'init' } static set v(x){ S._v='set:'+x } } log(S.v); S.v=3; log(S.v); log(typeof Object.getOwnPropertyDescriptor(S,'v').get)""" "init,set:3,function"
    c "plain-accessor" "static-getter-inherited" """class A{ static get who(){ return 'A:'+this.name } } class B extends A{} log(A.who); log(B.who)""" "A:A,A:B"
    c "plain-accessor" "instance-getter-setter-class" """class P{ constructor(){ this._x=1 } get x(){ return this._x*2 } set x(v){ this._x=v } } var p=new P(); log(p.x); p.x=5; log(p.x); log(p['x']); var k='x'; log(p[k]); p[k]=7; log(p._x)""" "2,10,10,10,7"
    c "plain-accessor" "getter-on-prototype-chain" """class A{ get g(){ return 'g'+this.n } } class B extends A{ constructor(){ super(); this.n=1 } } var b=new B(); log(b.g); log(Object.getPrototypeOf(b).g); log('g' in b); log(b.hasOwnProperty('g'))""" "g1,gundefined,true,false"
    c "plain-accessor" "define-property-getter" """var o={}; var n=0; Object.defineProperty(o,'g',{get:function(){ n++; return 'got'+n }, enumerable:true, configurable:true}); log(o.g); log(o['g']); var k='g'; log(o[k]); log(n)""" "got1,got2,got3,3"
    c "plain-accessor" "define-property-setter-only" """var o={}; var seen=[]; Object.defineProperty(o,'s',{set:function(v){ seen.push(v) }}); o.s=1; o['s']=2; var k='s'; o[k]=3; log(seen.join('|')); log(o.s)""" "1|2|3,undefined"
    c "plain-accessor" "getter-in-destructuring" """var o={get a(){ return 1 }, get b(){ return {c:2} }}; var {a, b:{c}}=o; log(a+':'+c); var [x]=[o.a]; log(x); function f({a}){ return a } log(f(o))""" "1:2,1,1"
    c "plain-accessor" "getter-in-loop-ic" """class C{ constructor(i){ this.i=i } get d(){ return this.i*2 } } var s=0; for(var i=0;i<50;i++){ s+=new C(i).d } log(s); var o={get z(){ return 1 }}; var t=0; for(var i=0;i<50;i++){ t+=o.z } log(t)""" "2450,50"
    c "plain-accessor" "getter-then-shape-change" """var o={get g(){ return this.k }}; o.k=1; log(o.g); o.j=2; log(o.g); delete o.k; log(o.g)""" "1,1,undefined"
    c "plain-accessor" "setter-in-compound-assignment" """var o={_n:1, get n(){ return this._n }, set n(v){ this._n=v }}; o.n+=5; o.n++; log(o.n); o.n*=2; log(o._n)""" "7,14"
    c "plain-accessor" "getter-values-entries-assign-spread" """var n=0; var o={get a(){ n++; return 'A' }, b:2}; log(Object.values(o).join('|')); log(Object.entries(o).join(';')); log(JSON.stringify(Object.assign({},o))); log(JSON.stringify({...o})); log(JSON.stringify(o)); log(n)""" "A|2,a,A;b,2,{\"a\":\"A\",\"b\":2},{\"a\":\"A\",\"b\":2},{\"a\":\"A\",\"b\":2},5"
    c "plain-accessor" "getter-via-call-apply-and-method" """var o={get f(){ return function(){ return 'called:'+(this===o) } }}; log(o.f()); log(o['f']()); var a=[{get len(){ return 3 }}]; log(a[0].len)""" "called:true,called:true,3"
    c "plain-accessor" "getter-descriptor-shape" """var o={get a(){ return 1 }, set a(v){}, b:1}; var d=Object.getOwnPropertyDescriptor(o,'a'); log(typeof d.get+':'+typeof d.set+':'+d.enumerable+':'+d.configurable+':'+('value' in d)); class K{ get m(){ return 1 } } var e=Object.getOwnPropertyDescriptor(K.prototype,'m'); log(typeof e.get+':'+e.set+':'+e.enumerable+':'+e.configurable)""" "function:function:true:true:false,function:undefined:false:true"
    c "plain-accessor" "getter-throws-propagates" """var o={get bad(){ throw new Error('boom') }}; try{ o.bad }catch(e){ log(e.message) } try{ var {bad}=o }catch(e){ log('d:'+e.message) } try{ Object.values(o) }catch(e){ log('v:'+e.message) }""" "boom,d:boom,v:boom"
    c "plain-accessor" "in-and-hasown-with-accessors" """var o={get a(){ return undefined }}; Object.defineProperty(o,'b',{get(){ return 1 }}); log('a' in o); log('b' in o); log(o.hasOwnProperty('a')); log(Object.keys(o).join('|')); log(o.a===undefined)""" "true,true,true,a,true"
    c "plain-accessor" "static-and-instance-same-name" """class T{ static get id(){ return 's' } get id(){ return 'i' } } log(T.id+new T().id); class U extends T{ static get id(){ return super.id+'u' } get id(){ return super.id+'u' } } log(U.id+new U().id)""" "si,suiu"
    // baseline: error: Expected TComma but got TLBracket at line 2, column 25 near TLBracket
    x "plain-accessor" "computed-accessor-names" """var k='dyn'; var o={get [k](){ return 1 }, set [k+'2'](v){ this.w=v }}; log(o.dyn); o.dyn2=5; log(o.w); class Q{ get [k](){ return 'q' } static get [k](){ return 'sq' } } log(new Q().dyn+Q.dyn)""" "1,5,qsq"
    c "plain-accessor" "read-after-delete-at-warm-site" """function rd(x){ return x.k } var p={k:1,j:2}; rd(p); rd(p); delete p.k; log(rd(p)); log(rd(p)); p.k=5; log(rd(p)); var proto={k:'inh'}; var q=Object.create(proto); q.k=1; q.j=2; rd(q); rd(q); delete q.k; log(rd(q)); log(rd(q)); q.k=9; log(rd(q)); log(rd(q))""" "undefined,undefined,5,inh,inh,9,9"
    c "plain-accessor" "method-call-after-delete-at-warm-site" """function cc(x){ try{ return x.f() }catch(e){ return 'TypeError:'+(e instanceof TypeError) } } var n={f:function(){return 'f'},g:1}; cc(n); cc(n); delete n.f; log(cc(n)); log(cc(n)); n.f=function(){ return 'again' }; log(cc(n))""" "TypeError:true,TypeError:true,again"
    c "plain-accessor" "getter-after-delete-of-backing-field" """var o={get g(){ return this.k }}; o.k=1; log(o.g); o.j=2; log(o.g); delete o.k; log(o.g); o.k=3; log(o.g)""" "1,1,undefined,3"
    // baseline: got 'B,true,false,undefined,true', expected 'B,true,false,TypeError:true,true'
    x "plain-accessor" "static-method-this-and-inheritance" """class A{ static make(){ return new this() } static who(){ return this.name } who(){ return 'i' } } class B extends A{} log(B.who()); log(B.make() instanceof B); log(A.make() instanceof B); var f=A.who; try{ log(f()) }catch(e){ log('TypeError:'+(e instanceof TypeError)) } log(Object.getPrototypeOf(B)===A)""" "B,true,false,TypeError:true,true"
    c "plain-accessor" "static-member-reassigned" """class C{ static m(){ return 1 } } var old=C.m; C.m=function(){ return 2 }; log(C.m()+':'+old()); var D=C; log(D.m()); class E{ static m(){ return 'E' } } var shadow=function(E){ return E.m() }; log(shadow({m:function(){ return 'arg' }}))""" "2:1,2,arg"

    // ---- plain-enumerable (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-enumerable" "for-in-over-array-no-inherited-keys" """var s=[]; for(var k in [7,8]) s.push(k); for(var k in 'ab') s.push(k); for(var k in {}) s.push('obj:'+k); for(var k in function(){}) s.push('fn:'+k); log(s.join('|'))""" "0|1|0|1"
    c "plain-enumerable" "builtin-prototype-methods-not-enumerable" """var names=['Object','Function','Array','String','Number','Boolean','RegExp','Date','Promise','Map','Set']; var bad=[]; names.forEach(function(n){ var p=globalThis[n].prototype; for(var k in p){ bad.push(n+'.prototype.'+k) } Object.keys(p).forEach(function(k){ bad.push(n+'#'+k) }) }); log(bad.length+':'+bad.join(' '))""" "0:"
    c "plain-enumerable" "builtin-constructor-statics-not-enumerable" """var names=['Object','Array','String','Number','Symbol','Promise','Math','JSON','Reflect']; var bad=[]; names.forEach(function(n){ Object.keys(globalThis[n]).forEach(function(k){ bad.push(n+'.'+k) }) }); log(bad.length+':'+bad.join(' '))""" "0:"
    c "plain-enumerable" "builtin-constant-attributes" """var d=Object.getOwnPropertyDescriptor(Number,'MAX_SAFE_INTEGER'); log([d.writable,d.enumerable,d.configurable].join()); var e=Object.getOwnPropertyDescriptor(Math,'PI'); log([e.writable,e.enumerable,e.configurable].join()); var f=Object.getOwnPropertyDescriptor(Array.prototype,'constructor'); log([f.writable,f.enumerable,f.configurable].join()); var g=Object.getOwnPropertyDescriptor(Symbol,'iterator'); log([g.writable,g.enumerable,g.configurable].join())""" "false,false,false,false,false,false,true,false,true,false,false,false"
    c "plain-enumerable" "math-constant-not-writable" """var before=Math.PI; Math.PI=3; Number.MAX_VALUE=1; log(Math.PI===before); log(Number.MAX_VALUE>1e300); log(Object.keys(Math).length)""" "true,true,0"
    c "plain-enumerable" "regexp-prototype-accessors" """var d=Object.getOwnPropertyDescriptor(RegExp.prototype,'source'); log(typeof d.get+':'+d.enumerable+':'+d.configurable); var r=/a+b/gi; log(r.source+':'+r.flags); log(Object.keys(r).length); var s=[]; for(var k in r) s.push(k); log(s.length)""" "function:false:true,a+b:gi,0,0"
    c "plain-enumerable" "class-members-not-enumerable" """class A{ constructor(){ this.x=1 } m(){} get g(){ return 1 } set g(v){} static s(){} static get t(){ return 1 } ['c'+1](){} } var s=[]; for(var k in new A()) s.push(k); log(s.join('|')); log(Object.keys(A.prototype).length+':'+Object.keys(A).length); var d=Object.getOwnPropertyDescriptor(A.prototype,'m'); log([d.writable,d.enumerable,d.configurable].join()); log(Object.getOwnPropertyNames(A.prototype).sort().join('|'))""" "x,0:0,true,false,true,c1|constructor|g|m"
    c "plain-enumerable" "function-own-keys" """function f(a,b){} f.x=1; log(Object.keys(f).join('|')); f.prototype.y=2; log(Object.keys(f).join('|')); log(Object.keys(f.prototype).join('|')); var s=[]; for(var k in new f()) s.push(k); log(s.join('|')); log(Object.keys(()=>1).length)""" "x,x,y,y,0"
    // baseline: error: Uncaught JavaScript exception in builtin-access len=520: 0xB0 detail=value=[object Object] name=TypeError message=Cannot read properties of ...
    x "plain-enumerable" "property-is-enumerable" """var o={a:1}; Object.defineProperty(o,'h',{value:1}); log(o.propertyIsEnumerable('a')+':'+o.propertyIsEnumerable('h')+':'+o.propertyIsEnumerable('zz')); log([1].propertyIsEnumerable(0)+':'+[1].propertyIsEnumerable('length')); log(Array.prototype.propertyIsEnumerable('push'))""" "true:false:false,true:false,false"
    // baseline: got '3,3,true:true,{"name":"Error","message":"boom","stack":"Error: boom"}', expected '0,0,true:false,{}'
    x "plain-enumerable" "error-instance-keys" """var e=new Error('boom'); log(Object.keys(e).length); var s=[]; for(var k in e) s.push(k); log(s.length); log(e.hasOwnProperty('message')+':'+e.hasOwnProperty('name')); log(JSON.stringify(e))""" "0,0,true:false,{}"
    // baseline: got '1:1,true,{"size":1}{"size":1},1:1', expected '0:0,false,{}{},1:1'
    x "plain-enumerable" "map-and-set-instance-keys" """var m=new Map([[1,2]]); var t=new Set([1]); log(Object.keys(m).length+':'+Object.keys(t).length); log(m.hasOwnProperty('size')); log(JSON.stringify(m)+JSON.stringify(t)); log(m.size+':'+t.size)""" "0:0,false,{}{},1:1"
    // baseline: got '4,4', expected '0,0'
    x "plain-enumerable" "generator-prototype-keys" """function* g(){} var p=Object.getPrototypeOf(g).prototype; log(Object.keys(p).length); var s=[]; for(var k in g()) s.push(k); log(s.length)""" "0,0"
    // baseline: got 'false,false,false,1,true,0,false,false,undefined', expected 'false,false,false,1,false,0,false,false,undefined'
    x "plain-enumerable" "define-property-defaults-false" """var o={}; Object.defineProperty(o,'a',{value:1}); var d=Object.getOwnPropertyDescriptor(o,'a'); log([d.writable,d.enumerable,d.configurable].join()); o.a=2; log(o.a); log(delete o.a); log(Object.keys(o).length); Object.defineProperty(o,'b',{get(){ return 1 }}); var e=Object.getOwnPropertyDescriptor(o,'b'); log([e.enumerable,e.configurable,typeof e.set].join())""" "false,false,false,1,false,0,false,false,undefined"
    // baseline: got '0|1,,', expected '0|1,0|1,0|1'
    x "plain-enumerable" "arguments-and-string-object-keys" """function f(){ return Object.keys(arguments).join('|') } log(f('a','b')); log(Object.keys(new String('ab')).join('|')); var s=[]; for(var k in new String('xy')) s.push(k); log(s.join('|'))""" "0|1,0|1,0|1"

    // ---- plain-coercion (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-coercion" "array-to-string-concat" """log([1,2]+''); log('a'+[3,[4,5]]); log([]+'|'); log([null,undefined,1]+''); log(String([1,[2,3]])); log(`${[1,2]}`)""" "1,2,a3,4,5,|,,,1,1,2,3,1,2"
    c "plain-coercion" "array-with-custom-join-and-tostring" """var a=[1,2]; a.join=function(){ return 'J' }; log(a+''); var b=[1,2]; b.toString=function(){ return 'T' }; log(b+''); log(String(b)); log(`${b}`); var c=[5]; log(c*2); log([]+[]); log([1]==1); log([1,2]=='1,2')""" "J,T,T,T,10,,true,true"
    c "plain-coercion" "object-valueof-in-arithmetic" """var o={valueOf(){ return 7 }}; log(o+1); log(o*2); log(o-1); log(o/7); log(-o); log(+o); log(o>6); log(o<=7); log(o==7); log(o+'s'); log(`${o}`); log(String(o))""" "8,14,6,1,-7,7,true,true,true,7s,[object Object],[object Object]"
    c "plain-coercion" "object-tostring-in-string-contexts" """var o={toString(){ return 'TS' }}; log(o+''); log(`${o}`); log(String(o)); log('x'.concat(o)); log([o,o].join('-')); log(o+1); log(o=='TS'); log('ab'.indexOf({toString(){ return 'b' }})); log(Number({toString(){ return '42' }}))""" "TS,TS,TS,xTS,TS-TS,TS1,true,1,42"
    c "plain-coercion" "valueof-preferred-over-tostring-for-number" """var o={valueOf(){ return 3 }, toString(){ return 'str' }}; log(o+1); log(o+''); log(`${o}`); log(String(o)); log(o*1); log(Number(o)); log(o<4); log([o]+'')""" "4,3,str,str,3,3,true,str"
    c "plain-coercion" "symbol-toprimitive-hints" """var seen=[]; var o={[Symbol.toPrimitive](h){ seen.push(h); return h==='number'?5:h==='string'?'S':'D' }}; log(o+1); log(o*2); log(`${o}`); log(String(o)); log(o+''); log(o==5); log(o<6); log(Number(o)); log(seen.join('|'))""" "D1,10,S,S,D,false,true,5,default|number|string|string|default|default|number|number"
    // baseline: got '18,91,no,no', expected '18,91,true,true'
    x "plain-coercion" "valueof-returning-object-falls-back" """var o={valueOf(){ return {} }, toString(){ return '9' }}; log(o*2); log(o+1); var p={valueOf(){ return {} }, toString(){ return {} }}; try{ p+1; log('no') }catch(e){ log(e instanceof TypeError) } try{ String(p); log('no') }catch(e){ log(e instanceof TypeError) }""" "18,91,true,true"
    // Was an expected failure (`Math.min()` / `Math.max()` gave 0): the Math closures captured
    // the raw int64 bits of the infinities, and an environment slot holds a 32-bit JS value.
    // The QuoteLang raw-capture rule rejected those captures; the constants are functions now.
    c "plain-coercion" "math-functions-coerce-objects" """var a={valueOf(){ return 1 }}, b={valueOf(){ return 5 }}; log(Math.max(a,b)); log(Math.min(a,b)); log(Math.abs({valueOf(){ return -3 }})); log(Math.floor({valueOf(){ return 2.7 }})); log(Math.pow(b,2)); log(Math.max('3',[4],true)); log(Math.min()); log(Math.max()); log(Math.round('2.5')); log(Math.sqrt([16]))""" "5,1,3,2,25,4,Infinity,-Infinity,3,4"
    c "plain-coercion" "relational-and-equality-with-objects" """var d={valueOf(){ return 2 }}; log(d<3); log(3>d); log(d>=2); log(d==2); log(d!=2); log(d===2); log([2]>1); log('b'>{toString(){ return 'a' }}); log(null==0); log(undefined==null); log('1'==1); log(true==1); log([0]==false); log(({})=='[object Object]')""" "true,true,true,true,false,false,true,true,false,true,true,true,true,true"
    c "plain-coercion" "string-methods-coerce-arguments" """var o={toString(){ return 'b' }}; log('abc'.indexOf(o)); log('abc'.includes(o)); log('abc'.startsWith({toString(){ return 'a' }})); log('a-b'.split({toString(){ return '-' }}).length); log('abc'.replace(o,'X')); log('x'.concat(1,null,undefined,[2,3],o)); log('abc'.charAt({valueOf(){ return 1 }})); log('abc'.slice('1')); log('5'.padStart({valueOf(){ return 3 }},o)); log('ab'.repeat('2'))""" "1,true,true,2,aXc,x1nullundefined2,3b,b,bc,bb5,abab"
    c "plain-coercion" "number-and-parse-coerce" """log(Number([5])); log(Number([])); log(Number([1,2])); log(Number({})); log(Number(null)); log(Number(undefined)); log(Number('  12  ')); log(Number('0x10')); log(Number(true)); log(parseInt({toString(){ return '42px' }})); log(parseFloat([3.5])); log(isNaN({valueOf(){ return NaN }})); log(Number(new Date(5)))""" "5,0,NaN,NaN,0,NaN,12,16,1,42,3.5,true,5"
    c "plain-coercion" "date-prefers-string-in-addition" """var d=new Date(0); log(typeof (d+1)); log(typeof (d-1)); log(d-0); log(typeof `${d}`); log(d==d.toString()); log(+d)""" "string,number,0,string,true,0"
    // baseline: got 'null|undefined|true|1.5|1,2|[object Object],||||[object Object],nullundefined,-1--2,@@s1049512', expected 'null|undefined|true|1.5|1,2|[object Object],||||[object Object],nullundefined,-1--2,Symbol(d)'
    x "plain-coercion" "template-and-join-with-null-undefined" """log(`${null}|${undefined}|${true}|${1.50}|${[1,[2]]}|${{}}`); log([null,undefined,[],[[]],{}].join('|')); log(String(null)+String(undefined)); log([,1,,2].join('-')); log(String(Symbol('d')))""" "null|undefined|true|1.5|1,2|[object Object],||||[object Object],nullundefined,-1--2,Symbol(d)"
    c "plain-coercion" "increment-and-compound-on-objects" """var o={valueOf(){ return 4 }}; var x=o; x++; log(x); var y=o; y+=1; log(y); var z=o; z*=2; log(z); var s={toString(){ return 'q' }}; var t=s; t+='!'; log(t); var u='5'; u++; log(u); var w=[2]; w-=1; log(w)""" "5,5,8,q!,6,1"
    // baseline: got ',undefined,20,undefined,undefined,,1|null|undefined|true', expected 'key,1,20,30,10,1,2,1,2|null|undefined|1.5|true'
    x "plain-coercion" "array-index-and-property-key-coercion" """var o={}; var k={toString(){ return 'key' }}; o[k]=1; log(Object.keys(o).join()); log(o['key']); var a=[10,20,30]; log(a['1']); log(a[{toString(){ return '2' }}]); log(a[[0]]); var m={}; m[[1,2]]=3; log(Object.keys(m).join('|')); m[null]=1; m[undefined]=2; m[1.5]=3; m[true]=4; log(Object.keys(m).join('|'))""" "key,1,20,30,10,1,2,1,2|null|undefined|1.5|true"
    c "plain-coercion" "boolean-contexts-do-not-call-valueof" """var n=0; var o={valueOf(){ n++; return 0 }, toString(){ n++; return '' }}; log(!!o); log(o?'t':'f'); log(o&&1); log(n); log(!!'0'); log(!!NaN); log(!![]); log([]==false); log(![]==false)""" "true,t,1,0,true,false,true,true,true"
    c "plain-coercion" "bitwise-and-unary-coercion" """var o={valueOf(){ return 6 }}; log(o&3); log(o|1); log(o^6); log(~o); log(o<<1); log(o>>1); log(o>>>1); log('8'>>1); log([4]|0); log(~~'3.7'); log(+[]); log(+{}); log(-'5'); log(+'')""" "2,7,0,-7,12,3,3,4,4,3,0,NaN,-5,0"
    // baseline: got 'ff,0,-111,9223362813482738954.))+(0(,1.00,0.0,0,0,9223362813482738954.))+(0(,0.3,p', expected 'ff,0.1,-111,1e+21,1.00,0.0,0,1e-7,123456789012345680000,0.30000000000000004,p'
    x "plain-coercion" "tostring-radix-and-number-methods" """log((255).toString(16)); log((0.5).toString(2)); log((-7).toString(2)); log((1e21).toString()); log((1.005).toFixed(2)); log((0).toFixed(1)); log(String(-0)); log(String(1e-7)); log(String(123456789012345680000)); log(String(0.1+0.2)); log((25).toString(36))""" "ff,0.1,-111,1e+21,1.00,0.0,0,1e-7,123456789012345680000,0.30000000000000004,p"

    // ---- plain-nullish (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-nullish" "computed-write-on-undefined-throws" """var u=undefined; var k='x'; try{ u[k]=1; log('no') }catch(e){ log(e instanceof TypeError) } try{ null[k]=1; log('no') }catch(e){ log(e instanceof TypeError) } try{ u[0]=1; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    c "plain-nullish" "computed-write-on-nullish-evaluation-order" """var o=[]; function key(){ o.push('k'); return 'p' } function val(){ o.push('v'); return 1 } var u=null; try{ u[key()]=val() }catch(e){ o.push('T:'+(e instanceof TypeError)) } log(o.join('|'))""" "k|v|T:true"
    // baseline: got 'true,true,no,no', expected 'true,true,true,true'
    x "plain-nullish" "compound-and-update-on-nullish-throw" """var u=undefined; var k='n'; try{ u[k]+=1; log('no') }catch(e){ log(e instanceof TypeError) } try{ u[k]++; log('no') }catch(e){ log(e instanceof TypeError) } try{ u.x=1; log('no') }catch(e){ log(e instanceof TypeError) } try{ delete u[k]; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true,true"
    // baseline: got 'true,true,true,no', expected 'true,true,true,true'
    x "plain-nullish" "computed-read-and-call-on-nullish-throw" """var u=undefined; var k='f'; try{ u[k]; log('no') }catch(e){ log(e instanceof TypeError) } try{ u[k](); log('no') }catch(e){ log(e instanceof TypeError) } var o={}; try{ o[k](); log('no') }catch(e){ log(e instanceof TypeError) } try{ o.a.b=1; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true,true"
    c "plain-nullish" "writes-on-primitives-are-ignored" """var s='abc'; var k='x'; s[k]=1; log(s[k]); var n=5; n[k]=2; log(n[k]); var b=true; b.y=3; log(b.y); s[0]='z'; log(s)""" "undefined,undefined,undefined,abc"
    c "plain-nullish" "optional-chaining-does-not-throw" """var u=undefined; var k='a'; log(u?.[k]); log(u?.a?.b); log(u?.[k]?.()); var o={a:null}; log(o.a?.[k]); log(o?.a?.b?.c)""" "undefined,undefined,undefined,undefined,undefined"
    c "plain-params" "destructured-catch-with-defaults-and-rest" """try{ throw {a:1} }catch({a,b=5,...r}){ log(a+':'+b+':'+Object.keys(r).length) } function f(){ try{ throw {v:'in'} }catch({v}){ return v } } log(f()); var v='outer'; try{ throw {v:'x'} }catch({v}){ } log(v)""" "1:5:0,in,outer"
    c "plain-params" "rest-and-default-parameter-combinations" """function f(a,b=a+1,...r){ return a+':'+b+':'+r.join('') } log(f(1)); log(f(1,5,6,7)); log(f(1,undefined,9)); var g=(a=1,{b}={b:2},[c]=[3])=>a+b+c; log(g()); log(g(4,{b:5},[6]))""" "1:2:,1:5:67,1:2:9,6,15"

    // ---- plain-array-symbol (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-array-symbol" "symbol-keyed-write-does-not-touch-elements" """var a=[1,2,3]; var s=Symbol('s'); a[s]='sym'; a[Symbol.toStringTag]='T'; log(a.join('|')); log(a[s]); log(a.length); log(Object.keys(a).join('|')); log(Object.getOwnPropertySymbols(a).length)""" "1|2|3,sym,3,0|1|2,2"
    c "plain-array-symbol" "own-iterator-assigned-on-array-instance" """var a=[1,2,3]; a[Symbol.iterator]=function*(){ yield 'x'; yield 'y' }; var o=[]; for(var v of a) o.push(v); log(o.join('+')); log([...a].join('+')); var [p,q,r]=a; log(p+':'+q+':'+r); log(a.join('+')); log(Array.from(a).join('+'))""" "x+y,x+y,x:y:undefined,1+2+3,x+y"
    c "plain-array-symbol" "own-iterator-defined-on-array-instance" """var a=[1,2,3]; Object.defineProperty(a,Symbol.iterator,{value:function*(){ yield 'x'; yield 'y' }}); var o=[]; for(var v of a) o.push(v); log(o.join('+')); log([...a].join('+')); log(a.join('+')); log(a.length); log(typeof a[Symbol.iterator])""" "x+y,x+y,1+2+3,3,function"
    c "plain-array-symbol" "array-expando-and-define-property" """var a=[1,2]; a.tag='t'; Object.defineProperty(a,'hidden',{value:5,enumerable:false}); Object.defineProperty(a,'vis',{value:6,enumerable:true}); log(a.tag+':'+a.hidden+':'+a.vis); log(Object.keys(a).join('|')); log(a.join('|')); log(a.length); log(JSON.stringify(a))""" "t:5:6,0|1|tag|vis,1|2,2,[1,2]"
    c "plain-array-symbol" "define-property-index-on-array" """var a=[1,2,3]; Object.defineProperty(a,1,{value:'B'}); Object.defineProperty(a,'0',{value:'A',writable:true,enumerable:true,configurable:true}); log(a.join('|')); log(a.length); Object.defineProperty(a,5,{value:'F',enumerable:true,writable:true,configurable:true}); log(a.length+':'+a[5])""" "A|B|3,3,6:F"
    c "plain-array-symbol" "string-index-write-is-ignored" """var s='abc'; s[0]='z'; s[5]='q'; var k=1; s[k]='y'; log(s); log(s.length); log(s[0]+s[1]); var n=5; n[0]=1; log(n); log(typeof n[0])""" "abc,3,ab,5,undefined"
    // baseline: got 'false,true,false,undefined,false,true,false,true', expected 'true,true,false,undefined,true,true,false,true'
    x "plain-array-symbol" "delete-and-in-with-symbol-keys" """var s=Symbol('s'); var o={[s]:1,a:2}; log(s in o); log(delete o[s]); log(s in o); log(o[s]); var a=[1]; a[s]=1; log(s in a); log(0 in a); log(1 in a); log('length' in a)""" "true,true,false,undefined,true,true,false,true"

    // ---- plain-reported (expectations from Node; added with the plain-JS baseline fixes) ----
    // baseline: got '', expected '2:a,qz'
    x "plain-reported" "arguments-in-async-arrow-is-enclosing" """function outer(){ var f=async()=>arguments.length+':'+arguments[0]; return f() } outer('a','b').then(function(v){ log(v) }); function o2(){ return (async(x)=>arguments[0]+x)('z') } o2('q').then(function(v){ log(v) })""" "2:a,qz"
    c "plain-reported" "arguments-in-sync-arrow-is-enclosing" """function outer(){ var f=()=>arguments.length+':'+arguments[1]; return f('x') } log(outer('a','b','c')); function o3(){ return [1,2].map(x=>x+arguments[0]).join() } log(o3(10))""" "3:b,11,12"
    c "plain-reported" "async-method-with-keyword-name" """var o={ async delete(){ return 'd' }, async get(){ return 'g' }, async set(v){ return 's'+v }, async new(){ return 'n' }, async static(){ return 'st' } }; Promise.all([o.delete(),o.get(),o.set(1),o.new(),o.static()]).then(function(r){ log(r.join('|')) })""" "d|g|s1|n|st"
    c "plain-reported" "keyword-named-methods-and-properties" """var o={ delete(){ return 'd' }, get(){ return 'g' }, set(v){ return 's' }, new:1, class:2, async:3, static(){ return 4 }, get get(){ return 5 } }; log(o.delete()+o.set()+o.new+o.class+o.async+o.static()+o.get)""" "ds12345"
    // baseline: error: Uncaught JavaScript exception in builtin-access len=518: 0x10DBB0 detail=value=Error: getter boom name=Error message=getter boom missingGlob...
    x "plain-reported" "then-getter-that-throws-rejects" """var t={ get then(){ throw new Error('getter boom') } }; Promise.resolve(t).then(function(){ log('resolved') }, function(e){ log('rejected:'+e.message) }); new Promise(function(res){ res(t) }).then(function(){ log('resolved2') }, function(e){ log('rejected2:'+e.message) })""" "rejected:getter boom,rejected2:getter boom"
    c "plain-reported" "then-getter-called-once-per-resolution" """var n=0; var t={ get then(){ n++; return function(res){ res('v'+n) } } }; Promise.resolve(t).then(function(v){ log(v+':'+n) })""" "v1:1"
    // baseline: got 'map:0', expected 'map:1'
    x "plain-reported" "array-from-closes-iterator-when-mapper-throws" """var closed=0; var it={ [Symbol.iterator](){ return { next(){ return {value:1,done:false} }, return(){ closed++; return {} } } } }; try{ Array.from(it,function(){ throw new Error('map') }) }catch(e){ log(e.message+':'+closed) }""" "map:1"
    // baseline: got 'no,3', expected 'true:1,3'
    x "plain-reported" "map-and-set-constructors-use-iteration-protocol" """var closed=0; var it={ [Symbol.iterator](){ var i=0; return { next(){ i++; return i>2?{done:true}:{value:i===1?[1,2]:'bad',done:false} }, return(){ closed++; return {} } } } }; try{ new Map(it); log('no') }catch(e){ log((e instanceof TypeError)+':'+closed) } var s=new Set({ [Symbol.iterator](){ var i=0; return { next(){ return i<3?{value:i++,done:false}:{done:true} } } } }); log(s.size)""" "true:1,3"
    // baseline: got 'created|default|body', expected 'default|created|body'
    x "plain-reported" "generator-parameter-defaults-run-at-call" """var order=[]; function d(){ order.push('default'); return 1 } function* g(a=d()){ order.push('body'); yield a } var it=g(); order.push('created'); it.next(); log(order.join('|'))""" "default|created|body"
    // baseline: got 'no,no,no', expected 'true,true,true'
    x "plain-reported" "for-of-over-null-and-undefined-throws" """try{ for(var x of null){} log('no') }catch(e){ log(e instanceof TypeError) } try{ for(var y of undefined){} log('no') }catch(e){ log(e instanceof TypeError) } try{ [...null]; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    // baseline: got 'no,true,no', expected 'true,true,true'
    x "plain-reported" "for-of-over-non-iterable-object-throws" """try{ for(var x of {length:2,0:'a',1:'b'}){} log('no') }catch(e){ log(e instanceof TypeError) } try{ for(var y of 5){} log('no') }catch(e){ log(e instanceof TypeError) } try{ var [a]={}; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    // baseline: got ',,,,undefined:undefined,undefined:undefined:undefined,undefined,undefined', expected '2,1,0,1,0:3,2:1:3,1,object'
    x "plain-reported" "function-length-with-defaults-and-rest" """function a(x,y){} function b(x,y=1,z){} function c(...r){} function d(x,...r){} log([a.length,b.length,c.length,d.length].join()); log((()=>1).length+':'+((p,q,r)=>1).length); class K{ constructor(a,b){} m(a){} static s(a,b,c){} } log(K.length+':'+K.prototype.m.length+':'+K.s.length); log((function(a,b){}).bind(null,1).length); log(typeof Object.getOwnPropertyDescriptor(a,'length'))""" "2,1,0,1,0:3,2:1:3,1,object"

    // ---- async functions ----
    c "async" "return-resolves" """async function f(){return 5} f().then(function(v){log('v'+v)})""" "v5"
    c "async" "throw-rejects" """async function f(){throw 'bad'} f().then(null,function(e){log('rej '+e)})""" "rej bad"
    c "async" "await-non-promise" """async function f(){var x=await 3; log('x='+x); return x+1} f().then(function(v){log(v)})""" "x=3,4"
    c "async" "await-resolved-promise" """async function f(){var x=await Promise.resolve('p'); log(x)} f()""" "p"
    c "async" "await-rejected-caught" """async function f(){try{await Promise.reject('no')}catch(e){log('caught '+e)}} f()""" "caught no"
    c "async" "sequential-awaits" """async function f(){var a=await 1; var b=await (a+1); var c=await (b+1); log(a+'+'+b+'+'+c)} f()""" "1+2+3"
    c "async" "await-in-finally" """async function f(){try{await 1; log('try')}finally{await 2; log('fin')} return 'r'} f().then(log)""" "try,fin,r"
    c "async" "await-in-catch" """async function f(){try{throw 'e'}catch(x){var y=await 'in-catch'; log(x+':'+y)}} f()""" "e:in-catch"
    c "async" "await-in-call-args" """function g(a,b,c){return a+'/'+b+'/'+c} async function f(){log(g('a', await 'B', 'c'))} f()""" "a/B/c"
    c "async" "await-in-binary-operands" """async function f(){var r=(await 1)+(await 2)*(await 3); log(r)} f()""" "7"
    c "async" "await-in-for-loop" """async function f(){var s=0; for(var i=0;i<3;i++){ s+=await i } log(s)} f()""" "3"
    c "async" "await-in-condition" """async function f(x){ if(await x){ log('yes') } else { log('no') } } f(0)""" "no"
    c "async" "await-thenable" """async function f(){var v=await {then(res){res('thenable')}}; log(v)} f()""" "thenable"
    c "async" "await-rejecting-thenable" """async function f(){try{ await {then(res,rej){rej('tr')}} }catch(e){log('caught '+e)}} f()""" "caught tr"
    c "async" "async-arrow-block" """var f=async (x)=>{ var y=await x; return y*2 }; f(4).then(log)""" "8"
    c "async" "async-arrow-expression" """var f=async x=>x+1; f(1).then(log)""" "2"
    c "async" "async-object-method" """var o={async m(x){ var y=await x; return this.k+y }, k:'K'}; o.m('v').then(log)""" "Kv"
    c "async" "async-class-method" """class A{ constructor(){this.n=1} async m(){ await 0; return this.n } } new A().m().then(log)""" "1"
    c "async" "this-preserved" """var o={n:'obj', f:async function(){ var before=this.n; await 1; return before+this.n }}; o.f().then(log)""" "objobj"
    c "async" "arguments-preserved" """async function f(a,b){ await 1; return a+b+arguments.length } f(1,2,3).then(log)""" "6"
    c "async" "params-and-locals-preserved" """async function f(a){ var x=a*2; var o={k:x}; await 1; x+=1; await 2; return [a,x,o.k].join('+') } f(5).then(log)""" "5+11+10"
    c "async" "closure-captures-across-await" """async function f(){ var fs=[]; for(var i=0;i<3;i++){ await 0; fs.push(function(){return i}) } log(fs.map(function(g){return g()}).join('+')) } f()""" "3+3+3"
    c "async" "return-await" """async function f(){ return await Promise.resolve('ra') } f().then(log)""" "ra"
    c "async" "nested-async-calls" """async function inner(){ await 1; return 'in' } async function outer(){ var v=await inner(); return v+'-out' } outer().then(log)""" "in-out"
    c "async" "await-promise-all" """async function f(){ var r=await Promise.all([1,Promise.resolve(2),(async function(){await 0;return 3})()]); log(r.join('+')) } f()""" "1+2+3"
    c "async" "rest-parameters" """async function f(...r){ await 1; return r.length } f(1,2,3).then(log)""" "3"
    c "async" "default-parameters" """async function f(a,b=a+1){ await 0; return a+b } f(1).then(log)""" "3"
    c "async" "await-in-template" """async function f(){ log(`v=${await 'T'}`) } f()""" "v=T"
    c "async" "return-in-try-await-in-finally" """async function f(){ try{ return 'tr' }finally{ await 1; log('fin') } } f().then(log)""" "fin,tr"
    c "async" "await-in-object-literal" """async function f(){ var o={a:await 1,b:await 2}; log(o.a+o.b) } f()""" "3"
    c "async" "for-of-with-await" """async function f(){ var s=[]; for(var v of [1,2,3]){ s.push(await v*2) } log(s.join('+')) } f()""" "2+4+6"
    c "async" "rejection-from-awaited-propagates" """async function f(){ await Promise.reject('boom'); log('unreachable') } f().catch(function(e){log('rej '+e)})""" "rej boom"
    c "async" "return-in-try-sync-finally" """async function f(){ try{ return 'tr' }finally{ log('fin') } } f().then(log)""" "fin,tr"
    c "async" "return-in-nested-block-sync-finally" """async function f(x){ try{ if(x){ return 'tr' } }finally{ log('fin') } return 'no' } f(1).then(log)""" "fin,tr"
    c "async" "catch-and-rethrow-after-await" """async function f(){ try{ await 1; throw 'a' }catch(e){ await 2; throw e+'b' } } f().catch(log)""" "ab"

    // ---- microtask ordering ----
    c "ordering" "two-async-interleave" """async function a(){ log('a1'); await 0; log('a2'); await 0; log('a3') } async function b(){ log('b1'); await 0; log('b2'); await 0; log('b3') } a(); b(); log('sync')""" "a1,b1,sync,a2,b2,a3,b3"
    c "ordering" "await-resolved-still-yields" """async function f(){ log('f1'); await Promise.resolve(); log('f2') } f(); log('after')""" "f1,after,f2"
    c "ordering" "await-vs-then-order" """async function f(){ await 0; log('await') } f(); Promise.resolve().then(function(){ log('then1') }).then(function(){log('then2')})""" "await,then1,then2"
    c "ordering" "await-promise-vs-reaction" """var p=Promise.resolve(); async function f(){ await p; log('A') } f(); p.then(function(){log('B')})""" "A,B"
    c "ordering" "async-return-promise-extra-ticks" """async function f(){ return Promise.resolve('x') } f().then(function(){log('f')}); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,2,f,3"
    c "ordering" "await-non-promise-one-tick" """async function f(){ await 1; log('f') } f(); Promise.resolve().then(function(){log('t')})""" "f,t"
    c "ordering" "sync-prefix-runs-eagerly" """async function f(){ log('s1'); await 0; log('s2') } log('before'); f(); log('after')""" "before,s1,after,s2"
    c "ordering" "rejected-async-vs-then" """async function f(){ throw 'x' } f().catch(function(e){log('c')}); Promise.resolve().then(function(){log('t')})""" "c,t"
    c "ordering" "await-thenable-takes-extra-tick" """async function f(){ await {then(r){r(1)}}; log('thenable') } f(); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,thenable,2,3"
    c "ordering" "three-asyncs-round-robin" """async function w(n){ for(var i=0;i<2;i++){ log(n+i); await 0 } } w('a'); w('b'); w('c')""" "a0,b0,c0,a1,b1,c1"

    // ---- shadowed / interfered globals ----
    c "shadowed" "local-Promise-binding" """function main(){ var Promise={}; async function f(){ var x=await 5; log('x='+x); return x } f().then(function(v){log('then '+v)}) } main()""" "x=5,then 5"
    c "shadowed" "global-Promise-replaced-after-define" """async function f(){ await 1; log('a'); return 'ret' } var Orig=Promise; globalThis.Promise=function(){ log('FAKE') }; var p=f(); globalThis.Promise=Orig; p.then(log)""" "a,ret"
    c "shadowed" "Promise-resolve-patched" """var oldResolve=Promise.resolve; Promise.resolve=function(){ log('hijack'); return oldResolve.apply(this,arguments) }; async function f(){ await 1; log('ok') } f()""" "ok"
    c "shadowed" "Promise-prototype-then-patched" """var origThen=Promise.prototype.then; Promise.prototype.then=function(){ log('then-hijack'); return origThen.apply(this,arguments) }; async function f(){ await 1; log('ok') } f()""" "ok"
    c "shadowed" "generator-unaffected-by-array-iterator" """function* g(){ yield 1; yield 2 } var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('arr-iter'); return saved.call(this) }; log(all(g()))""" "1+2"
    c "shadowed" "yield-star-array-uses-patched-iterator" """var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('arr-iter'); var i=0, self=this; return {next(){return i<self.length?{value:self[i++]*10,done:false}:{value:undefined,done:true}}}}; function* g(){ yield* [1,2] } log(all(g()))""" "arr-iter,10+20"
    c "shadowed" "generator-next-patched-direct-call" """var GP=Object.getPrototypeOf(function*(){}).prototype; var orig=GP.next; GP.next=function(v){ log('patched'); return orig.call(this,v) }; function* g(){yield 1} var it=g(); it.next()""" "patched"
    c "shadowed" "for-of-uses-patched-next" """var GP=Object.getPrototypeOf(function*(){}).prototype; var orig=GP.next; GP.next=function(v){ log('patched'); return orig.call(this,v) }; function* g(){yield 1} for(var v of g()){ log('v'+v) }""" "patched,v1,patched"












    // ---- stage S4: await on activations (expectations from Node) ----
    c "mixed" "await-in-for-of-over-generator" """function* g(){ yield 1; yield 2; yield 3 } async function f(){ var s=[]; for(var v of g()){ s.push(await v*10) } return s.join('+') } f().then(log)""" "10+20+30"
    c "mixed" "for-of-generator-break-closes-after-await" """function* g(){ try{ yield 1; yield 2; yield 3 }finally{ log('closed') } } async function f(){ for(var v of g()){ await 0; if(v==2) break } log('done') } f()""" "closed,done"
    c "mixed" "generator-driven-inside-async" """function* gen(){ var x = yield 1; yield x*2 } async function f(){ var it=gen(); var a=it.next().value; var b=await Promise.resolve(5); var c=it.next(b).value; return a+':'+c } f().then(log); function* g2(){ yield* [1,2] } log(all(g2()))""" "1+2,1:10"
    c "mixed" "coroutine-runner-over-generator-of-promises" """function* tasks(){ var a = yield Promise.resolve(1); var b = yield new Promise(function(r){ r(a+1) }); return a+b } async function run(it){ var s=it.next(); while(!s.done){ s=it.next(await s.value) } return s.value } run(tasks()).then(log)""" "3"
    c "mixed" "yield-star-and-await-interleaved" """function* inner(){ yield 'i1'; yield 'i2' } function* outer(){ yield* inner(); yield 'o' } async function f(){ var o=[]; for(var v of outer()){ o.push(v); await null } return o.join('+') } f().then(log); log(all(outer()))""" "i1+i2+o,i1+i2+o"
    c "mixed" "async-function-inside-generator-body" """function* g(){ var f=async function(x){ await 0; return x*2 }; yield f(1); yield f(2) } var it=g(); Promise.all([it.next().value, it.next().value]).then(function(r){ log(r.join('+')) })""" "2+4"
    c "async" "nested-try-catch-finally-return-throw" """async function f(n){ try{ try{ await 0; if(n==1) return 'r1'; if(n==2) throw 't2'; await 0 }catch(e){ log('c '+e); await 0; if(n==2) return 'rc' }finally{ log('if'+n); await 0 } return 'tail' }finally{ log('of'+n) } } f(0).then(log).then(function(){ return f(1) }).then(log).then(function(){ return f(2) }).then(log)""" "if0,of0,tail,if1,of1,r1,c t2,if2,of2,rc"
    c "async" "throw-through-finally-with-await-rejects" """async function f(){ try{ try{ await 0; throw 'x' }finally{ await 0; log('fin1') } }finally{ log('fin2') } } f().catch(function(e){ log('rej '+e) })""" "fin1,fin2,rej x"
    c "async" "finally-return-overrides-throw-after-await" """async function f(){ try{ await 0; throw 'x' }finally{ await 0; return 'fr' } } f().then(log)""" "fr"
    c "async" "await-in-nested-finally-during-return" """async function f(){ try{ try{ return 'v' }finally{ await 0; log('f1') } }finally{ await 0; log('f2') } } f().then(log)""" "f1,f2,v"
    c "async" "finally-with-await-break-continue-in-loop" """async function f(){ var o=[]; for(var i=0;i<4;i++){ try{ if(i==1) continue; if(i==3) break; o.push('b'+await i) }finally{ o.push('f'+await i) } } log(o.join(',')) } f()""" "b0,f0,f1,b2,f2,f3"
    c "async" "let-loop-closures-across-await" """async function f(){ var fs=[]; for(let i=0;i<3;i++){ await 0; fs.push(function(){ return i }) } var gs=[]; for(const v of ['a','b']){ await 0; gs.push(()=>v) } log(fs.map(function(g){return g()}).join('+')+'|'+gs.map(g=>g()).join('+')) } f()""" "0+1+2|a+b"
    c "async" "deep-async-recursion" """async function d(n){ if(n==0) return 0; return 1 + await d(n-1) } d(100).then(log)""" "100"
    c "async" "many-locals-live-across-await" """async function f(){ var a=1,b=2,c=3,d=4,e=5,g=6,h=7,k=8,l=9,m=10,n=11,o=12,p='s',q=[1,2],r={z:3}; var x=await (a+b); a+=x; var y=await (c+d+e); q.push(y); r.z+=x; await 0; return [a,b,c,d,e,g,h,k,l,m,n,o,p,q.join('|'),r.z].join(',') } f().then(log)""" "4,2,3,4,5,6,7,8,9,10,11,12,s,1|2|12,6"
    c "async" "reentrant-call-from-own-continuation" """async function f(n){ await 0; if(n>0){ var inner=f(n-1); log('spawn'+n); await inner } log('end'+n); return n } f(2).then(function(v){ log('done'+v) })""" "spawn2,spawn1,end0,end1,end2,done2"
    c "async" "concurrent-activations-of-one-function" """async function f(id,p){ var x=id*10; var v=await p; return id+':'+x+':'+v } var r1,r2; var p1=new Promise(function(r){r1=r}), p2=new Promise(function(r){r2=r}); f(1,p1).then(log); f(2,p2).then(log); r2('second'); r1('first')""" "2:20:second,1:10:first"
    c "async" "unhandled-rejection-does-not-stop-others" """if(typeof process!=='undefined') process.on('unhandledRejection', function(){}); async function f(){ await 0; throw 'u' } f(); async function g(){ await 0; await 0; await 0; await 0; log('g still runs') } g()""" "g still runs"
    c "async" "late-catch-on-rejected-async" """async function f(){ await 0; throw 'u' } var p=f(); Promise.resolve().then(function(){}).then(function(){}).then(function(){}).then(function(){ p.catch(function(e){ log('late '+e) }) })""" "late u"
    c "async" "method-this-across-await" """class A{ constructor(){ this.n=1 } async inc(){ this.n+=await 1; await 0; return this.n } } var a=new A(); a.inc().then(function(v){ log(v); return a.inc() }).then(log); var o={k:'K', async m(){ var f=async()=>{ await 0; return this.k }; return (await f())+this.k }}; o.m().then(log)""" "2,KK,3"
    c "async" "static-async-method" """class A{ static async s(x){ return (await x)+'s' } } A.s('q').then(log)""" "qs"
    c "async" "async-arrow-lexical-this-nested" """function Outer(){ this.v='ov'; var self=this; this.run=async()=>{ await 0; var inner=async()=>{ await 0; return this.v }; return (await inner())+(self===this) } } new Outer().run().then(log)""" "ovtrue"
    c "async" "rest-and-default-params-across-await" """async function f(a, b=a+1, ...rest){ await 0; var s=a+b; for(var v of rest){ s+=await v } return s+':'+rest.length } f(1).then(log); f(1,2,3,4).then(log)""" "3:0,10:2"
    c "async" "arguments-in-nested-arrow-across-await" """async function f(){ await 0; var g=()=>arguments.length; await 0; return g()+':'+arguments[1] } f('a','b','c').then(log)""" "3:b"
    c "async" "throw-before-first-await-rejects-not-throws" """async function f(){ throw new Error('early') } try{ var p=f(); log('no-throw'); p.catch(function(e){ log('rej '+e.message) }) }catch(e){ log('threw') }""" "no-throw,rej early"
    c "async" "default-param-throw-rejects" """async function f(a=(function(){ throw 'dflt' })()){ return 1 } try{ f().catch(function(e){ log('rej '+e) }); log('sync-ok') }catch(e){ log('threw '+e) }""" "sync-ok,rej dflt"
    c "async" "sync-throw-inside-callers-try-stays-a-rejection" """async function inner(){ throw 'in' } async function outer(){ try{ await inner() }catch(e){ log('c '+e) } try{ inner().catch(function(e){ log('r '+e) }); log('no sync throw') }catch(e){ log('bad') } await 0; log('end') } outer()""" "c in,no sync throw,r in,end"
    c "async" "await-as-callee-and-arguments" """async function f(){ var r=(await function(x,y){return x+y})(await 3, await 4); log(r) } f()""" "7"
    c "async" "await-in-compound-and-computed-assignment" """async function f(){ var o={n:1}; o.n += await 5; var k=await 'z'; o[k]=(await 21)*2; log(o.n+':'+o.z) } f()""" "6:42"
    c "async" "await-in-switch-while-labeled" """async function f(){ var o=[]; outer: for(var i=0;i<3;i++){ var j=0; while(j<3){ switch(await j){ case 1: if(i==1) continue outer; o.push('one'+i); break; case 2: if(i==2) break outer; default: o.push('d'+i+j) } j++ } } log(o.join(',')) } f()""" "d00,one0,d02,d10,d20,one2"
    c "async" "result-is-intrinsic-promise" """async function f(){ return 1 } var p=f(); log(p instanceof Promise); log(Object.getPrototypeOf(p)===Promise.prototype); log(typeof p.then)""" "true,true,function"
    c "async" "return-pending-promise-adopts" """var res; var inner=new Promise(function(r){res=r}); async function f(){ return inner } f().then(log); Promise.resolve().then(function(){ res('late') })""" "late"
    c "async" "return-thenable-adopts" """async function f(){ return { then(r){ log('then-called'); r('tv') } } } f().then(log); log('sync')""" "sync,then-called,tv"
    c "async" "thenable-getter-read-once" """var n=0; var t={ get then(){ n++; return function(r){ r('g') } } }; async function f(){ var v=await t; log(v+n) } f()""" "g1"
    c "async" "thenable-first-settle-wins" """async function f(){ var v=await { then(res,rej){ res('one'); res('two'); rej('three') } }; log(v) } f()""" "one"
    c "async" "thenable-then-throws" """async function f(){ try{ await { then(){ throw 'tt' } } }catch(e){ log('caught '+e) } var v=await { then(r){ r('ok'); throw 'ignored' } }; log(v) } f()""" "caught tt,ok"
    c "async" "thenable-resolving-with-thenable" """async function f(){ var v=await { then(r){ r({ then(r2){ r2('nested') } }) } }; log(v) } f()""" "nested"
    c "async" "await-function-with-then-property" """function t(){} t.then=function(r){ r('fn-thenable') }; async function f(){ log(await t) } f()""" "fn-thenable"
    c "async" "await-object-with-non-callable-then" """async function f(){ var o={then:5}; var v=await o; log(v===o) } f()""" "true"
    c "async-gc" "gc-pressure-between-suspend-and-resume" """var pending=[]; var out=[]; async function f(id){ var keep={id:id}, arr=[]; for(var i=0;i<4;i++){ arr.push({i:i}); var got=await new Promise(function(r){ pending.push(function(){ r({tag:i}) }) }); arr.push(got) } return keep.id+':'+arr.length+':'+arr[7].tag } f(1).then(function(v){out.push(v)}); f(2).then(function(v){out.push(v)}); function pump(n){ if(n==0){ log(out.join(',')); return } gc(); var junk=[]; for(var j=0;j<3000;j++) junk.push({j:j,s:'x'+j}); var p=pending; pending=[]; for(var k=0;k<p.length;k++) p[k](); gc(); Promise.resolve().then(function(){}).then(function(){}).then(function(){ pump(n-1) }) } pump(6)""" "1:8:3,2:8:3"
    c "async-gc" "collect-with-operands-on-eval-stack-across-await" """function mk(i){ return {n:i} } function sum(a,b,c){ return a.n+b.n+c.n } async function f(){ var t=0; for(var i=0;i<4;i++){ t+=sum(mk(i), await mk(100), (gc(), mk(i*2))) } return t } f().then(log); gc()""" "418"
    c "async-gc" "fifty-suspended-async-functions" """var rs=[]; var res=[]; async function f(id){ var o={id:id}; var s=0; for(var round=0;round<3;round++){ s+=await new Promise(function(r){ rs.push(r) }) } return o.id+':'+s } for(var i=0;i<50;i++) f(i).then(function(v){ res.push(v) }); function later(fn){ var p=Promise.resolve(); for(var t=0;t<6;t++) p=p.then(function(){}); p.then(fn) } function round(n){ gc(); var junk=[]; for(var j=0;j<2000;j++) junk.push({j:j}); var cur=rs; rs=[]; for(var k=0;k<cur.length;k++) cur[k](n*k); gc(); later(function(){ if(n<3) round(n+1); else { var o=[]; for(var q=0;q<res.length;q+=7) o.push(res[q]); log(res.length+'|'+o.join(',')) } }) } round(1)""" "50|0:0,7:42,14:84,21:126,28:168,35:210,42:252,49:294"
    c "async-gc" "only-the-reaction-keeps-the-frame-alive" """var go; (function(){ async function f(){ var big=[]; for(var i=0;i<100;i++) big.push('s'+i); await new Promise(function(r){ go=r }); log(big.length+':'+big[99]) } f() })(); gc(); var junk=[]; for(var j=0;j<5000;j++) junk.push({j:j}); gc(); go(); gc()""" "100:s99"
    c "async-gc" "catch-after-callee-collects-then-await" """function boom(o){ gc(); var j=[]; for(var i=0;i<500;i++) j.push({i:i}); gc(); throw 'boom'+o.v } async function f(){ var o={v:1}; var a=['a']; for(var i=0;i<3;i++){ try{ boom(o) }catch(e){ a.push(e); o.v++; await a.length; gc() } } return a.join('+')+':'+o.v } f().then(log)""" "a+boom1+boom2+boom3:4"
    c "ordering" "await-vs-then-chain-mixed" """async function a(){ log('a0'); await null; log('a1'); await new Promise(function(r){ r() }); log('a2'); return 'ar' } a().then(function(){ log('a-then') }); Promise.resolve().then(function(){log('p1')}).then(function(){log('p2')}).then(function(){log('p3')}).then(function(){log('p4')})""" "a0,a1,p1,a2,p2,a-then,p3,p4"
    c "ordering" "then-returning-promise-vs-awaits" """Promise.resolve().then(function(){ return Promise.resolve('x') }).then(function(){ log('chained') }); async function f(){ await 0; log('f1'); await 0; log('f2'); await 0; log('f3'); await 0; log('f4') } f()""" "f1,f2,f3,chained,f4"
    c "ordering" "executor-resolve-with-promise-vs-awaits" """new Promise(function(r){ r(Promise.resolve()) }).then(function(){ log('np') }); async function f(){ await 0; log('f1'); await 0; log('f2'); await 0; log('f3') } f()""" "f1,f2,np,f3"
    c "ordering" "async-return-rejected-promise-extra-ticks" """async function f(){ return Promise.reject('rr') } f().catch(function(e){ log('c '+e) }); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')}).then(function(){log('4')})""" "1,2,c rr,3,4"
    c "ordering" "return-await-saves-ticks" """async function f(){ return await Promise.resolve('x') } f().then(function(){log('f')}); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,f,2,3"
    c "ordering" "nested-async-call-chain-order" """async function inner(){ log('i1'); await 0; log('i2') } async function outer(){ log('o1'); await inner(); log('o2') } outer().then(function(){ log('done') }); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')}).then(function(){log('4')})""" "o1,i1,i2,1,o2,2,done,3,4"
    c "ordering" "await-pending-promise-resolved-later" """var res; var p=new Promise(function(r){ res=r }); async function f(){ log('w'); var v=await p; log('got '+v) } f(); p.then(function(){ log('then-after') }); Promise.resolve().then(function(){ log('t1'); res('v') }).then(function(){ log('t2') })""" "w,t1,got v,then-after,t2"
    c "ordering" "queueMicrotask-vs-await" """async function f(){ await 0; log('a1'); await 0; log('a2') } queueMicrotask(function(){ log('q1'); queueMicrotask(function(){ log('q2') }) }); f(); queueMicrotask(function(){ log('q3') })""" "q1,a1,q3,q2,a2"
    c "shadowed" "Promise-constructor-property-patched-await" """var p=Promise.resolve('v'); p.constructor=function(){}; async function f(){ log(await p) } f(); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,2,v,3"
    c "shadowed" "local-Promise-shadow-with-thenable" """function main(){ var Promise=null; async function f(){ var x=await {then(r){ r(5) }}; return x } var p=f(); log(typeof p.then); p.then(function(v){ log('then '+v) }) } main()""" "function,then 5"
    c "shadowed" "global-Promise-deleted-during-run" """async function f(){ await 1; log('a'); await 2; return 'ret' } var Orig=Promise; var p=f(); delete globalThis.Promise; p.then(function(v){ log(v); globalThis.Promise=Orig })""" "a,ret"
    c "async" "runtime-typeerror-rejects-before-and-after-await" """async function g(){ var u; return u.x } async function f(){ await 0; var u=null; return u.x } g().catch(function(e){ log('g '+(e instanceof TypeError)) }); f().catch(function(e){ log('f '+(e instanceof TypeError)) }); async function h(){ await 0; return missingName } h().catch(function(e){ log('h '+(e instanceof ReferenceError)) })""" "g true,f true,h true"
    c "async" "class-method-async-arrow-this" """class A{ constructor(){ this.v=7 } m(){ var f=async()=>{ await 0; return this.v }; return f() } async n(){ var xs=[1,2]; var out=[]; for(var x of xs){ out.push(await (async()=>this.v+x)()) } return out.join('+') } } var a=new A(); a.m().then(log); a.n().then(log)""" "7,8+9"
    c "async" "async-arrow-rest-and-default-params" """var f=async (a,b=2,...r)=>{ await 0; return a+b+r.length }; f(1).then(log); f(1,5,9,9).then(log)""" "3,8"
    c "async" "async-callbacks-in-array-map" """Promise.all([1,2,3].map(async function(x,i){ await i; return x*2 })).then(function(r){ log(r.join('+')) })""" "2+4+6"
    c "async" "inner-async-closure-shares-outer-locals" """async function outer(){ var n=0; async function inc(){ await 0; n++; return n } await inc(); await inc(); var p=inc(); n+=10; log(await p); log(n) } outer()""" "13,13"
    c "async" "call-apply-bind-this-across-await" """async function f(x){ await 0; return this.t+x } f.call({t:'a'},1).then(log); f.apply({t:'b'},[2]).then(log); f.bind({t:'c'})(3).then(log)""" "a1,b2,c3"
    c "async" "sloppy-and-strict-this-across-await" """async function f(){ await 0; return this===globalThis } f().then(log); async function g(){ 'use strict'; await 0; return this===undefined } g().then(log)""" "true,true"
    c "async" "for-of-array-mutated-across-await" """async function f(){ var a=[1,2]; var o=[]; for(var v of a){ o.push(v); if(v==1) a.push(3); await 0 } log(o.join('+')) } f()""" "1+2+3"
    c "async" "for-in-with-await" """async function f(){ var o=[]; for(var k in {a:1,b:2,c:3}){ o.push(k+await k.length) } log(o.join('+')) } f()""" "a1+b1+c1"
    c "async" "many-sequential-awaits" """async function f(){ var s=0; for(var i=0;i<120;i++){ s+=await i } log(s) } f()""" "7140"
    c "async" "await-in-try-inside-while-with-continue" """async function f(){ var i=0, o=[]; while(i<5){ i++; try{ if(i%2) throw 'odd'+i; o.push(await i) }catch(e){ o.push(await e); continue }finally{ o.push('f') } o.push('t') } log(o.join(',')) } f()""" "odd1,f,2,f,t,odd3,f,4,f,t,odd5,f"
    c "async" "async-getter-and-computed-method" """var key='dyn'; var o={ v:3, async [key](){ await 0; return this.v }, get p(){ return (async()=>{ await 0; return this.v*2 })() } }; o.dyn().then(log); o.p.then(log)""" "3,6"
    c "async" "await-in-conditional-and-logical" """async function f(a){ var x = a ? await 'yes' : await 'no'; var y = (await 0) || (await 'or'); var z = (await 1) && (await 'and'); var w = (await null) ?? (await 'nc'); return [x,y,z,w].join(',') } f(1).then(log); f(0).then(log)""" "yes,or,and,nc,no,or,and,nc"
    c "async" "then-callbacks-and-awaits-share-one-queue" """var o=[]; async function a(){ o.push('a1'); await 0; o.push('a2'); await 0; o.push('a3') } var p=Promise.resolve(); p.then(function(){ o.push('t1') }); a(); p.then(function(){ o.push('t2') }).then(function(){ o.push('t3') }).then(function(){ o.push('t4'); log(o.join(',')) })""" "a1,t1,a2,t2,a3,t3,t4"
    c "ordering" "promise-all-of-async-results-order" """async function w(n,t){ for(var i=0;i<t;i++) await 0; log('w'+n); return n } Promise.all([w(1,3),w(2,1),w(3,2)]).then(function(r){ log(r.join('+')) })""" "w2,w3,w1,1+2+3"
    c "ordering" "race-between-async-functions" """async function w(n,t){ for(var i=0;i<t;i++) await 0; return n } Promise.race([w('slow',3),w('fast',1)]).then(log)""" "fast"
    c "mixed" "generator-yielding-async-results-consumed-with-await" """async function sq(x){ await 0; return x*x } function* g(){ for(var i=1;i<=3;i++) yield sq(i) } async function f(){ var o=[]; for(var p of g()) o.push(await p); log(o.join('+')) } f()""" "1+4+9"
    c "mixed" "generator-return-injected-while-async-awaits" """function* g(){ try{ yield 1; yield 2 }finally{ log('gen-fin') } } async function f(){ var it=g(); log(it.next().value); await 0; var r=it.return('R'); log(r.value+':'+r.done); await 0; log(it.next().done) } f()""" "1,gen-fin,R:true,true"
    c "async-gc" "deep-recursion-with-gc-at-the-bottom" """async function d(n){ var keep={n:n}; if(n==0){ gc(); var j=[]; for(var i=0;i<2000;i++) j.push({i:i}); gc(); return 0 } var r=await d(n-1); return r+keep.n } d(60).then(log)""" "1830"
    c "async-gc" "this-receiver-moves-while-suspended" """function mk(){ return { n:1, async bump(){ var before=this.n; await new Promise(function(r){ go.push(r) }); this.n=before+1; gc(); return this.n+':'+(this===held[0]) } } } var go=[], held=[mk()]; var p=held[0].bump(); gc(); var junk=[]; for(var j=0;j<3000;j++) junk.push({j:j}); gc(); go[0](); p.then(function(v){ log(v+':'+held[0].n) })""" "2:true:2"
    // ---- end of stage S4 cases ----

    // ---- async generators and for await ----
    x "async-gen" "basic-next" """async function* g(){ yield 1; yield 2 } var it=g(); it.next().then(function(r){ log(r.value+':'+r.done) })""" "1:false"
    x "async-gen" "for-await-async-generator" """async function* g(){ yield 'a'; await 0; yield 'b' } (async function(){ var o=[]; for await (var x of g()) o.push(x); log(o.join('+')) })()""" "a+b"
    x "async-gen" "for-await-array-of-promises" """(async function(){ var o=[]; for await (var x of [Promise.resolve(1),2,Promise.resolve(3)]) o.push(x); log(o.join('+')) })()""" "1+2+3"
    x "async-gen" "ag-return-value" """async function* g(){ yield 1; return 'R' } var it=g(); it.next().then(function(){ return it.next() }).then(function(r){ log(r.value+':'+r.done) })""" "R:true"
    x "async-gen" "await-then-yield" """async function* g(){ var x=await Promise.resolve(7); yield x*2 } g().next().then(function(r){log(r.value)})""" "14"
    x "async-gen" "for-await-break-closes" """async function* g(){ try{ yield 1; yield 2 }finally{ log('closed') } } (async function(){ for await (var x of g()){ log(x); break } log('end') })()""" "1,closed,end"
    x "async-gen" "ag-object-method" """var o={async *g(){ yield 1 }}; o.g().next().then(function(r){log(r.value)})""" "1"
    x "async-gen" "yield-star-async" """async function* i(){yield 1;yield 2} async function* o(){ yield* i(); yield 3 } (async function(){ var a=[]; for await(var x of o()) a.push(x); log(a.join('+'))})()""" "1+2+3"

    // ---- engine-correctness regressions (expectations from Node) ----
    // A value a QuoteLang runtime read from a runtime-context slot into a local (the
    // iteration protocol's done sentinel) has to stay a GC root across next().
    c "gc-roots" "spread-gc-inside-next" """function* g(){ yield 1; gc(); yield 2; gc() } log([...g()].join('+'))""" "1+2"
    c "gc-roots" "destructure-rest-gc-inside-next" """function* g(){ yield 1; gc(); yield 2; gc() } var [a,...r]=g(); log(a+'|'+r.join('+'))""" "1|2"
    c "gc-roots" "array-from-gc-inside-next" """function* g(){ yield 1; gc(); yield 2; gc() } log(Array.from(g(),function(v){ gc(); return v*10 }).join('+'))""" "10+20"
    // An exception leaving a function called through the protected-call trampoline
    // (a promise reaction, an executor) unwinds to the trampoline; nothing after the
    // throw runs, in the thrower or in its callers.
    c "protected-call" "throw-does-not-resume-thrower" """Promise.resolve().then(function(){ log('a'); throw 'x'; log('after-throw') }).catch(function(e){ log('rej '+e) })""" "a,rej x"
    c "protected-call" "throw-in-nested-callee" """function a(){ log('a'); throw 'x'; log('after-throw') } Promise.resolve().then(function(){ a(); log('after-call') }).then(function(){ log('fulfilled') }, function(e){ log('rej '+e) })""" "a,rej x"
    c "protected-call" "finally-runs-then-unwinds" """function a(){ try{ throw 'x' }finally{ log('fin') } log('after-try') } Promise.resolve().then(function(){ a(); log('after-call') }).catch(function(e){ log('rej '+e) })""" "fin,rej x"
    c "protected-call" "executor-throw" """new Promise(function(res,rej){ log('e'); throw 'x'; log('after-throw') }).catch(function(e){ log('rej '+e) })""" "e,rej x"
    c "protected-call" "generator-throws-in-reaction" """function* g(){ yield 1; throw 'boom' } Promise.resolve().then(function(){ var it=g(); it.next(); it.next(); log('after') }).catch(function(e){ log('rej '+e); })""" "rej boom"
    c "protected-call" "gc-then-throw-in-reaction" """function a(o){ gc(); throw o.m; } var k={m:'x'}; Promise.resolve().then(function(){ var keep={v:'kept'}; try{ a(k) }catch(e){ gc(); log(e+':'+keep.v) } a(k); log('after-call') }).catch(function(e){ gc(); log('rej '+e+':'+k.m) })""" "x:kept,rej x:x"

    // ---- argument rooting (the callee owns rooting of what it was passed; expectations from Node) ----
    // The baseline call words and the array-literal word bump-allocate inline. With
    // no room left in the nursery they used to pass `undefined` for the argument
    // array (the callee ran with no arguments) or produce `undefined` for the
    // literal, instead of collecting.
    c "gc-stress" "call-arguments-when-nursery-is-full" """function f(a,b){ return a+b } var bad=0; for(var k=0;k<2000;k++){ if(f(k,1)!==k+1) bad++ } log(bad)""" "0"
    c "gc-stress" "method-arguments-and-array-literals-when-nursery-is-full" """function mk(i){ return {v:i} } var o={m:function(a,b,c){ return arguments.length }}; var bad=0; for(var k=0;k<600;k++){ var lit=[mk(1),mk(2),mk(3)]; if(!lit||lit.length!==3||lit[2].v!==3) bad++; if(o.m(lit,k,k)!==3) bad++ } log(bad)""" "0"
    // What the caller pushed - `this`, the arguments - is not a GC root of the
    // caller. A callee that reads it after a collection must have made it a root of
    // its own frame; two collections with allocation in between reuse the old address.
    c "gc-roots" "this-across-two-collections" """function fill(n){ var a=[]; for(var i=0;i<n;i++) a[i]={i:i}; return a } var o={v:41}; o.m=function(){ gc(); fill(50); gc(); fill(50); return this.v+1 }; log(o.m())""" "42"
    c "gc-roots" "constructor-this-across-two-collections" """function fill(n){ var a=[]; for(var i=0;i<n;i++) a[i]={i:i}; return a } function K(){ gc(); fill(50); gc(); fill(50); this.z=7 } log(new K().z)""" "7"
    c "gc-roots" "rest-index-read-across-two-collections" """function fill(n){ var a=[]; for(var i=0;i<n;i++) a[i]={i:i}; return a } function fr(x,...r){ gc(); fill(50); gc(); fill(50); return r[0].n+r[1].n+r.length+r[2] } log(fr(1,{n:'a'},{n:'b'}))""" "ab2undefined"
    // A raw integer captured by a runtime closure sat in a traced environment slot:
    // element index 32 of Promise.all looked like the heap reference 32 and was
    // rewritten by the collection (the element landed at index 2320).
    c "gc-roots" "promise-all-forty-pending-with-gc" """var rs=[]; var ps=[]; for(var i=0;i<40;i++) ps.push(new Promise(function(r){ rs.push(r) })); Promise.all(ps).then(function(v){ log('len='+v.length+' v32='+v[32]+' v39='+v[39]) }); gc(); for(var k=0;k<40;k++) rs[k](k)""" "len=40 v32=32 v39=39"
    c "gc-roots" "promise-all-settled-forty-pending-with-gc" """var rs=[]; var ps=[]; for(var i=0;i<40;i++) ps.push(new Promise(function(r){ rs.push(r) })); Promise.allSettled(ps).then(function(v){ log('len='+v.length+' v32='+v[32].value+' '+v[39].status) }); gc(); for(var k=0;k<40;k++) rs[k](k)""" "len=40 v32=32 fulfilled"

    // ---- found by JS_GC_STRESS (a collection every 4 KB, from-space poisoned; expectations from Node) ----
    // An array larger than the interval: every push reaches a collecting `allocPtr()` in
    // method_arr_push with the array's address in a local, and after the relocating
    // Arr.create the code set the allocation pointer to "the end of the new array",
    // which a collection had moved into the middle of the copied objects.
    c "gc-stress" "array-push-past-the-stress-interval" """var a=[]; for(var i=0;i<9000;i++) a.push(i); log(a.length+':'+a[0]+':'+a[8999])""" "9000:0:8999"
    // A raw 32-bit integer (the array length) was a GC root of method_arr_push because
    // it came from a W32 load; a length that equalled an object's heap offset was
    // "forwarded" and the copy loop ran off the heap.
    c "gc-stress" "push-fresh-objects-onto-a-global-array" """var junk=[]; for(var i=0;i<3000;i=i+1){ junk.push({v:i}) } var bad=0; for(var k=0;k<junk.length;k++){ if(junk[k].v!==k) bad++ } log(junk.length+':'+bad)""" "3000:0"
    c "gc-stress" "map-with-string-keys-then-pushes" """var m=new Map(); for(var i=0;i<40;i=i+1){ m.set('s'+i,i) } gc(); var junk=[]; for(var i=0;i<4096;i=i+1) junk.push({v:i}); log(junk.length+':'+m.get('s39')+':'+m.size)""" "4096:39:40"
    // The string literal ")" was held as a raw address across the to_string and
    // concat calls and turned into a reference only afterwards.
    c "gc-stress" "symbol-tostring-literal-across-a-call" """var s=[]; for(var i=0;i<600;i++){ s.push(Symbol('d'+i).toString()) } var bad=0; for(var k=0;k<600;k++){ if(s[k]!=='Symbol(d'+k+')') bad++ } log(s[0]+s[599]+':'+bad)""" "Symbol(d0)Symbol(d599):0"
    // The generic computed get / set / delete words called obj_get_by_val / obj_set_by_val
    // with no root frame.
    c "gc-stress" "computed-keys-get-set-delete" """var o={}; var keys=[]; for(var i=0;i<600;i++){ var k='k'+i; o[k]={i:i}; keys.push(k) } var bad=0; for(var j=0;j<600;j++){ if(o[keys[j]].i!==j) bad++ } for(var d=0;d<600;d+=2){ delete o[keys[d]] } var left=0; for(var n in o) left++; log(bad+':'+left)""" "0:300"
    // `**`, `>>>`, unary minus, `%` and number constants allocate heap numbers; their
    // builtin words ran with no root frame while earlier elements of the array literal
    // sat on the eval stack.
    c "gc-stress" "operators-with-values-on-the-eval-stack" """var bad=0; for(var i=0;i<3000;i++){ var t=[{v:i}, 2**0.5, (i*1.5)>>>0, -i*1.5, 1.25, i%3.5]; if(t[0].v!==i||t.length!==6||t[4]!==1.25) bad++ } log(bad)""" "0"
    c "gc-stress" "string-index-concat-split-on-the-eval-stack" """var bad=0; var acc=[]; for(var i=0;i<2000;i++){ var s='abc'+i; var t=[{v:i}, s[1], s.concat('x', i), s.split('b')]; if(t[0].v!==i||t[1]!=='b'||t[2]!=='abc'+i+'x'+i||t[3].length!==2) bad++; acc.push(t[3]) } log(bad+':'+acc.length+':'+acc[1999][1])""" "0:2000:c1999"

    // ---- shadowed intrinsics: language constructs must not be observable through, or
    // breakable by, page-visible bindings (a local `var Object`, a patched
    // `Object.defineProperty`, `Function.prototype.call`, `Reflect.apply`, ...). Every
    // case restores what it patches. Expectations from Node. ----
    // BEGIN shadowed-intrinsics (generated: scratchpad/desugar/gen.py)
    c "shadowed-intrinsics" "class-members-local-object-null" """(function(){ var Object=null; class A{ m(){return 1} static s(){return 2} get g(){return 3} set g(v){this._g=v} } var a=new A(); a.g=9; log(a.m()+':'+A.s()+':'+a.g+':'+a._g) })()""" "1:2:3:9"
    c "shadowed-intrinsics" "class-members-defineproperty-throws" """var d=Object.defineProperty, n=0; Object.defineProperty=function(){ n++; throw new Error('patched') }; var out; try{ class A{ m(){return 1} get g(){return 2} static s(){return 3} static get sg(){return 4} ['k'+1](){return 5} } var a=new A(); out=a.m()+':'+a.g+':'+A.s()+':'+A.sg+':'+a.k1() }catch(e){ out='threw '+e.message } finally{ Object.defineProperty=d } log(out+':'+n)""" "1:2:3:4:5:0"
    c "shadowed-intrinsics" "class-members-object-parameter" """function mk(Object){ class A{ m(){return 'm'} static s(){return 's'} } return A } var A=mk(42); log(new A().m()+A.s())""" "ms"
    c "shadowed-intrinsics" "class-members-descriptor-pollution" """Object.prototype.get=function(){return 'polluted'}; Object.prototype.value='pv'; var out; try{ class A{ m(){return 1} get g(){return 2} } var a=new A(); out=a.m()+':'+a.g }catch(e){ out='threw '+(e instanceof TypeError) } finally{ delete Object.prototype.get; delete Object.prototype.value } log(out)""" "1:2"
    c "shadowed-intrinsics" "class-method-attributes-and-names" """class A{ m(){} static s(){} get g(){return 1} } var dm=Object.getOwnPropertyDescriptor(A.prototype,'m'), dg=Object.getOwnPropertyDescriptor(A.prototype,'g'); log([dm.writable,dm.enumerable,dm.configurable,dg.enumerable,dg.configurable,typeof dg.set].join('|')); log(A.prototype.m.name+':'+A.s.name+':'+dg.get.name); log(Object.keys(A.prototype).length+':'+Object.keys(A).length)""" "true|false|true|false|true|undefined,m:s:get g,0:0"
    c "shadowed-intrinsics" "class-extends-setprototypeof-patched" """var s=Object.setPrototypeOf, n=0; Object.setPrototypeOf=function(o){ n++; return o }; var out; try{ class A{ m(){return 'a'} static s(){return 'sa'} } class B extends A{} var b=new B(); out=(b instanceof A)+':'+b.m()+':'+B.s()+':'+(Object.getPrototypeOf(B)===A) }catch(e){ out='threw '+e.message } finally{ Object.setPrototypeOf=s } log(out+':'+n)""" "true:a:sa:true:0"
    c "shadowed-intrinsics" "class-extends-local-object" """(function(Object){ class A{ m(){return 'a'} } class B extends A{ n(){return 'b'} } var b=new B(); log(b.m()+b.n()+(b instanceof A)) })(undefined)""" "abtrue"
    c "shadowed-intrinsics" "super-call-function-call-patched" """var c=Function.prototype.call, n=0; Function.prototype.call=function(){ n++; return undefined }; var out; try{ class A{ constructor(x){ this.x=x } } class B extends A{ constructor(x){ super(x); this.y=1 } } var b=new B(7); out=b.x+':'+b.y }catch(e){ out='threw '+e.message } finally{ Function.prototype.call=c } log(out+':'+n)""" "7:1:0"
    c "shadowed-intrinsics" "super-call-parent-has-static-call" """class A{ constructor(x){ this.x=x } static call(){ return 'static-call' } static apply(){ return 'static-apply' } } class B extends A{ constructor(x){ super(x) } } class C extends A{ constructor(){ super(...arguments) } } log(new B(3).x+':'+new C(4).x)""" "3:4"
    c "shadowed-intrinsics" "super-method-function-call-patched" """var c=Function.prototype.call, n=0; Function.prototype.call=function(){ n++; return 'patched' }; var out; try{ class A{ m(a){ return 'A.m('+a+','+this.k+')' } static s(a){ return 'A.s('+a+')' } } class B extends A{ constructor(){ super(); this.k='k' } m(a){ return 'B>'+super.m(a) } static s(a){ return 'B>'+super.s(a) } } out=new B().m(1)+':'+B.s(2) }catch(e){ out='threw '+e.message } finally{ Function.prototype.call=c } log(out+':'+n)""" "B>A.m(1,k):B>A.s(2):0"
    c "shadowed-intrinsics" "super-spread-apply-and-concat-patched" """var ap=Function.prototype.apply, cc=Array.prototype.concat, n=0; Function.prototype.apply=function(){ n++; return 'patched' }; Array.prototype.concat=function(){ n++; return ['patched'] }; var out; try{ class A{ constructor(a,b,c){ this.s=a+b+c } m(a,b,c){ return 'm'+a+b+c+this.s } } class B extends A{ constructor(...r){ super('p',...r) } m(...r){ return super.m('q',...r) } } var b=new B('x','y'); out=b.s+':'+b.m('u','v') }catch(e){ out='threw '+e.message } finally{ Function.prototype.apply=ap; Array.prototype.concat=cc } log(out+':'+n)""" "pxy:mquvpxy:0"
    c "shadowed-intrinsics" "implicit-derived-constructor-forwards-all-arguments" """class A{ constructor(){ this.n=arguments.length; this.last=arguments[arguments.length-1] } } class B extends A{} class C extends B{} var b=new B(1,2,3,4,5,6,7,8,9,10), c=new C(), d=new C(1,2,3,4,5,6,7,8,9,10,11); log(b.n+':'+b.last+':'+c.n+':'+d.n+':'+d.last)""" "10:10:0:11:11"
    c "shadowed-intrinsics" "class-heritage-evaluated-once" """var n=0; function P(){ this.p=1 } P.prototype.m=function(){ return 'pm' }; function mk(){ n++; return P } class B extends mk(){ constructor(){ super() } m(){ return super.m() } } var b=new B(); b.m(); new B().m(); log(n+':'+b.p+':'+b.m())""" "1:1:pm"
    c "shadowed-intrinsics" "class-heritage-rebound-after-definition" """var A=class{ constructor(){ this.who='A' } m(){ return 'Am' } }; class B extends A{ constructor(){ super() } m(){ return super.m() } } A=class{ constructor(){ this.who='other' } m(){ return 'otherm' } }; var b=new B(); log(b.who+':'+b.m())""" "A:Am"
    c "shadowed-intrinsics" "class-constructor-without-new-throws" """class A{ constructor(){ this.x=1 } } try{ A(); log('no throw') }catch(e){ log(e instanceof TypeError) } try{ A.call({}); log('no throw') }catch(e){ log(e instanceof TypeError) }""" "true,true"
    c "shadowed-intrinsics" "derived-constructor-without-super-throws" """class A{} class B extends A{ constructor(){ } } try{ new B(); log('no throw') }catch(e){ log(e instanceof ReferenceError) }""" "true"
    c "shadowed-intrinsics" "class-extends-non-constructor-throws" """try{ class B extends 5{} log('no throw') }catch(e){ log(e instanceof TypeError) } try{ var u; class C extends u{} log('no throw') }catch(e){ log(e instanceof TypeError) } class D extends null{} log(Object.getPrototypeOf(D.prototype)===null)""" "true,true,true"
    c "shadowed-intrinsics" "call-spread-reflect-parameter" """function f(a,b,c){ return a+b+c } (function(Reflect){ log(f(...[1,2,3])) })(null)""" "6"
    c "shadowed-intrinsics" "call-spread-reflect-apply-patched" """function f(a,b,c){ return a+'-'+b+'-'+c+'-'+(this===undefined||this===globalThis) } var o={k:'K', m:function(a,b){ return this.k+a+b }}; var a=Reflect.apply, n=0; Reflect.apply=function(){ n++; return 'patched' }; var out; try{ var key='m'; out=f(...[1,2,3])+':'+o.m(...['x','y'])+':'+o[key]('p',...['q']) }catch(e){ out='threw '+e.message } finally{ Reflect.apply=a } log(out+':'+n)""" "1-2-3-true:Kxy:Kpq:0"
    c "shadowed-intrinsics" "call-spread-reflect-replaced" """var R=Reflect; var out; try{ Reflect={}; out=Math.max(...[3,9,4])+':'+[1].concat(...[[2],[3]]).join('') }catch(e){ out='threw '+(e instanceof TypeError) } finally{ Reflect=R } log(out)""" "9:123"
    c "shadowed-intrinsics" "new-spread-reflect-construct-patched" """function P(a,b){ this.s=a+b } var c=Reflect.construct, n=0; Reflect.construct=function(){ n++; return {s:'patched'} }; var out; try{ var p=new P(...[1,2]); out=p.s+':'+(p instanceof P) }catch(e){ out='threw '+e.message } finally{ Reflect.construct=c } log(out+':'+n)""" "3:true:0"
    c "shadowed-intrinsics" "array-spread-with-patched-push-and-concat" """var p=Array.prototype.push, cc=Array.prototype.concat, n=0; Array.prototype.push=function(){ n++; return 0 }; Array.prototype.concat=function(){ n++; return [] }; var out; try{ var a=[1,2], b=[3]; var r=[0,...a,9,...b,7]; out=r.length+':'+r[0]+r[1]+r[2]+r[3]+r[4]+r[5] }catch(e){ out='threw '+e.message } finally{ Array.prototype.push=p; Array.prototype.concat=cc } log(out+':'+n)""" "6:012937:0"
    c "shadowed-intrinsics" "array-rest-slice-patched" """var s=Array.prototype.slice, n=0; Array.prototype.slice=function(){ n++; return ['patched'] }; var out; try{ var [a,...r]=[1,2,3]; var x,y; [x,...y]=[4,5,6]; function f([p,...q]){ return p+':'+q.join('') } out=a+':'+r.join('')+':'+x+':'+y.join('')+':'+f([7,8,9]) }catch(e){ out='threw '+e.message } finally{ Array.prototype.slice=s } log(out+':'+n)""" "1:23:4:56:7:89:0"
    c "shadowed-intrinsics" "array-rest-of-string-and-own-slice" """var [a,...r]='xyz'; var src=[1,2,3]; src.slice=function(){ return 'own' }; var [b,...t]=src; log(a+':'+Array.isArray(r)+':'+r.join('|')+':'+b+':'+Array.isArray(t)+':'+t.join('|'))""" "x:true:y|z:1:true:2|3"
    c "shadowed-intrinsics" "object-spread-object-assign-null" """var as=Object.assign; var out; try{ Object.assign=null; var o={a:1}; var r={...o, x:1, ...{y:2}}; out=JSON.stringify(r) }catch(e){ out='threw '+(e instanceof TypeError) } finally{ Object.assign=as } log(out)""" """{"a":1,"x":1,"y":2}"""
    c "shadowed-intrinsics" "object-spread-local-object" """function f(Object){ var o={a:1,b:2}; return {z:0, ...o, b:3} } log(JSON.stringify(f(function(){})))""" """{"z":0,"a":1,"b":3}"""
    x "shadowed-intrinsics" "object-spread-defines-not-sets" """var hit=0; Object.defineProperty(Object.prototype,'zz',{ set:function(v){ hit++ }, get:function(){ return 'proto' }, configurable:true }); var out; try{ var r={...{zz:1}}; out=r.zz+':'+Object.prototype.hasOwnProperty.call(r,'zz') } finally{ delete Object.prototype.zz } log(out+':'+hit)""" "1:true:0"
    c "shadowed-intrinsics" "object-rest-object-assign-patched" """var as=Object.assign, n=0; Object.assign=function(){ n++; return {patched:1} }; var out; try{ var {a,...rest}={a:1,b:2,c:3}; var p,q; ({p,...q}={p:1,r:2}); function f({k,...others}){ return k+JSON.stringify(others) } out=a+JSON.stringify(rest)+p+JSON.stringify(q)+f({k:5,l:6}) }catch(e){ out='threw '+e.message } finally{ Object.assign=as } log(out+':'+n)""" """1{"b":2,"c":3}1{"r":2}5{"l":6}:0"""
    c "shadowed-intrinsics" "object-rest-local-object" """(function(){ var Object={ assign:function(){ return 'mine' } }; var {a,...rest}={a:1,b:2}; log(a+':'+JSON.stringify(rest)) })()""" """1:{"b":2}"""
    c "shadowed-intrinsics" "object-literal-accessors-defineproperty-patched" """var d=Object.defineProperty, n=0; Object.defineProperty=function(){ n++; throw new Error('patched') }; var out; try{ var o={ _v:1, get v(){ return this._v }, set v(x){ this._v=x*2 }, w:3 }; o.v=5; out=o.v+':'+o.w+':'+Object.keys(o).join('') }catch(e){ out='threw '+e.message } finally{ Object.defineProperty=d } log(out+':'+n)""" "10:3:_vvw:0"
    c "shadowed-intrinsics" "object-literal-accessors-local-object" """(function(Object){ var o={ get a(){ return 'ga' }, b:1, ...{c:2} }; log(o.a+o.b+o.c) })(null)""" "ga12"
    c "shadowed-intrinsics" "object-literal-computed-members-after-spread" """var as=Object.assign; var out; try{ Object.assign=function(){ throw new Error('patched') }; var k='ck', s=Symbol('s'); var o={ a:1, ...{b:2}, [k]:3, [s]:4, [k+'m'](){ return 5 } }; out=o.a+':'+o.b+':'+o.ck+':'+o[s]+':'+o.ckm() }catch(e){ out='threw '+e.message } finally{ Object.assign=as } log(out)""" "1:2:3:4:5"
    c "shadowed-intrinsics" "tagged-template-object-assign-patched" """var as=Object.assign, n=0; Object.assign=function(){ n++; return ['patched'] }; var out; try{ function tag(s,a,b){ return s.join('|')+'/'+s.raw.join('|')+'/'+a+b+'/'+Array.isArray(s) } out=tag`x${1}\x41${2}z`+':'+tag`solo` }catch(e){ out='threw '+e.message } finally{ Object.assign=as } log(out+':'+n)""" """x|A|z/x|\x41|z/12/true:solo/solo/undefinedundefined/true:0"""
    c "shadowed-intrinsics" "tagged-template-local-object" """(function(Object){ function tag(s){ return s[0]+s.raw[0]+s.length } log(tag`a\x42`) })(0)""" """aBa\x421"""
    c "shadowed-intrinsics" "globalthis-as-parameter-and-local" """(function(globalThis){ log(typeof globalThis+':'+globalThis) })(5); function f(){ var globalThis={x:'local'}; return globalThis.x } log(f()); log(typeof globalThis+':'+(globalThis.Array===Array))""" "number:5,local,object:true"
    c "shadowed-intrinsics" "globalthis-let-shadow-in-block" """{ let globalThis='blk'; log(globalThis) } var g=function(){ const globalThis=7; return ()=>globalThis }; log(g()()); log(globalThis===this)""" "blk,7,true"
    c "shadowed-intrinsics" "regexp-local-function-named-regexp" """(function(){ function RegExp(p,f){ return 'mine:'+p+':'+f } log(RegExp('x')); log(RegExp('a','g')); var r=new RegExp('q'); log(typeof r) })()""" "mine:x:undefined,mine:a:g,object"
    c "shadowed-intrinsics" "regexp-global-replaced-literal-still-works" """var R=RegExp, n=0; var out; try{ RegExp=function(p){ n++; return { test:function(){ return 'patched' } } }; out=/a+/.test('caat')+':'+'x1y22'.replace(/\d+/g,'#')+':'+RegExp('a').test('a')+':'+(new RegExp('b','g')).test('b') } finally{ RegExp=R } log(out+':'+n)""" "true:x#y#:patched:patched:2"
    c "shadowed-intrinsics" "regexp-literal-uses-intrinsic-prototype" """var R=RegExp; var out; try{ RegExp=null; var re=/ab/i; out=re.test('xAB')+':'+(re instanceof R)+':'+re.source+':'+re.flags } finally{ RegExp=R } log(out)""" "true:true:ab:i"
    c "shadowed-intrinsics" "optional-call-function-call-patched" """var c=Function.prototype.call, n=0; Function.prototype.call=function(){ n++; return 'patched' }; var out; try{ var o={ k:4, m:function(a){ return this.k+a } }; var key='m'; out=o?.m(1)+':'+o.m?.(2)+':'+o?.[key](3)+':'+o[key]?.(4) }catch(e){ out='threw '+e.message } finally{ Function.prototype.call=c } log(out+':'+n)""" "5:6:7:8:0"
    c "shadowed-intrinsics" "optional-call-callee-with-own-call-property" """var f=function(a){ return 'real'+a+(this===o) }; f.call=function(){ return 'own-call' }; var o={ f:f }; log(o.f?.(1)+':'+o?.f(2)); var u; log(u?.f(1)+':'+o.nope?.(1))""" "real1true:real2true,undefined:undefined"
    x "shadowed-intrinsics" "new-target-with-patched-constructor-property" """function F(){ this.t=(new.target===F) } F.prototype.constructor=Object; var o=new F(); function G(){ return new.target===undefined } log(o.t+':'+G())""" "true:true"
    c "shadowed-intrinsics" "for-of-and-spread-with-symbol-replaced" """var S=Symbol; var out=[]; try{ Symbol={}; for(var v of [1,2]) out.push(v); out.push([...'ab'].length); var [p,q]=new Set([7,8]); out.push(p+q) } finally{ Symbol=S } log(out.join(':'))""" "1:2:2:15"
    c "shadowed-intrinsics" "template-typeof-instanceof-with-shadowed-globals" """(function(String,Symbol,Object,Array,Number,Math){ function C(){} var c=new C(); var o={ toString:function(){ return 'ts' } }; log(`a${1}b${o}`+':'+typeof c+':'+(c instanceof C)+':'+(2**3)+':'+(('x' in {x:1}))) })(null,null,null,null,null,null)""" "a1bts:object:true:8:true"
    c "shadowed-intrinsics" "for-in-and-destructuring-defaults-with-patched-object-keys" """(function(){ var k=Object.keys, n=0; Object.keys=function(){ n++; return ['patched'] }; var out; try{ var ks=[]; for(var key in {a:1,b:2}) ks.push(key); var {x=5,y:{z=6}={}}={}; var [m=7]=[]; var q=null; q??=8; out=ks.join('')+':'+x+z+m+q }catch(e){ out='threw '+e.message } finally{ Object.keys=k } log(out+':'+n) })()""" "ab:5678:0"
    c "shadowed-intrinsics" "async-function-with-promise-shadowed-locally" """(function(Promise){ async function f(){ return 1 } var p=f(); log(typeof p.then); p.then(function(v){ log('v'+v) }) })(null)""" "function,v1"
    c "shadowed-intrinsics" "generator-and-yield-star-with-symbol-shadowed" """(function(Symbol,Array){ function* inner(){ yield 1; yield 2 } function* g(){ yield* inner(); yield* [3] } log(all(g())) })(null,null)""" "1+2+3"
    c "shadowed-intrinsics" "user-names-that-look-like-compiler-temporaries" """function f(){ var destructTmp1='user', optChainTmp1='user2', implicitParam0='user3'; var [a,[b]]=[1,[2]]; var o={m:function(){return 'm'}}; var r=o?.m(); return destructTmp1+':'+optChainTmp1+':'+implicitParam0+':'+a+b+r } log(f())""" "user:user2:user3:12m"
    c "shadowed-intrinsics" "class-fields-and-private-with-shadowed-object" """(function(Object){ class A{ x=1; #p=2; static sf=3; getP(){ return this.#p } } var a=new A(); log(a.x+':'+a.getP()+':'+A.sf) })(null)""" "1:2:3"
    c "shadowed-intrinsics" "spread-arguments-containing-yield" """function f(a,b,c){ return a+b+c } function* g(){ var r=f(...[yield 1, yield 2], 3); yield r; var o={...{a:yield 'o'}, b:1}; yield o.a+o.b; var arr=[...[yield 'q'], 5]; yield arr.join('') } var it=g(); it.next(); it.next(10); log(it.next(20).value); log(it.next().value); log(it.next('A').value); log(it.next().value); log(it.next('Z').value)""" "33,o,A1,q,Z5"
    // END shadowed-intrinsics
    // The two xfails above: object spread copies with the code behind Object.assign
    // ([[Set]], so an accessor on Object.prototype intercepts the copy; the spec says
    // CreateDataProperty), and `new.target` is still desugared to `this.constructor`
    // (the engine has no new.target).

    // ---- real-site-regressions: reduced from pages that crashed or failed to parse, and
    // the accessor / array representation limits found with them. Expected values from Node.
    // react.dev (Google Tag Manager): any fn.toString() was a SIGSEGV (tests/repro/react-dev).
    c "real-site-regressions" "function-tostring-has-a-receiver" """function Cc(a){return a.toString().indexOf("`")===-1} var f=function(a){return a(1)}; log(typeof f.toString()); log(Cc(f)); log(String(f)===f.toString()); log((f+'')===f.toString()); log(Function.prototype.toString.call(f)===f.toString()); log(f.toString().indexOf('function')===0); var o={toString:Function.prototype.toString}; log(typeof Function.prototype.toString)""" "string,true,true,true,true,true,function"
    // react.dev (core-js polyfills): `1..toString` was a lexer error.
    c "real-site-regressions" "number-literal-followed-by-member-dot" """log(1..toString()); log(1.5.toFixed(1)); log(1.+2); log(0..toString()+10.5e1); log(.5+1.); log([1.,2.].join()); log(5..constructor===Number); log(1.e2+1)""" "1,1.5,3,0105,1.5,1,2,true,101"
    // react.dev (webpack runtime): a destructuring pattern as the first declarator of a classic for.
    c "real-site-regressions" "classic-for-destructuring-first-declarator" """var e=[[[1,2],3,4]]; for(var[a,o,n]=e[0],i=!0,f=0;f<a.length;f++) log(a[f]+':'+o+':'+n+':'+i); for(let {x,y}={x:1,y:2},k=0;k<2;k++) log(x+y+k); for(const [p,q]=[5,6];;){ log(p+q); break } for(var [u]=[9];u<11;u++) log(u); for(const [r,t] of [[5,6]]) log(r*t); for(var {z} of [{z:'of'}]) log(z)""" "1:3:4:true,2:3:4:true,3,4,11,9,10,30,of"
    // react.dev (core-js): Object.prototype.propertyIsEnumerable / isPrototypeOf were missing.
    c "real-site-regressions" "object-prototype-propertyisenumerable-and-isprototypeof" """var l={}.propertyIsEnumerable; log(l.call({1:2},1)); log(l.call([1],'length')); log({a:1}.propertyIsEnumerable('a')); log({}.propertyIsEnumerable('toString')); var h={}; Object.defineProperty(h,'x',{value:1,enumerable:false}); log(h.propertyIsEnumerable('x')); function A(){} var a=new A(); log(A.prototype.isPrototypeOf(a)); log(Object.prototype.isPrototypeOf(a)); log(Array.prototype.isPrototypeOf(a)); log(Object.prototype.isPrototypeOf(1)); log(Function.prototype.isPrototypeOf(A)); var k=[]; for(var q in {x:1}) k.push(q); log(k.join()); log(Object.keys(Object.prototype).length)""" "true,false,true,false,false,true,true,false,false,true,x,0"
    // Same-named accessors on many objects: every definition used to walk one global chain
    // (quadratic; 4e4 definitions took seconds). Each object keeps its own pair.
    c "real-site-regressions" "same-named-accessor-on-many-objects" """var N=20000, objs=[]; for(var i=0;i<N;i++){ (function(i){ var o={}; Object.defineProperty(o,'v',{get:function(){return this._v+i}, set:function(x){this._v=x*2}, configurable:true}); objs.push(o) })(i) } var s=0; for(var i=0;i<N;i++){ objs[i].v=1; s+=objs[i].v } log(s); log(objs[7].v+':'+objs[19999].v+':'+Object.keys(objs[3]).join()); Object.defineProperty(objs[5],'v',{get:function(){return 'g2'}, set:function(x){this.w='s2'+x}, configurable:true}); objs[5].v=4; log(objs[5].v+objs[5].w+':'+objs[6].v)""" "200030000,9:20001:_v,g2s24:8"
    c "real-site-regressions" "class-expression-accessors-evaluated-many-times" """var last, first; for(var i=0;i<3000;i++){ last=class { m1(){return 1} m2(){return 2} get a(){return this._a} set a(x){this._a=x+i} get b(){return this._b} set b(x){this._b=x*2} }; if(i===0) first=last } var p=new first(), q=new last(); p.a=1; p.b=2; q.a=10; q.b=20; log(p.a+':'+p.b+':'+q.a+':'+q.b+':'+q.m2()+':'+(first.prototype!==last.prototype))""" "3001:4:3010:40:2:true"
    // More setters than one object's hidden storage holds (16), a getter-only accessor, an
    // accessor redefined as data, and accessors on a function and through a prototype.
    c "real-site-regressions" "many-accessors-on-one-object" """var o={}, n=40; for(var i=0;i<n;i++){ (function(i){ Object.defineProperty(o,'p'+i,{get:function(){return this['_'+i]}, set:function(x){this['_'+i]=x+i}, configurable:true, enumerable:true}) })(i) } for(var i=0;i<n;i++) o['p'+i]=100; var s=0; for(var i=0;i<n;i++) s+=o['p'+i]; log(s); Object.defineProperty(o,'ro',{get:function(){return 'r'}, configurable:true}); o.ro='x'; log(o.ro); Object.defineProperty(o,'p3',{value:'data',writable:true,configurable:true}); o.p3='d2'; log(o.p3+':'+o._3); function F(){} Object.defineProperty(F,'acc',{get:function(){return F._x}, set:function(v){F._x=v+'!'}}); F.acc='f'; log(F.acc); var child=Object.create(o); child.p39=1; log(child.p39+':'+child.hasOwnProperty('_39')+':'+o.p39)""" "4780,r,d2:103,f!,40:true:139"
    // Arrays across the small/large layout boundary (65,535 elements). `length = n` used to
    // write 16 bits of n and allocate nothing; shrinking then growing re-exposed old elements.
    // concat over the same boundary is in the case since arr_set keeps a relocated array in the
    // small layout (tests/repro/array-concat-large-under-gc-stress.js).
    c "real-site-regressions" "array-layout-boundary-65535" """function edge(n){ var r=[]; var a=new Array(n); r.push(a.length); a[n-1]='z'; a[0]='a'; r.push(a[n-1]+a[0]+(a[n-2]===undefined)); a.push('p'); a.push('q'); r.push(a.length+':'+a[n]+a[n+1]); var c=a.concat(['x','y']); r.push(c.length+':'+c[n+2]+c[n+3]+c[n-1]); var s=a.slice(n-2); r.push(s.length+':'+s.join('|')); r.push(a.slice(-3,-1).join('|')); var t=[], k=0; for(var v of a){ if(k>=n-1) t.push(v); k++ } r.push(k+':'+t.join('')); a.length=n-1; r.push(a.length+':'+(a[n-1]===undefined)+':'+a[0]); a.length=n+5; r.push(a.length+':'+(a[n+4]===undefined)+':'+(a[n-1]===undefined)); var f=new Array(n+1).fill(7); r.push(f.length+':'+f[n]+f[0]); var b=[]; b.length=n+3; r.push(b.length+':'+(b[n+2]===undefined)); b[n+2]=1; r.push(b.length+':'+b[n+2]); var d=[]; d[n]=5; r.push(d.length+':'+d[n]+':'+(d[n-1]===undefined)); r.push(a.indexOf('a')+':'+a.pop()+':'+a.length); return r.join(' ') } log(edge(65534)); log(edge(65535)); log(edge(65536))""" "65534 zatrue 65536:pq 65538:xyz 4:|z|p|q z|p 65536:zpq 65533:true:a 65539:true:true 65535:77 65537:true 65537:1 65535:5:true 0:undefined:65538,65535 zatrue 65537:pq 65539:xyz 4:|z|p|q z|p 65537:zpq 65534:true:a 65540:true:true 65536:77 65538:true 65538:1 65536:5:true 0:undefined:65539,65536 zatrue 65538:pq 65540:xyz 4:|z|p|q z|p 65538:zpq 65535:true:a 65541:true:true 65537:77 65539:true 65539:1 65537:5:true 0:undefined:65540"
    c "real-site-regressions" "array-push-across-layout-boundary" """var a=[]; for(var i=0;i<65530;i++) a.push(i); var out=[]; for(var i=65530;i<65545;i++){ a.push(i); out.push(a.length) } log(out.join(' ')); log(a[65534]+':'+a[65535]+':'+a[65544]+':'+a[0]); var s=0; for(var v of a) s+=v; log(s); var m=a.map(function(x){return x+1}); log(m.length+':'+m[65544]); log(a.slice(65533,65537).join('|'))""" "65531 65532 65533 65534 65535 65536 65537 65538 65539 65540 65541 65542 65543 65544 65545,65534:65535:65544:0,2148040740,65545:65545,65533|65534|65535|65536"
    c "real-site-regressions" "array-length-assignment" """var g=[1,2,3]; g.length=1; g.length=3; log(g.length+':'+(g[2]===undefined)+':'+g.join('|')); var b=[]; b.length=70000; log(b.length+':'+(b[69999]===undefined)); b[69999]='e'; b.length=5; b.length=70000; log((b[69999]===undefined)+':'+b.length); try{ b.length=-1; log('no') }catch(e){ log('threw') } log(b.length); var h=[1,2,3,4]; h.length=2; h.push(9); log(h.join()); h.length=0; log(h.length+':'+(h[0]===undefined)); var q=[1]; q.length=3; log(q.length+':'+q.hasOwnProperty(1)+':'+q.indexOf(undefined)+':'+Object.keys(q).join())""" "3:true:1||,70000:true,true:70000,threw,70000,1,2,9,0:true,3:false:-1:0"
    // END real-site-regressions
    // ---- found with the trap mode (JS_GC_POISON=2: the evacuated semispace is inaccessible) ----
    // A reference PARAMETER of a runtime builtin was a root only if the body passed it
    // to something that demanded one. objGetFunctionPrototype just dereferenced its
    // function (`obj + heapBase`), so a collection at its first allocation left it
    // reading the function's old copy and `F.prototype` came back a fresh object.
    c "gc-stress" "function-prototype-identity-across-collections" """function F(){} var p=F.prototype; var bad=0; var junk; for(var i=0;i<3000;i++){ junk={a:i,b:[i]}; if(F.prototype!==p) bad++ } log(bad+':'+(p.constructor===F))""" "0:true"
    c "gc-stress" "function-prototype-with-statics-across-collections" """(function(){ function F(){} F.x=1; var p=F.prototype; var s=0; for(var i=0;i<20000;i=i+1){ if(F.prototype===p) s=s+1 } log(s+':'+F.x) })()""" "20000:1"
    // obj_create stored its prototype parameter into the new object after the
    // allocation that could collect: the object got the prototype's old address.
    c "gc-stress" "object-create-prototype-across-collections" """var P={m:function(){ return 7 }}; var bad=0; for(var i=0;i<3000;i++){ var o=Object.create(P); if(o.m()!==7||Object.getPrototypeOf(o)!==P) bad++ } log(bad)""" "0"
    c "gc-stress" "nested-generators-under-stress" """function* chain(n){ if(n==0){ yield 'leaf'; return } var c=chain(n-1); var s=c.next(); yield n+':'+s.value } log(chain(40).next().value.length)""" "115"
    // The cases that failed at a collection every 4 KB, in the standing gate at that interval.
    c "gc-stress" "fifty-suspended-generators-under-stress" """function* g(id){ var o={id:id}; var s=0; while(true){ var x=yield o; if(x<0) return o.id+':'+s; s+=x } } var gens=[]; for(var i=0;i<50;i++){ var it=g(i); it.next(); gens.push(it) } for(var round=1;round<=3;round++){ var junk=[]; for(var j=0;j<500;j++) junk.push({j:j}); for(var i=0;i<gens.length;i++) gens[i].next(round*i) } var out=[]; for(var i=0;i<gens.length;i+=7) out.push(gens[i].next(-1).value); log(out.join(','))""" "0:0,7:42,14:84,21:126,28:168,35:210,42:252,49:294"
    c "gc-stress" "for-of-try-finally-break-return-under-stress" """function* g(){ try{ yield 1; yield 2 }finally{ log('closed') } } function f(mode){ try{ for(var v of g()){ if(mode=='b') break; if(mode=='r') return 'ret'; if(mode=='t') throw 'thr' } return 'normal' }finally{ log('fin '+mode) } } log(f('b')); log(f('r')); try{ f('t') }catch(e){ log(e) } log(f('n'))""" "closed,fin b,normal,closed,fin r,ret,closed,fin t,thr,closed,fin n,normal"
    c "gc-stress" "deep-async-recursion-under-stress" """async function d(n){ if(n==0) return 0; return 1 + await d(n-1) } d(100).then(log)""" "100"
    c "gc-stress" "many-locals-live-across-await-under-stress" """async function f(){ var a=1,b=2,c=3,d=4,e=5,g=6,h=7,k=8,l=9,m=10,n=11,o=12,p='s',q=[1,2],r={z:3}; var x=await (a+b); a+=x; var y=await (c+d+e); q.push(y); r.z+=x; await 0; return [a,b,c,d,e,g,h,k,l,m,n,o,p,q.join('|'),r.z].join(',') } f().then(log)""" "4,2,3,4,5,6,7,8,9,10,11,12,s,1|2|12,6"
    c "gc-stress" "reentrant-call-from-own-continuation-under-stress" """async function f(n){ await 0; if(n>0){ var inner=f(n-1); log('spawn'+n); await inner } log('end'+n); return n } f(2).then(function(v){ log('done'+v) })""" "spawn2,spawn1,end0,end1,end2,done2"
    c "gc-stress" "fifty-suspended-async-functions-under-stress" """var rs=[]; var res=[]; async function f(id){ var o={id:id}; var s=0; for(var round=0;round<3;round++){ s+=await new Promise(function(r){ rs.push(r) }) } return o.id+':'+s } for(var i=0;i<50;i++) f(i).then(function(v){ res.push(v) }); function later(fn){ var p=Promise.resolve(); for(var t=0;t<6;t++) p=p.then(function(){}); p.then(fn) } function round(n){ var junk=[]; for(var j=0;j<300;j++) junk.push({j:j}); var cur=rs; rs=[]; for(var k=0;k<cur.length;k++) cur[k](n*k); later(function(){ if(n<3) round(n+1); else { var o=[]; for(var q=0;q<res.length;q+=7) o.push(res[q]); log(res.length+'|'+o.join(',')) } }) } round(1)""" "50|0:0,7:42,14:84,21:126,28:168,35:210,42:252,49:294"
    // The optimizing tier's `catch` restored the registers it saved at the try's entry
    // as raw words, so a local that lived in a register came back with the address it
    // had before the callee collected; and the GC root-frame chain was left pointing
    // at the frames the throw had abandoned. (Passes on the baseline tier, whose
    // handler was fixed earlier; this is the HL-tier regression test.)
    c "gc-stress" "catch-uses-pre-try-locals-after-callee-collects" """function thrower(n){ var junk=[]; for(var i=0;i<n;i++) junk.push({i:i}); throw junk.length } function f(k){ var o={v:41+k}; var a=[k,k+1]; try{ thrower(150) }catch(e){ return o.v+a[1]+e } return -1 } var bad=0; for(var k=0;k<40;k++){ if(f(k)!==192+2*k) bad++ } log(bad)""" "0"
    // A runtime function that takes its arguments from the caller-pushed area
    // (JsArgs.at) reads the later ones after appending the earlier ones has
    // collected. The area is no frame's root table; the function publishes it in an
    // argument-area root frame (kind -2). With JS_GC_ARGS_AREA_FRAME=0 this reports 213.
    c "gc-stress" "varargs-builtin-reads-arguments-after-a-collection" """var bad=0; for(var i=0;i<600;i++){ var a=[0].concat([{v:i}],[{v:i+1}],[{v:i+2}],[{v:i+3}],[{v:i+4}],[{v:i+5}],[{v:i+6}],[{v:i+7}],[{v:i+8}],[{v:i+9}],[{v:i+10}],[{v:i+11}]); if(a.length!==13) bad++; for(var j=1;j<13;j++){ if(a[j].v!==i+j-1) bad++ } var b=Array.of({w:i},{w:i+1},{w:i+2},{w:i+3},{w:i+4},{w:i+5},{w:i+6},{w:i+7},{w:i+8},{w:i+9}); for(var j=0;j<10;j++){ if(b[j].w!==i+j) bad++ } } log(bad)""" "0"
    // The hand-assembled JS-call adapters (push with several arguments, Array.of,
    // Object.assign's fold, bind and the bound-call invoker, Object.fromEntries,
    // "return argument 0" builtins such as Object.freeze) kept `this`, their result
    // or their captures in registers and plain stack slots, and re-read later
    // arguments, across calls that collect. Found with tools/gc-trap.sh.
    c "gc-stress" "bind-push-assign-from-entries-across-collections" """var bad=0; function tgt(a,b,c,d,e,f){ return this.t+':'+a.v+':'+b.v+':'+c.v+':'+d.v+':'+(e?e.v:'-')+':'+(f?f.v:'-') } for(var i=0;i<120;i++){ var th={t:i}; var bf=tgt.bind(th,{v:i},{v:i+1},{v:i+2}); var r=bf({v:i+3},{v:i+4},{v:i+5}); if(r!==i+':'+i+':'+(i+1)+':'+(i+2)+':'+(i+3)+':'+(i+4)+':'+(i+5)) bad++; var bf2=bf.bind(null,{v:i+6}); if(bf2({v:i+7})!==i+':'+i+':'+(i+1)+':'+(i+2)+':'+(i+6)+':'+(i+7)+':-') bad++; var arr=[]; arr.push({x:i},{x:i+1},{x:i+2},{x:i+3},{x:i+4},{x:i+5},{x:i+6},{x:i+7}); for(var j=0;j<8;j++){ if(arr[j].x!==i+j) bad++ } var o=Object.fromEntries([['k'+i,{w:i}],['m'+i,{w:i+1}],['n'+i,{w:i+2}],['p'+i,{w:i+3}]]); if(o['k'+i].w!==i||o['m'+i].w!==i+1||o['n'+i].w!==i+2||o['p'+i].w!==i+3) bad++; var as=Object.assign({a0:i},{a1:{u:i}},{a2:{u:i+1}},{a3:{u:i+2}},{a4:{u:i+3}}); if(as.a0!==i||as.a1.u!==i||as.a4.u!==i+3) bad++; var fz=Object.freeze({z:{y:i}}); if(fz.z.y!==i) bad++; var t=Array.of({z:i},{z:i+1},{z:i+2}); if(t[2].z!==i+2||t[0].z!==i) bad++ } log(bad)""" "0"
    // `this` in a suspendable function is read from [rbp+16] like anywhere else (the
    // dedicated rooted temp is gone): across yields, awaits and collections.
    c "gc-stress" "this-in-generator-and-async-across-collections" """function churn(){ var j=[]; for(var i=0;i<200;i++) j.push({i:i}); return j.length } var o={k:7, g:function*(){ var s=this.k; churn(); var x=yield this.k+1; churn(); s+=this.k+x; yield s; return this===o }, a:async function(){ var s=this.k; churn(); await 0; churn(); s+=this.k; await null; return s+':'+(this===o) } }; var it=o.g(); var r1=it.next().value; var r2=it.next(5).value; var r3=it.next().value; log(r1+','+r2+','+r3); o.a().then(log)""" "8,19,true,14:true"
    // The script's completion value was held by managed code while the microtasks ran
    // (and collected), then stringified from its old address.
    c "gc-stress" "await-promise-all-under-stress" """async function f(){ var r=await Promise.all([1,Promise.resolve(2),(async function(){await 0;return 3})()]); var junk=[]; for(var j=0;j<300;j++) junk.push({j:j}); log(r.join('+')) } f()""" "1+2+3"
    // arr_set (an index write or a hole past the end) relocated a small-layout array into
    // twice its length; from 32,768 elements on that is a large-layout array, which the
    // relocation then filled through small-layout offsets: element 0 overwrote the capacity
    // field and the collector sized the array by a string reference ("live data does not
    // fit in a semispace" under the stress knob, shifted elements without it).
    c "gc-stress" "holey-array-concat-relocates-past-32768-elements" """var h=new Array(40000); h[39999]='z'; h[0]='a'; var c=h.concat(['x']); var holes=0; for(var i=0;i<c.length;i++){ if(c[i]===undefined) holes++ } log(c.length+':'+c[0]+c[39999]+c[40000]+':'+holes); var d=[]; for(var i=0;i<34000;i+=2){ d[i]=i } var bad=0; for(var i=0;i<34000;i+=2){ if(d[i]!==i||d[i+1]!==undefined) bad++ } log(d.length+':'+bad)""" "40001:azx:39998,33999:0"
    // The pre-built RangeError lives in a context slot the collector did not scan: after
    // the first collection `a.length = -1` threw whatever had been copied over it.
    c "gc-stress" "range-error-object-survives-collections" """var a=[1,2]; var junk=[]; for(var i=0;i<3000;i++) junk.push({i:i}); var r=[]; for(var k=0;k<3;k++){ try{ a.length=-1; r.push('no') }catch(e){ r.push((e instanceof RangeError)+':'+e.name) } for(var i=0;i<500;i++) junk.push([i]) } log(r.join()+':'+a.length)""" "true:RangeError,true:RangeError,true:RangeError:2"
    // A getter and a setter read out of a descriptor were parked in scratch root slots with
    // 64-bit stores; that was not counted as a use, so they were "raw integers", in no
    // stack map, and went stale at the next allocation of the definition - the property
    // slot then held whatever was copied over the old function. getOwnPropertyDescriptor
    // held the getter it had read in a join variable (no root) across the allocation of
    // the descriptor object.
    c "gc-stress" "accessor-pair-defined-and-described-across-collections" """var bad=0; for(var rep=0;rep<60;rep++){ var o={}; for(var i=0;i<24;i++){ var g=function(){return 7}; var s=function(x){ this._v=x }; Object.defineProperty(o,'p'+i,{get:g,set:s}); var d=Object.getOwnPropertyDescriptor(o,'p'+i); if(d.get!==g||d.set!==s) bad++; if(o['p'+i]!==7) bad++; o['p'+i]=i; if(o._v!==i) bad++ } } log(bad)""" "0"
    // An object's hidden storage (its setters) stopped at 16 slots; the rest went to a
    // process-wide table. 200 accessors on one object, 20 on each of 300 objects.
    c "real-site-regressions" "two-hundred-accessors-on-one-object" """var o={}, n=200; for(var i=0;i<n;i++){ (function(i){ Object.defineProperty(o,'p'+i,{get:function(){return this['_'+i]}, set:function(x){this['_'+i]=x+i}, configurable:true}) })(i) } for(var i=0;i<n;i++) o['p'+i]=1000; var s=0; for(var i=0;i<n;i++) s+=o['p'+i]; var objs=[]; for(var k=0;k<300;k++){ var q={}; for(var i=0;i<20;i++){ (function(i){ Object.defineProperty(q,'a'+i,{get:function(){return this.v+i}, set:function(x){this.v=x}}) })(i) } q.a19=k; objs.push(q) } var t=0; for(var k=0;k<300;k++) t+=objs[k].a3; log(s+':'+t)""" "219900:45750"
    // Optimizing tier: the result of an inline-cache property read was in no stack map,
    // and neither the IC miss path nor the slow path of `+` published the function's
    // roots - a global read before `t.length` / `'y'+i` kept its old address.
    c "gc-stress" "global-held-across-a-collecting-property-read" """var s='abc'; var n=0; for(var i=0;i<3000;i++){ var t=s+'x'+i; n+=t.length } log(n); var g={v:{k:7}}; var bad=0; for(var i=0;i<2000;i++){ var a=g.v; var l=('y'+i).length; if(a.k!==7||l<2) bad++ } log(bad)""" "22890,0"
    // Optimizing tier: the arithmetic slow path kept one operand in a plain push while a
    // valueOf / toString call converted the other (and collected).
    c "gc-stress" "operands-converted-by-valueof-that-collects" """function churn(){ var j=[]; for(var k=0;k<40;k++) j.push({k:k}); return j.length } var o={valueOf:function(){ churn(); return 5 }}; var p={valueOf:function(){ churn(); return 7 }}; var q={toString:function(){ churn(); return 'q' }}; var bad=0; for(var i=0;i<60;i++){ var x={v:i}; var s='s'+i; if(o+p!==12) bad++; if(o*p!==35) bad++; if(p-o!==2) bad++; if(s+q!=='s'+i+'q') bad++; if(q+s!=='qs'+i) bad++; if(o+s!=='5s'+i) bad++; if(x.v!==i) bad++ } log(bad)""" "0"
  ]

/// Expectations of the HL/CPS tier (`SUSPEND_TIER=hl`), kept apart from the case table: the
/// table's own marks (Xfail, Skip) describe the baseline tier and are
/// ignored in HL mode. A case this module says nothing about is expected to pass.
/// `HlXfail` cases run and must fail (an unexpected pass fails the gate). `HlSkip` cases
/// crash the process, hang, or are not deterministic on this tier and are never executed
/// by default (`SUSPEND_RUN_SKIPPED=1` runs them).
module HlTierExpectations =
    type HlStatus =
        | HlXfail of reason: string
        | HlSkip of reason: string

    /// Suspension is baseline-only by owner decision: the HL front-end refuses every
    /// generator and async function ("suspendable function on HL tier: unsupported").
    let unsupportedSuspension = "suspendable function on HL tier: unsupported (suspension is baseline-only)"

    /// Categories in which every case declares a suspendable function.
    let suspensionCategories =
        set [ "gen-basic"; "gen-state"; "sent-values"; "control-flow"; "try-gen"; "gen-gc"; "yield-star"
              "async"; "async-gc"; "async-gen"; "ordering"; "mixed" ]

    /// Cases outside those categories, by name.
    let table : (string * HlStatus) list =
      [
        yield! [ "function-length-property" ]
               |> List.map (fun name -> name, HlXfail "same gap as on baseline; observed: got 'undefined,undefined,undefined', expected '3,0,2'")
        yield! [ "object-rest-key-order"
                 "assignment-to-members-and-object-rest"
                 "delete-in-instanceof" ]
               |> List.map (fun name -> name, HlXfail "'delete obj.name' (also object rest patterns): builtin obj_delete_by_name has no implementation (observed: Invalid primop: LowBuiltin obj_delete_by_name with 2 args)")
        yield! [ "class-static-getter" ]
               |> List.map (fun name -> name, HlXfail "same gap as on baseline; observed: got 'function() { [native code] }', expected 'static'")
        yield! [ "undeclared-name-throws-reference-error" ]
               |> List.map (fun name -> name, HlXfail "reading an undeclared name yields undefined instead of throwing ReferenceError on the HL tier (observed: 'no')")
        yield! [ "rest-element-pattern-parameter" ]
               |> List.map (fun name -> name, HlXfail "same gap as on baseline; observed: error: Expected parameter name after ...")
        // A suspendable function in a category that is not uniformly suspending (44 + 8 gc-stress).
        yield! [ "this-in-generator-and-async-across-collections"
                 "nested-generators-under-stress"
                 "fifty-suspended-generators-under-stress"
                 "for-of-try-finally-break-return-under-stress"
                 "deep-async-recursion-under-stress"
                 "many-locals-live-across-await-under-stress"
                 "reentrant-call-from-own-continuation-under-stress"
                 "fifty-suspended-async-functions-under-stress"
                 "await-promise-all-under-stress"
                 "spread-long-generator"
                 "spread-generator-collecting-twice-per-step"
                 "for-of-generator"
                 "for-of-break-calls-return"
                 "spread"
                 "destructuring-closes"
                 "array-from"
                 "for-of-infinite-break"
                 "for-of-infinite-break-closes"
                 "destructure-infinite"
                 "for-of-return-closes"
                 "for-of-continue"
                 "for-of-is-lazy"
                 "for-of-throw-closes"
                 "map-from-generator"
                 "spread-call"
                 "for-of-return-closes-before-later-values"
                 "for-of-throw-closes-before-later-values"
                 "for-of-break-in-nested-try-finally"
                 "for-of-inside-try-finally-break-and-return"
                 "labeled-continue-closes-inner-only"
                 "labeled-break-closes-inner-then-outer"
                 "nested-return-closes-inner-then-outer"
                 "for-of-in-generator-suspends-mid-loop"
                 "nested-for-of-in-generator-across-suspends"
                 "for-of-destructuring-patterns"
                 "destructuring-assignment-parameters-nested"
                 "infinite-iterators-terminate"
                 "own-iterator-on-array-instance"
                 "local-Promise-binding"
                 "global-Promise-replaced-after-define"
                 "Promise-resolve-patched"
                 "Promise-prototype-then-patched"
                 "generator-unaffected-by-array-iterator"
                 "yield-star-array-uses-patched-iterator"
                 "generator-next-patched-direct-call"
                 "for-of-uses-patched-next"
                 "Promise-constructor-property-patched-await"
                 "local-Promise-shadow-with-thenable"
                 "global-Promise-deleted-during-run"
                 "spread-gc-inside-next"
                 "destructure-rest-gc-inside-next"
                 "array-from-gc-inside-next"
                 "generator-throws-in-reaction" ]
               |> List.map (fun name -> name, HlXfail unsupportedSuspension)
        yield! [ "large-arrays" ]
               |> List.map (fun name -> name, HlSkip "not deterministic on the HL tier: Array.prototype.push past 65535 elements intermittently throws a TypeError (fails alone, can pass inside a full run)")
        yield! [ "spread-nested-in-spread-under-gc"
                 "method-arguments-and-array-literals-when-nursery-is-full"
                 "arguments-object" ]
               |> List.map (fun name -> name, HlXfail "no 'arguments' object on the HL tier (observed: Variable 'arguments' used but not defined)")
        // Eight gc-stress cases that were expected failures here ("not root-caused") pass
        // since the result of an inline-cache property read is a GC root and the IC miss
        // and the arithmetic slow paths publish the function's roots (LowCodeGen:
        // "A property read through an inline cache is a safepoint", genArithSlowWithConversion).
        yield! [ "operands-converted-by-valueof-that-collects" ]
               |> List.map (fun name -> name, HlXfail "this tier's arithmetic does not reach a user valueOf on an object literal (`o+p` gives '[object Object][object Object]', `o*p` NaN; the toString conversions `s+q`, `q+s` are right), so four of the seven checks fail in every iteration (observed: got '240'). The rooting of the operands is still exercised by the toString half.")
        yield! [ "symbol-tostring-literal-across-a-call" ]
               |> List.map (fun name -> name, HlXfail "not root-caused on the HL tier (observed under setGcStressInterval: got 'Symbol(d0)Symbol(d599):2' - two of the 600 strings are wrong; the other LowJsOp slow paths (relational, equality, negate) and the IC accessor path still keep operands in plain pushes)")
        yield! [ "computed-keys-get-set-delete" ]
               |> List.map (fun name -> name, HlXfail "'delete o[k]' is not supported on the HL tier (observed: Invalid primop: LowBuiltin \"obj_delete_by_key\" with 2 args)")
        yield! [ "let-captured-per-iteration" ]
               |> List.map (fun name -> name, HlXfail "a 'for (let ...)' header binding is one binding for the whole loop, not one per iteration (observed: '3+3+3')")
        yield! [ "plain-rest-parameters"
                 "rest-index-read-across-two-collections" ]
               |> List.map (fun name -> name, HlXfail "rest parameters are never materialised on the HL tier: FunDef.Rest is dropped after Core (observed: Variable 'r' used but not defined)")
        yield! [ "object-literal-getter-setter"
                 "class-getter-setter"
                 "define-property-accessor-and-inheritance" ]
               |> List.map (fun name -> name, HlXfail "accessor properties (get/set) are returned raw, not invoked, by HL-tier property reads and writes (observed: '[object Object]')")
        yield! [ "runtime-type-errors"
                 "runtime-error-through-finally" ]
               |> List.map (fun name -> name, HlSkip "segfault (exit 139): property read on a literal null/undefined lexically inside a try")
        // ---- generated block: cases added with the plain-JS baseline fixes (HL tier) ----
        yield! [ "compound-and-update-on-nullish-throw"
                 "computed-delete-readd-moves-to-end"
                 "define-property-defaults-false"
                 "delete-and-in-with-symbol-keys"
                 "destructured-catch-with-defaults-and-rest"
                 "for-in-mutation-during"
                 "getter-after-delete-of-backing-field"
                 "getter-then-shape-change"
                 "keys-delete-readd"
                 "many-computed-with-deletes"
                 "method-call-after-delete-at-warm-site"
                 "read-after-delete-at-warm-site"
                 "rest-order" ]
               |> List.map (fun name -> name, HlXfail "'delete' is not supported on the HL tier (observed: Invalid primop: LowBuiltin obj_delete_by_name / obj_delete_by_key)")
        yield! [ "getter-in-destructuring"
                 "getter-via-call-apply-and-method"
                 "in-and-hasown-with-accessors"
                 "keys-undefined-valued"
                 "property-is-enumerable" ]
               |> List.map (fun name -> name, HlXfail "not investigated on the HL tier; observed error: Uncaught JavaScript exception in builtin-access len=..: 0x.. detail=value=TypeError: Cannot read properties of undefined name=TypeError m...")
        yield! [ "array-expando-survives-growth"
                 "array-from-closes-iterator-when-mapper-throws"
                 "array-index-and-property-key-coercion"
                 "bitwise-and-unary-coercion"
                 "boolean-contexts-do-not-call-valueof"
                 "computed-read-and-call-on-nullish-throw"
                 "computed-write-on-nullish-evaluation-order"
                 "computed-write-on-undefined-throws"
                 "date-prefers-string-in-addition"
                 "define-property-getter"
                 "define-property-setter-only"
                 "error-instance-keys"
                 "for-of-over-non-iterable-object-throws"
                 "for-of-over-null-and-undefined-throws"
                 "function-length-with-defaults-and-rest"
                 "getter-in-loop-ic"
                 "getter-on-prototype-chain"
                 "getter-throws-propagates"
                 "increment-and-compound-on-objects"
                 "instance-getter-setter-class"
                 "keys-of-array-with-props"
                 "map-and-set-constructors-use-iteration-protocol"
                 "map-and-set-instance-keys"
                 "object-valueof-in-arithmetic"
                 "reflect-ownkeys-strings-then-symbols"
                 "relational-and-equality-with-objects"
                 "setter-in-compound-assignment"
                 "static-and-instance-same-name"
                 "static-getter-inherited"
                 "static-getter-setter"
                 "static-method-this-and-inheritance"
                 "symbol-toprimitive-hints"
                 "template-and-join-with-null-undefined"
                 "tostring-radix-and-number-methods"
                 "valueof-preferred-over-tostring-for-number"
                 "valueof-returning-object-falls-back" ]
               |> List.map (fun name -> name, HlXfail "wrong result on the HL tier, not investigated (the HL tier has its own property, accessor and number paths)")
        yield! [ "computed-accessor-names" ]
               |> List.map (fun name -> name, HlXfail "not investigated on the HL tier; observed error: Expected TComma but got TLBracket at line 2, column 25 near TLBracket")
        yield! [ "arguments-in-async-arrow-is-enclosing"
                 "async-method-with-keyword-name"
                 "generator-parameter-defaults-run-at-call"
                 "generator-prototype-keys"
                 "own-iterator-assigned-on-array-instance"
                 "own-iterator-defined-on-array-instance" ]
               |> List.map (fun name -> name, HlXfail unsupportedSuspension)
        yield! [ "arguments-and-string-object-keys"
                 "arguments-in-sync-arrow-is-enclosing" ]
               |> List.map (fun name -> name, HlXfail "no 'arguments' object on the HL tier (observed: Variable 'arguments' used but not defined)")
        yield! [ "rest-and-default-parameter-combinations" ]
               |> List.map (fun name -> name, HlXfail "not investigated on the HL tier; observed error: Variable 'r' used but not defined in func 'f' ; similar vars in scope: ['r'; 'r'; 'r']")
        yield! [ "then-getter-that-throws-rejects" ]
               |> List.map (fun name -> name, HlXfail "not investigated on the HL tier; observed error: Uncaught JavaScript exception in builtin-access len=..: 0x.. detail=value=Error: getter boom name=Error message=getter boom missingGloba...")
        yield! [ "keyword-named-methods-and-properties" ]
               |> List.map (fun name -> name, HlSkip "segfault (exit 139) on the HL tier: an object literal with an accessor (get get(){}) next to keyword-named methods. Not root-caused.")
        yield! [ "operators-with-values-on-the-eval-stack" ]
               |> List.map (fun name -> name, HlSkip "segfault (exit 139) on the HL tier under the per-case GC stress since the plain-JS baseline fixes changed allocation timing; the unmodified tree segfaults on the same loop (i%3.5 / i*1.5 into an array literal) when JS_GC_STRESS=4096 is set from process start, so the HL-tier fault predates the change. Not root-caused.")
        // ---- end of generated block ----
        // ---- shadowed-intrinsics: gaps of the HL tier itself, none of them in the
        // intrinsic calls (which this tier lowers: JsIRToHL `EIntrinsic`). ----
        yield! [ "class-members-local-object-null"
                 "class-members-defineproperty-throws"
                 "object-literal-accessors-defineproperty-patched"
                 "object-literal-accessors-local-object" ]
               |> List.map (fun name -> name, HlXfail "accessor properties are not invoked by this tier's property reads (a getter reads as undefined); the same script without the shadowing gives the same wrong value on the unmodified tree")
        yield! [ "class-members-descriptor-pollution"
                 "object-spread-defines-not-sets"
                 "object-rest-object-assign-patched"
                 "object-rest-local-object" ]
               |> List.map (fun name -> name, HlXfail "`delete` does not compile on this tier: Invalid primop: LowBuiltin \"obj_delete_by_name\" with 2 args")
        yield! [ "super-call-parent-has-static-call"
                 "super-spread-apply-and-concat-patched"
                 "implicit-derived-constructor-forwards-all-arguments" ]
               |> List.map (fun name -> name, HlXfail "rest parameters and `arguments` do not compile on this tier: Variable '...' used but not defined")
        yield! [ "class-method-attributes-and-names" ]
               |> List.map (fun name -> name, HlXfail "function names are dropped on this tier; observed: got 'true|false|true|false|true|undefined,undefined:undefined:undefined,0:0'")
        yield! [ "new-target-with-patched-constructor-property" ]
               |> List.map (fun name -> name, HlXfail "same gap as on baseline (new.target is this.constructor); observed: got 'false:true', expected 'true:true'")
        yield! [ "async-function-with-promise-shadowed-locally"
                 "generator-and-yield-star-with-symbol-shadowed"
                 "spread-arguments-containing-yield" ]
               |> List.map (fun name -> name, HlXfail unsupportedSuspension)
        yield! [ "optional-call-function-call-patched"
                 "optional-call-callee-with-own-call-property" ]
               |> List.map (fun name -> name, HlSkip "segfault (exit 139) on the HL tier: `f == null` with f a function crashes (`(function(t){ var f=t.m; return f==null?undefined:5 })(o)` alone does), which the `o.m?.()` desugar evaluates. The unmodified tree crashes in the first of these cases too.")
        // ---- real-site-regressions: gaps of the HL tier itself (each reduced on that tier). ----
        yield! [ "number-literal-followed-by-member-dot" ]
               |> List.map (fun name -> name, HlXfail "the literals lex correctly; this tier's `+` concatenates a non-integer number with an integer as strings (`0.5+1` alone gives '0.51'); observed: got '1,1.5,3,0105,0.51,1,2,true,101'")
        yield! [ "object-prototype-propertyisenumerable-and-isprototypeof" ]
               |> List.map (fun name -> name, HlXfail "a property read on a fresh object literal (`var l={}.propertyIsEnumerable` alone) throws 'Cannot read properties of undefined' on this tier before either method is reached")
        yield! [ "same-named-accessor-on-many-objects"
                 "class-expression-accessors-evaluated-many-times"
                 "many-accessors-on-one-object"
                 "two-hundred-accessors-on-one-object"
                 "accessor-pair-defined-and-described-across-collections" ]
               |> List.map (fun name -> name, HlXfail "accessor properties are not invoked by this tier's property reads and writes (defineProperty with get/set, then `o.v=1; o.v` gives undefined) - the same gap as the object-literal-accessors cases")
        yield! [ "array-push-across-layout-boundary" ]
               |> List.map (fun name -> name, HlXfail "two gaps of this tier, neither in the pushes: (1) `a.length` read through the inline cache returns the 16-bit header field, which is the sentinel 65535 for an array in the large layout (observed: '65535 65535 ...' for lengths 65531..65545); (2) an integer sum that leaves the small-integer range (2^28; `var s=0; for(var i=0;i<70000;i++) s+=i`, 23,171 iterations do not) becomes a heap number, and this tier's `+` then concatenates number and integer as strings (observed: '268436035231712317223173...'; the same gap as number-literal-followed-by-member-dot). It used to throw a bare Error at that point instead. The case takes about 14 s here because of the string it builds.")
      ]

    let private byName = lazy (Map.ofList table)
    let statusOf (category: string) (name: string) : HlStatus option =
        match Map.tryFind name byName.Value with
        | Some status -> Some status
        | None when Set.contains category suspensionCategories -> Some (HlXfail unsupportedSuspension)
        | None -> None
    let validate (caseNames: string list) =
        let known = Set.ofList caseNames
        let listed = table |> List.map fst
        if (listed |> List.distinct).Length <> listed.Length then failwith "duplicate names in HlTierExpectations"
        for n in listed do
            if not (Set.contains n known) then failwithf "HlTierExpectations names an unknown case: %s" n

// ---------------------------------------------------------------------------
// Runner
// ---------------------------------------------------------------------------

type Observed =
    | Value of string
    | Failure of string

let private flatten (s: string) =
    let t = s.Replace("\r", " ").Replace("\n", " ")
    // SUSPEND_FULL_ERRORS=1: do not truncate (development aid for SUSPEND_PROBE).
    let limit = if System.Environment.GetEnvironmentVariable "SUSPEND_FULL_ERRORS" = "1" then 4000 else 140
    if t.Length > limit then t.Substring(0, limit) + "..." else t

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

/// `__keep` is the set of global names that exist when the gate starts;
/// `releaseCaseGlobalsScript` sets every other global to undefined (the values, not
/// the bindings: a later case that declares the same name is unaffected).
let private keepGlobalsScript =
    "globalThis.__keep = {}; (function(){ var ks = Object.keys(globalThis); for (var i = 0; i < ks.length; i++) __keep[ks[i]] = 1 })(); 0"
let private releaseCaseGlobalsScript =
    "if (globalThis.__keep) { (function(){ var ks = Object.keys(globalThis); for (var i = 0; i < ks.length; i++) { var k = ks[i]; if (__keep[k] !== 1) globalThis[k] = undefined } })() } 0"

let private tryRun (code: string) =
    try Js.Program.runToString code |> ignore with _ -> ()

/// Run one case. The script runs, microtasks drain at the end of the run, then a
/// second snippet reads the collected log (how the existing async tests read results).
/// Cases of this category run with the general GC stress knob at this interval
/// (Js.Runtime.Builtins, JS_GC_STRESS): a collection every 4 KB of allocation, so the
/// allocation that finds the nursery full is, within a few hundred iterations, each
/// kind of allocation the script makes. Without it the same window opens once per
/// 512 MB. An explicit JS_GC_STRESS in the environment takes precedence.
let private gcStressCategory = "gc-stress"
let private gcStressCaseInterval = 4096L

let private observe (cse: Case) : Observed =
    let stressed = cse.Category = gcStressCategory && Js.Runtime.Builtins.gcStressInterval () = 0L
    if stressed then Js.Runtime.Builtins.setGcStressInterval gcStressCaseInterval |> ignore
    // From-space poisoning (JS_GC_POISON) makes a pointer the collector did not update
    // fail at its first use instead of two collections later.
    let poisonBefore = if stressed then Js.Runtime.Builtins.setGcPoison true else false
    try
        try
            Js.Program.runToString (prefix + cse.Script) |> ignore
            Value (Js.Program.runToString "__log.join(',')")
        with ex -> Failure (flatten ex.Message)
    finally
        if stressed then
            Js.Runtime.Builtins.setGcStressInterval 0L |> ignore
            Js.Runtime.Builtins.setGcPoison poisonBefore |> ignore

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

/// Which tier compiles the cases. Baseline V4 is what page scripts run on and is the
/// default. `SUSPEND_TIER=hl` compiles every case on the optimizing HL/CPS tier
/// (JsIR -> HighLang -> Core -> CFG -> CPS -> LowIR), which has its own expectations
/// (`HlTierExpectations`): the tiers legitimately differ in what they support.
type Tier =
    | Baseline
    | Hl

/// stderr tee: the compile log is the proof of which tier compiled a case.
type private CompileLogTee(inner: System.IO.TextWriter) =
    inherit System.IO.TextWriter()
    let captured = System.Text.StringBuilder()
    override _.Encoding = inner.Encoding
    override _.Write(c: char) = lock captured (fun () -> captured.Append c |> ignore); inner.Write c
    override _.Write(s: string) = lock captured (fun () -> captured.Append s |> ignore); inner.Write s
    override _.Flush() = inner.Flush()
    member _.Take() = lock captured (fun () -> let t = captured.ToString() in captured.Clear() |> ignore; t)

/// What the compile log must show for a case compiled in HL mode: the HL/CPS branch was
/// taken and the baseline compiler emitted nothing.
let private hlTierViolation (log: string) (obs: Observed) : string option =
    if log.Contains "[compile-baseline-v4]" || log.Contains "[baseline-v4]" || log.Contains "[page-baseline-v4]" then
        Some "TIER VIOLATION: the baseline compiler ran in SUSPEND_TIER=hl mode"
    else
        match obs with
        // A value was produced, so something compiled the script: it must have been HL/CPS.
        | Value _ when not (log.Contains "[jsir-wrapper] branch=hl-cps") ->
            Some "TIER VIOLATION: a result was produced without an HL/CPS compile in the compile log (SUSPEND_TIER=hl)"
        // A failure before any compile (a parse error) proves nothing about the tier and is reported as itself.
        | _ -> None

let runAll () : bool =
    let tier =
        match System.Environment.GetEnvironmentVariable "SUSPEND_TIER" with
        | null | "" | "baseline" -> Baseline
        | "hl" -> Hl
        | other -> failwithf "SUSPEND_TIER=%s: expected 'baseline' (default) or 'hl'" other
    let discover = envOn "SUSPEND_ALL_RUN" // treat Xfail as Run: list what actually passes/fails
    let resetEach = envOn "SUSPEND_RESET"
    let filter = System.Environment.GetEnvironmentVariable "SUSPEND_FILTER"
    // SUSPEND_CATEGORY=<substring>: only cases whose category contains it.
    let categoryFilter = System.Environment.GetEnvironmentVariable "SUSPEND_CATEGORY"
    // SUSPEND_FROM=<n>: skip the first n cases (inventory driver: resume after a crash/hang).
    let fromIndex =
        match System.Int32.TryParse(System.Environment.GetEnvironmentVariable "SUSPEND_FROM") with
        | true, n when n > 0 -> n
        | _ -> 0
    // SUSPEND_ONLY=<name>,<name>,...: only the cases with exactly these names, in table order
    // (bisecting an interaction between cases down to a pair).
    let onlyNames =
        match System.Environment.GetEnvironmentVariable "SUSPEND_ONLY" with
        | null | "" -> None
        | s -> Some (Set.ofArray (s.Split(',', System.StringSplitOptions.RemoveEmptyEntries)))
    let timeoutSeconds =
        match System.Int32.TryParse(System.Environment.GetEnvironmentVariable "SUSPEND_CASE_TIMEOUT_S") with
        | true, n when n > 0 -> n
        | _ -> 30
    let names = cases |> List.map (fun k -> k.Name)
    if (names |> List.distinct).Length <> names.Length then failwith "duplicate case names in table"
    HlTierExpectations.validate names
    /// The status a case has in the mode being run. On the HL tier the case table's
    /// marks do not apply at all and `HlTierExpectations` decides.
    let statusOf (k: Case) =
        match tier with
        | Baseline -> k.Status
        | Hl ->
            match HlTierExpectations.statusOf k.Category k.Name with
            | Some (HlTierExpectations.HlXfail _) -> Xfail
            | Some (HlTierExpectations.HlSkip reason) -> Skip reason
            | None -> Run

    // Baseline setup mirrors the jsruntime testStrictBaselineV4 helper. HL setup selects the
    // optimizing entry (`compileWithFunctions` takes the HL/CPS branch only when
    // JS_DIRECT_OPTIMIZING=1 and JS_BASELINE_V4 is unset).
    let keys = [| "JS_MANAGED_BOUNDARY_STRICT"; "JS_BASELINE_V4"; "JS_BASELINE_V4_FAIL_UNSUPPORTED"; "JS_DIRECT_OPTIMIZING" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    match tier with
    | Baseline ->
        for k in [| "JS_MANAGED_BOUNDARY_STRICT"; "JS_BASELINE_V4"; "JS_BASELINE_V4_FAIL_UNSUPPORTED" |] do
            System.Environment.SetEnvironmentVariable(k, "1")
        Js.Compile.Compile.useBaselineJIT <- true
        Js.Program.resetEngineForTesting()
    | Hl ->
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", null)
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", null)
        System.Environment.SetEnvironmentVariable("JS_DIRECT_OPTIMIZING", "1")
        Js.Compile.Compile.useBaselineJIT <- false
        Js.Program.resetEngineForTesting()
    let restoreTier () =
        for (key, value) in saved do System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()
    let originalStderr = System.Console.Error
    let tee = new CompileLogTee(originalStderr)
    if tier = Hl then System.Console.SetError tee
    /// Run a case; in HL mode the compile log of the case script must prove the tier.
    let observeOnTier (k: Case) : Observed =
        match tier with
        | Baseline -> observe k
        | Hl ->
            tee.Take() |> ignore
            let obs = observe k
            match hlTierViolation (tee.Take()) obs with
            | Some violation -> Failure violation
            | None -> obs

    printfn ""
    match tier with
    | Baseline -> printfn "Suspension conformance gate (tier: baseline V4 strict)"
    | Hl -> printfn "Suspension conformance gate (tier: HL/CPS optimizing)"
    printfn "=========================================="
    tryRun snapshotScript
    tryRun snapshotGpScript
    tryRun keepGlobalsScript

    // SUSPEND_PROBE=<file>: run one ad-hoc script under the gate's exact setup and print
    // what it logged (development aid; the table below is not run).
    let probe = System.Environment.GetEnvironmentVariable "SUSPEND_PROBE"
    if not (System.String.IsNullOrEmpty probe) then
        // Several files separated by commas run in order, each as its own case (with
        // SUSPEND_RESET=1 the engine is reset before each, as the table run does).
        for file in probe.Split(',', System.StringSplitOptions.RemoveEmptyEntries) do
            if resetEach then Js.Program.resetEngineForTesting()
            let k = { Category = "probe"; Name = file; Status = Run; Script = System.IO.File.ReadAllText file; Expected = "" }
            match withTimeout file timeoutSeconds (fun () -> observeOnTier k) with
            | Value v -> printfn "PROBE value: %s" v
            | Failure m -> printfn "PROBE error: %s" m
            tryRun restoreScript
            tryRun restoreGpScript
        printfn "PROBE minor-gcs: %d" (Js.Runtime.Builtins.gcMinorCount())
        System.Console.Out.Flush()
        System.Console.SetError originalStderr
        restoreTier ()
        true
    else

    let gcCountAtStart = Js.Runtime.Builtins.gcMinorCount()
    let outcomes = System.Collections.Generic.List<Case * Outcome>()
    try
        for (index, k) in List.indexed cases do
            if index < fromIndex then ()
            elif not (isNull filter) && filter <> "" && not (k.Name.Contains filter) then ()
            elif not (isNull categoryFilter) && categoryFilter <> "" && not (k.Category.Contains categoryFilter) then ()
            elif (match onlyNames with Some names -> not (Set.contains k.Name names) | None -> false) then ()
            else
            // Printed (and flushed) before the case runs: if the process dies or hangs in this
            // case, the last BEGIN line names it.
            printfn "BEGIN %d %s" index k.Name
            System.Console.Out.Flush()
            let outcome =
                match statusOf k with
                | Skip reason when not (envOn "SUSPEND_RUN_SKIPPED") -> Skipped reason
                | status ->
                    // A gc-stress case does not carry the other cases' garbage. Under the
                    // stress knob every collection copies the whole live set, and the cases
                    // before it leave theirs in global variables (6.8 MB by the end of the
                    // table), so each of the case's several hundred collections cost 12 ms
                    // instead of 0.6 and the case ran into the execution watchdog. The
                    // globals created since the gate started are released first.
                    if resetEach then Js.Program.resetEngineForTesting()
                    elif k.Category = gcStressCategory then tryRun releaseCaseGlobalsScript
                    let obs = withTimeout k.Name timeoutSeconds (fun () -> observeOnTier k)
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
        System.Console.SetError originalStderr
        restoreTier ()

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
    // Entries of the two process-wide side tables at the end of the run (their entries
    // are GC roots that nothing removes: an ordinary object must not need them).
    printfn " side tables at the end: accessor-setter overflow=%d dyn-prop=%d"
        (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.AccessorSetterOverflowCount))
        (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.DynPropCount))
    printfn "=========================================="
    unexpected = 0 && fail = 0
