#r "js/bin/Debug/net10.0/Js.dll"

let rawScript = System.IO.File.ReadAllText("/tmp/opencode/yt-player-crash/scripts/script-09.js")
let script =
    rawScript
        .Replace(
            "(function(_){var window=this;",
            "(function(_){console.log('[probe] wrapper-start typeof _=' + typeof _);var window=this;console.log('[probe] after-window');")
        .Replace(
            "_._F_toggles_initialize=function(a){(typeof globalThis!==\"undefined\"?globalThis:typeof self!==\"undefined\"?self:this)._F_toggles_default_base=a||[]};(0,_._F_toggles_initialize)([0x4000000, 0x0, ]);",
            "console.log('[probe] before-toggles');_._F_toggles_initialize=function(a){(typeof globalThis!==\"undefined\"?globalThis:typeof self!==\"undefined\"?self:this)._F_toggles_default_base=a||[]};(0,_._F_toggles_initialize)([0x4000000, 0x0, ]);console.log('[probe] after-toggles');")
        .Replace(
            "window.ytcsi&&window.ytcsi.tick&&window.ytcsi.tick(\"rses_dpj\");",
            "console.log('[probe] before-line481');window.ytcsi&&window.ytcsi.tick&&window.ytcsi.tick(\"rses_dpj\");console.log('[probe] after-line481');")
        .Replace(
            "var $a,ab;_.mr=_.mr||{};",
            "console.log('[probe] after-line481-before-vars');var $a,ab;_.mr=_.mr||{};")
        .Replace(
            "_.Qr=Td();_.Rr=Td();",
            "console.log('[probe] before-token-block');_.Qr=Td();_.Rr=Td();")
        .Replace(
            "var Gd={};var xd;_.qba=_.rd(0);",
            "var Gd={};var xd;console.log('[probe] before-qba-rd');_.qba=_.rd(0);console.log('[probe] after-qba-rd');")
        .Replace(
            "Td=function(){function a(){throw Error();}Object.setPrototypeOf(a,a.prototype);return a};",
            "Td=function(){console.log('[probe] Td-enter');function a(){throw Error();}console.log('[probe] Td-after-decl typeof-a=' + typeof a);console.log('[probe] Td-before-proto');console.log('[probe] Td-before-setproto typeof-a-proto=' + typeof a.prototype);Object.setPrototypeOf(a,a.prototype);console.log('[probe] Td-after-setproto');return a};")
        .Replace(
            "_.Qr=Td();_.Rr=Td();_.Sr=Td();_.Tr=Td();",
            "console.log('[probe] before-Qr');_.Qr=Td();console.log('[probe] after-Qr');_.Rr=Td();console.log('[probe] after-Rr');_.Sr=Td();console.log('[probe] after-Sr');_.Tr=Td();console.log('[probe] after-Tr');")
        .Replace(
            "_.rba=Td();_.sba=Td();_.Ur=Td();_.tba=Td();",
            "_.rba=Td();console.log('[probe] after-rba');_.sba=Td();console.log('[probe] after-sba');_.Ur=Td();console.log('[probe] after-Ur');_.tba=Td();console.log('[probe] after-tba');")
        .Replace(
            "_.Vr=Td();_.uba=Td();_.Wr=Td();_.vba=Td();",
            "_.Vr=Td();console.log('[probe] after-Vr');_.uba=Td();console.log('[probe] after-uba');_.Wr=Td();console.log('[probe] after-Wr');_.vba=Td();console.log('[probe] after-vba');")
        .Replace(
            "_.Yk=new Fe(typeof document==\"undefined\"?null:document);",
            "console.log('[probe] before-cookie-wrapper');_.Yk=new Fe(typeof document==\"undefined\"?null:document);console.log('[probe] after-cookie-wrapper');")
        .Replace(
            "Va.qt=bf;_.mb(cf,_.Ye);",
            "Va.qt=bf;console.log('[probe] after-Va-qt');_.mb(cf,_.Ye);")
        .Replace(
            "_.Mg.prototype.then=function(a,b,c){return $g(this,(0,_.Kh)(typeof a===\"function\"?a:null),(0,_.Kh)(typeof b===\"function\"?b:null),c)};",
            "console.log('[probe] before-Mg-then');_.Mg.prototype.then=function(a,b,c){return $g(this,(0,_.Kh)(typeof a===\"function\"?a:null),(0,_.Kh)(typeof b===\"function\"?b:null),c)};console.log('[probe] after-Mg-then');")
        .Replace(
            "_.Jg(_.Mg);_.k=_.Mg.prototype;_.k.finally=function(a){",
            "console.log('[probe] before-Jg-Mg typeof-Mg=' + typeof _.Mg + ' typeof-proto=' + (typeof _.Mg === 'function' ? typeof _.Mg.prototype : 'no'));_.Jg(_.Mg);console.log('[probe] after-Jg-Mg');_.k=_.Mg.prototype;console.log('[probe] after-k-Mg-proto typeof-k=' + typeof _.k);_.k.finally=function(a){")
        .Replace(
            "_.k.Eg=function(a,b){return $g(this,null,(0,_.Kh)(a),b)};",
            "console.log('[probe] before-Mg-Eg');_.k.Eg=function(a,b){return $g(this,null,(0,_.Kh)(a),b)};console.log('[probe] after-Mg-Eg');")
        .Replace(
            "_.k.catch=_.Mg.prototype.Eg;_.k.cancel=function(a){",
            "console.log('[probe] before-Mg-catch typeof-k=' + typeof _.k + ' typeof-Eg=' + (typeof _.Mg === 'function' && _.Mg.prototype ? typeof _.Mg.prototype.Eg : 'no'));_.k.catch=_.Mg.prototype.Eg;console.log('[probe] after-Mg-catch');_.k.cancel=function(a){")
        .Replace(
            "_.k.Mi=function(){for(var a;a=Wg(this);)Xg(this,a,this.ba,this.Xa);this.Al=!1};_.dh=_.Gc;",
            "console.log('[probe] before-Mg-Mi');_.k.Mi=function(){for(var a;a=Wg(this);)Xg(this,a,this.ba,this.Xa);this.Al=!1};console.log('[probe] after-Mg-Mi');_.dh=_.Gc;")
        .Replace(
            "_.mb(_.Zg,_.rb);_.Zg.prototype.name=\"cancel\";",
            "console.log('[probe] before-Zg-mb typeof-Zg=' + typeof _.Zg + ' typeof-rb=' + typeof _.rb);_.mb(_.Zg,_.rb);console.log('[probe] after-Zg-mb typeof-Zg-proto=' + (_.Zg ? typeof _.Zg.prototype : 'no'));_.Zg.prototype.name=\"cancel\";console.log('[probe] after-Zg-name');")
        .Replace(
            "_.mb(gh,_.rb);gh.prototype.name=\"XhrError\";_.mb(hh,gh);",
            "console.log('[probe] before-gh-mb typeof-gh=' + typeof gh);_.mb(gh,_.rb);console.log('[probe] after-gh-mb');gh.prototype.name=\"XhrError\";console.log('[probe] after-gh-name');_.mb(hh,gh);")
        .Replace(
            "_.mb(lh,gh);lh.prototype.name=\"XhrTimeoutError\";",
            "console.log('[probe] before-lh-mb');_.mb(lh,gh);console.log('[probe] after-lh-mb');lh.prototype.name=\"XhrTimeoutError\";console.log('[probe] after-lh-name');")
        .Replace(
            "_.nh.prototype.rb=function(){_.A(function(){throw Error(\"ka\");})};",
            "console.log('[probe] before-nh-rb typeof-nh=' + typeof _.nh + ' typeof-proto=' + (_.nh ? typeof _.nh.prototype : 'no'));_.nh.prototype.rb=function(){_.A(function(){throw Error(\"ka\");})};console.log('[probe] after-nh-rb');")
        .Replace(
            "_.nh.prototype.load=function(a,b,c,d,e){",
            "console.log('[probe] before-nh-load');_.nh.prototype.load=function(a,b,c,d,e){")
        .Replace(
            "var Ch=new Uint8Array(123);var Xh=[];_.k=Fh.prototype;",
            "console.log('[probe] before-Ch');var Ch=new Uint8Array(123);console.log('[probe] after-Ch');var Xh=[];console.log('[probe] before-Fh-k typeof-Fh=' + typeof Fh + ' typeof-proto=' + (typeof Fh === 'function' ? typeof Fh.prototype : 'no'));_.k=Fh.prototype;console.log('[probe] after-Fh-k typeof-k=' + typeof _.k);")
        .Replace(
            "_.k.cancel=function(a){if(this.j)this.Xa instanceof Fh&&this.Xa.cancel();else{",
            "console.log('[probe] before-Fh-cancel');_.k.cancel=function(a){if(this.j)this.Xa instanceof Fh&&this.Xa.cancel();else{")
        .Replace(
            "this.j||(a=new Sh(this),Jh(this),Hh(this,!1,a))}};_.k.To=function(a,b){",
            "this.j||(a=new Sh(this),Jh(this),Hh(this,!1,a))}};console.log('[probe] after-Fh-cancel');_.k.To=function(a,b){")
        .Replace(
            "_.k.To=function(a,b){this.D=!1;Hh(this,a,b)};_.k.callback=function(a){",
            "console.log('[probe] before-Fh-To');_.k.To=function(a,b){this.D=!1;Hh(this,a,b)};console.log('[probe] after-Fh-To');_.k.callback=function(a){")
        .Replace(
            "_.k.callback=function(a){Jh(this);Hh(this,!0,a)};_.k.finally=function(a){",
            "console.log('[probe] before-Fh-callback');_.k.callback=function(a){Jh(this);Hh(this,!0,a)};console.log('[probe] after-Fh-callback');_.k.finally=function(a){")
        .Replace(
            "return Rh(new Promise(function(c,d){Lh(b,function(e){a();c(e)},function(e){a();d(e)})}))};",
            "return Rh(new Promise(function(c,d){Lh(b,function(e){a();c(e)},function(e){a();d(e)})}))};console.log('[probe] after-Fh-finally');")
        .Replace(
            "_.k.then=function(a,b,c){var d,e,f=new _.Mg(function(g,h){e=g;d=h});",
            "console.log('[probe] before-Fh-then typeof-k=' + typeof _.k);_.k.then=function(a,b,c){var d,e,f=new _.Mg(function(g,h){e=g;d=h});")
        .Replace(
            "return f.then(a,b,c)};_.Jg(Fh);Fh.prototype.isError=function(a){return a instanceof Error};var Ph={};",
            "return f.then(a,b,c)};console.log('[probe] after-Fh-then');console.log('[probe] before-Jg-Fh typeof-Fh=' + typeof Fh + ' typeof-proto=' + (typeof Fh === 'function' ? typeof Fh.prototype : 'no'));_.Jg(Fh);console.log('[probe] after-Jg-Fh');Fh.prototype.isError=function(a){return a instanceof Error};console.log('[probe] after-Fh-isError');var Ph={};console.log('[probe] after-Ph');")
        .Replace(
            "_.mb(Ih,_.rb);Ih.prototype.message=\"Deferred has already fired\";",
            "console.log('[probe] before-Ih-mb typeof-Ih=' + typeof Ih + ' typeof-rb=' + typeof _.rb);_.mb(Ih,_.rb);console.log('[probe] after-Ih-mb');Ih.prototype.message=\"Deferred has already fired\";console.log('[probe] after-Ih-message');")
        .Replace(
            "Ih.prototype.name=\"AlreadyCalledError\";_.mb(Sh,_.rb);",
            "Ih.prototype.name=\"AlreadyCalledError\";console.log('[probe] after-Ih-name');console.log('[probe] before-Sh-mb typeof-Sh=' + typeof Sh);_.mb(Sh,_.rb);console.log('[probe] after-Sh-mb');")
        .Replace(
            "Sh.prototype.message=\"Deferred was canceled\";Sh.prototype.name=\"CanceledError\";",
            "Sh.prototype.message=\"Deferred was canceled\";console.log('[probe] after-Sh-message');Sh.prototype.name=\"CanceledError\";console.log('[probe] after-Sh-name');")
        .Replace(
            "Qh.prototype.throwError=function(){delete Oh[this.j];throw this.o;};var Oh={};",
            "console.log('[probe] before-Qh-throw typeof-Qh=' + typeof Qh + ' typeof-proto=' + (typeof Qh === 'function' ? typeof Qh.prototype : 'no'));Qh.prototype.throwError=function(){delete Oh[this.j];throw this.o;};console.log('[probe] after-Qh-throw');var Oh={};console.log('[probe] after-Oh');")
        .Replace(
            "_.y(Th,Error);Th.prototype.toString=function(){return Uh(this)+\" (\"+(this.status!=void 0?this.status:\"?\")+\")\"};",
            "console.log('[probe] before-Th-y typeof-Th=' + typeof Th + ' typeof-Error=' + typeof Error);_.y(Th,Error);console.log('[probe] after-Th-y');Th.prototype.toString=function(){return Uh(this)+\" (\"+(this.status!=void 0?this.status:\"?\")+\")\"};console.log('[probe] after-Th-toString');")
        .Replace(
            "Va.pb=Th;Va.pb.Type={Vn:0,yk:1,TIMEOUT:2,Rn:3,zk:4};",
            "console.log('[probe] before-Va-pb typeof-Va=' + typeof Va);Va.pb=Th;console.log('[probe] after-Va-pb');Va.pb.Type={Vn:0,yk:1,TIMEOUT:2,Rn:3,zk:4};console.log('[probe] after-Va-pb-Type');")
        .Replace(
            "_.mb(Vh,hf);_.mb(Wh,_.rb);_.k=Vh.prototype;_.k.Br=function(a){this.ya=a};",
            "console.log('[probe] before-Vh-mb typeof-Vh=' + typeof Vh + ' typeof-hf=' + typeof hf);_.mb(Vh,hf);console.log('[probe] after-Vh-mb');console.log('[probe] before-Wh-mb typeof-Wh=' + typeof Wh);_.mb(Wh,_.rb);console.log('[probe] after-Wh-mb');_.k=Vh.prototype;console.log('[probe] after-Vh-k typeof-k=' + typeof _.k);_.k.Br=function(a){this.ya=a};console.log('[probe] after-Vh-Br');")
        .Replace(
            "_.k.Vh=function(a,b){if(!(this instanceof Vh))this.Vh(a,b);else if(typeof a===\"string\"){",
            "console.log('[probe] before-Vh-Vh typeof-k=' + typeof _.k);_.k.Vh=function(a,b){if(!(this instanceof Vh))this.Vh(a,b);else if(typeof a===\"string\"){")
        .Replace(
            "ai(this))}};_.k.Qa=function(a){return this.j[a]};_.k.ni=function(a,b){",
            "ai(this))}};console.log('[probe] after-Vh-Vh');_.k.Qa=function(a){return this.j[a]};console.log('[probe] after-Vh-Qa');_.k.ni=function(a,b){")
        .Replace(
            "this.B[a]||(this.B[a]={}),this.B[a][b]=!0)};_.k.Tj=function(a,b){",
            "this.B[a]||(this.B[a]={}),this.B[a][b]=!0)};console.log('[probe] after-Vh-ni');_.k.Tj=function(a,b){")
        .Replace(
            "delete this.B[a]}};_.k.isActive=function(){return this.D.length>0};_.k.iq=function(){return this.Z.length>0};",
            "delete this.B[a]}};console.log('[probe] after-Vh-Tj');_.k.isActive=function(){return this.D.length>0};console.log('[probe] after-Vh-isActive');_.k.iq=function(){return this.Z.length>0};console.log('[probe] after-Vh-iq');")
        .Replace(
            "_.k.rj=function(a,b,c){var d=this;",
            "console.log('[probe] before-Vh-rj typeof-k=' + typeof _.k);_.k.rj=function(a,b,c){var d=this;")
        .Replace(
            "forceReload:!!c})}};_.k.oe=function(){",
            "forceReload:!!c})}};console.log('[probe] after-Vh-rj');_.k.oe=function(){")
        .Replace(
            "ai(this),this.v=null)}};_.k.ph=function(a){",
            "ai(this),this.v=null)}};console.log('[probe] after-Vh-oe');_.k.ph=function(a){")
        .Replace(
            "return!1};_.k.load=function(a,b){return ci(this,[a],b)[a]};",
            "return!1};console.log('[probe] after-Vh-ph');_.k.load=function(a,b){return ci(this,[a],b)[a]};console.log('[probe] after-Vh-load');")
        .Replace(
            "_.k.zh=function(a){return ci(this,a)};_.k.xo=function(a){var b=this;",
            "_.k.zh=function(a){return ci(this,a)};console.log('[probe] after-Vh-zh');_.k.xo=function(a){var b=this;")
        .Replace(
            "this.v=this.Qa(a)};",
            "this.v=this.Qa(a)};console.log('[probe] after-Vh-xo');")
        .Replace(
            "_.k.an=function(a){this.v||(",
            "console.log('[probe] before-Vh-an typeof-k=' + typeof _.k);_.k.an=function(a){this.v||(")
        .Replace(
            ")};_.k.Bw=function(){hi(this,new Va.pb(Va.pb.Type.TIMEOUT));ii(this)};",
            ")};console.log('[probe] after-Vh-an');_.k.Bw=function(){hi(this,new Va.pb(Va.pb.Type.TIMEOUT));ii(this)};console.log('[probe] after-Vh-Bw');")
        .Replace(
            "f[d].push(e)}};_.k.Mi=function(a){for(var b=this.Y[a],c=0;b&&c<b.length;c++)b[c](a)};",
            "f[d].push(e)}};console.log('[probe] after-Vh-Mn');_.k.Mi=function(a){for(var b=this.Y[a],c=0;b&&c<b.length;c++)b[c](a)};console.log('[probe] after-Vh-Mi');")
        .Replace(
            "_.k.dispose=function(){_.Xe(_.he(this.j),this.U);",
            "console.log('[probe] before-Vh-dispose typeof-k=' + typeof _.k);_.k.dispose=function(){_.Xe(_.he(this.j),this.U);")
        .Replace(
            "this.Y={};this.Na=!0};_.k.ha=function(){return this.Na};_.Oe=function(){return new Vh};var ri=[5E3,2E4];_.y(ni,hf);_.k=ni.prototype;",
            "this.Y={};this.Na=!0};console.log('[probe] after-Vh-dispose');_.k.ha=function(){return this.Na};console.log('[probe] after-Vh-ha');_.Oe=function(){return new Vh};console.log('[probe] after-Oe');var ri=[5E3,2E4];console.log('[probe] before-ni-y typeof-ni=' + typeof ni + ' typeof-hf=' + typeof hf);_.y(ni,hf);console.log('[probe] after-ni-y typeof-ni-proto=' + (typeof ni === 'function' ? typeof ni.prototype : 'no'));_.k=ni.prototype;console.log('[probe] after-ni-k typeof-k=' + typeof _.k);")
        .Replace(
            "_.k.Vh=function(){this.j&&this.j.getId()==\"{base}\"&&this.oe()};_.k.Qa=function(a){var b=this.v[a];",
            "console.log('[probe] before-ni-Vh typeof-k=' + typeof _.k);_.k.Vh=function(){this.j&&this.j.getId()==\"{base}\"&&this.oe()};console.log('[probe] after-ni-Vh');_.k.Qa=function(a){var b=this.v[a];")
        .Replace(
            "b||(b=new Va.Ig([],a),this.v[a]=b);return b};_.k.ni=function(a,b){",
            "b||(b=new Va.Ig([],a),this.v[a]=b);return b};console.log('[probe] after-ni-Qa');_.k.ni=function(a,b){")
        .Replace(
            "this.o[a]||(this.o[a]={}),this.o[a][b]=!0)};_.k.Tj=function(a,b){",
            "this.o[a]||(this.o[a]={}),this.o[a][b]=!0)};console.log('[probe] after-ni-ni');_.k.Tj=function(a,b){")
        .Replace(
            "delete this.o[a]}};_.k.ph=function(a){return!!this.D[a]};_.k.load=function(a){",
            "delete this.o[a]}};console.log('[probe] after-ni-Tj');_.k.ph=function(a){return!!this.D[a]};console.log('[probe] after-ni-ph');_.k.load=function(a){")
        .Replace(
            "qi(this,[a]);return oi(this,a)};",
            "qi(this,[a]);return oi(this,a)};console.log('[probe] after-ni-load');")
        .Replace(
            "_.k.zh=function(a){var b=this,c=Object.create(null),d=[];",
            "console.log('[probe] before-ni-zh typeof-k=' + typeof _.k);_.k.zh=function(a){var b=this,c=Object.create(null),d=[];")
        .Replace(
            "qi(this,d);return c};_.k.xo=function(a){var b;",
            "qi(this,d);return c};console.log('[probe] after-ni-zh');_.k.xo=function(a){var b;")
        .Replace(
            "this.j=this.Qa(a)};\n_.k.oe=function(){if(this.j){",
            "this.j=this.Qa(a)};console.log('[probe] after-ni-xo');\n_.k.oe=function(){if(this.j){")
        .Replace(
            "this.ls(a)}};\n_.k.an=function(a){this.j||(",
            "this.ls(a)}};console.log('[probe] after-ni-oe');\n_.k.an=function(a){this.j||(")
        .Replace(
            "_.k.uA=function(){var a=this;_.La.apply(0,arguments).forEach(function(b){a.D[b]=!0})};",
            "console.log('[probe] after-ni-an');_.k.uA=function(){var a=this;_.La.apply(0,arguments).forEach(function(b){a.D[b]=!0})};console.log('[probe] after-ni-uA');")
        .Replace(
            "_.k.ls=function(){var a=this;_.La.apply(0,arguments).forEach(function(b){delete a.D[b]})};",
            "_.k.ls=function(){var a=this;_.La.apply(0,arguments).forEach(function(b){delete a.D[b]})};console.log('[probe] after-ni-ls');")
        .Replace(
            "ti.prototype.set=function(a,b){b=b===void 0?!0:b;",
            "console.log('[probe] before-ti-set typeof-ti=' + typeof ti + ' typeof-ti-proto=' + (typeof ti === 'function' ? typeof ti.prototype : 'no'));ti.prototype.set=function(a,b){b=b===void 0?!0:b;")
        .Replace(
            "ti.prototype.get=function(a){return!!this.data[a]};_.vi.prototype.next=function(){return _.Zr};",
            "ti.prototype.get=function(a){return!!this.data[a]};console.log('[probe] after-ti-get before-vi typeof-vi=' + typeof _.vi + ' typeof-vi-proto=' + (_.vi ? typeof _.vi.prototype : 'no'));_.vi.prototype.next=function(){return _.Zr};console.log('[probe] after-vi-next');")
        .Replace(
            "_.vi.prototype.Xc=function(){return this};wi.prototype.Xc=function(){return new xi(this.o())};",
            "_.vi.prototype.Xc=function(){return this};console.log('[probe] after-vi-Xc before-wi typeof-wi=' + typeof wi + ' typeof-wi-proto=' + (typeof wi === 'function' ? typeof wi.prototype : 'no'));wi.prototype.Xc=function(){return new xi(this.o())};")
        .Replace(
            "_.y(yi,wi);yi.prototype.next=function(){return this.v.next()};var $r=_.Qa.JSON.stringify;_.mb(_.Ci,_.Ye);",
            "_.y(yi,wi);console.log('[probe] after-yi-y');yi.prototype.next=function(){return this.v.next()};console.log('[probe] after-yi-next before-Ci typeof-Ci=' + typeof _.Ci + ' typeof-Ye=' + typeof _.Ye);var $r=_.Qa.JSON.stringify;_.mb(_.Ci,_.Ye);console.log('[probe] after-Ci-mb typeof-Ib=' + typeof _.Ci.Ib + ' typeof-Ib-na=' + (_.Ci.Ib ? typeof _.Ci.Ib.na : 'no')); ")
        .Replace(
            "_.k=_.Ci.prototype;_.k.subscribe=function(a,b,c){var d=this.o[a];",
            "console.log('[probe] before-Ci-k typeof-Ci-proto=' + (_.Ci ? typeof _.Ci.prototype : 'no'));_.k=_.Ci.prototype;console.log('[probe] after-Ci-k typeof-k=' + typeof _.k);_.k.subscribe=function(a,b,c){var d=this.o[a];")
        .Replace(
            "d.push(e);return e};_.k.unsubscribe=function(a,b,c){",
            "d.push(e);return e};console.log('[probe] after-Ci-subscribe');_.k.unsubscribe=function(a,b,c){")
        .Replace(
            "return!1};\n_.k.di=function(a){var b=this.j[a];",
            "return!1};console.log('[probe] after-Ci-unsubscribe');\n_.k.di=function(a){var b=this.j[a];")
        .Replace(
            "}return!!b};\n_.k.publish=function(a,b){var c=this.o[a];",
            "}return!!b};console.log('[probe] after-Ci-di');\n_.k.publish=function(a,b){var c=this.o[a];")
        .Replace(
            "return f!=0}return!1};\n_.k.clear=function(a){",
            "return f!=0}return!1};console.log('[probe] after-Ci-publish');\n_.k.clear=function(a){")
        .Replace(
            "this.j.length=0,this.o={}};_.k.na=function(){_.Ci.Ib.na.call(this);",
            "this.j.length=0,this.o={}};console.log('[probe] after-Ci-clear');_.k.na=function(){_.Ci.Ib.na.call(this);")
        .Replace(
            "this.clear();this.v.length=0};Ei.prototype.set=function(a,b){",
            "this.clear();this.v.length=0};console.log('[probe] after-Ci-na before-Ei typeof-Ei=' + typeof Ei + ' typeof-Ei-proto=' + (typeof Ei === 'function' ? typeof Ei.prototype : 'no'));Ei.prototype.set=function(a,b){")
        .Replace(
            "b===void 0?this.j.remove(a):this.j.set(a,$r(b))};Ei.prototype.get=function(a){",
            "b===void 0?this.j.remove(a):this.j.set(a,$r(b))};console.log('[probe] after-Ei-set');Ei.prototype.get=function(a){")
        .Replace(
            "throw\"Storage: Invalid value was encountered\";}};Ei.prototype.remove=function(a){this.j.remove(a)};_.mb(Fi,Ei);",
            "throw\"Storage: Invalid value was encountered\";}};console.log('[probe] after-Ei-get');Ei.prototype.remove=function(a){this.j.remove(a)};console.log('[probe] after-Ei-remove before-Fi typeof-Fi=' + typeof Fi + ' typeof-Ei=' + typeof Ei);_.mb(Fi,Ei);console.log('[probe] after-Fi-mb typeof-Fi-Ib=' + typeof Fi.Ib);")
        .Replace(
            "Fi.prototype.set=function(a,b){Fi.Ib.set.call(this,a,Hi(b))};Fi.prototype.o=function(a){",
            "Fi.prototype.set=function(a,b){Fi.Ib.set.call(this,a,Hi(b))};console.log('[probe] after-Fi-set');Fi.prototype.o=function(a){")
        .Replace(
            "throw\"Storage: Invalid value was encountered\";};Fi.prototype.get=function(a){",
            "throw\"Storage: Invalid value was encountered\";};console.log('[probe] after-Fi-o');Fi.prototype.get=function(a){")
        .Replace(
            "else a=void 0;return a};_.mb(_.Ii,Fi);",
            "else a=void 0;return a};console.log('[probe] after-Fi-get before-Ii typeof-Ii=' + typeof _.Ii + ' typeof-Fi=' + typeof Fi);_.mb(_.Ii,Fi);console.log('[probe] after-Ii-mb typeof-Ii-Ib=' + typeof _.Ii.Ib);")
        .Replace(
            "_.Ii.Ib.set.call(this,a,b)}_.Ii.prototype.o=function(a){",
            "_.Ii.Ib.set.call(this,a,b)};console.log('[probe] after-Ii-set');_.Ii.prototype.o=function(a){")
        .Replace(
            "else return b}};_.mb(Ki,Ji);",
            "else return b}};console.log('[probe] after-Ii-o before-Ki typeof-Ki=' + typeof Ki + ' typeof-Ji=' + typeof Ji);_.mb(Ki,Ji);console.log('[probe] after-Ki-mb typeof-Ki-Ib=' + typeof Ki.Ib);")
        .Replace(
            "Ki.prototype[Symbol.iterator]=function(){return _.Ai(this.Xc(!0)).j()};Ki.prototype.clear=function(){",
            "Ki.prototype[Symbol.iterator]=function(){return _.Ai(this.Xc(!0)).j()};console.log('[probe] after-Ki-iterator');Ki.prototype.clear=function(){")
        .Replace(
            "this.remove(b.value)};_.mb(Li,Ki);_.k=Li.prototype;",
            "this.remove(b.value)};console.log('[probe] after-Ki-clear before-Li typeof-Li=' + typeof Li + ' typeof-Ki=' + typeof Ki);_.mb(Li,Ki);console.log('[probe] after-Li-mb typeof-Li-Ib=' + typeof Li.Ib);_.k=Li.prototype;console.log('[probe] after-Li-k typeof-k=' + typeof _.k);")
        .Replace(
            "_.k.isAvailable=function(){if(this.o===null){",
            "console.log('[probe] before-Li-isAvailable typeof-k=' + typeof _.k);_.k.isAvailable=function(){if(this.o===null){")
        .Replace(
            "}return this.o};\n_.k.set=function(a,b){Mi(this);try{",
            "}return this.o};console.log('[probe] after-Li-isAvailable');\n_.k.set=function(a,b){Mi(this);try{")
        .Replace(
            "throw\"Storage mechanism: Quota exceeded\";}};_.k.get=function(a){Mi(this);",
            "throw\"Storage mechanism: Quota exceeded\";}};console.log('[probe] after-Li-set');_.k.get=function(a){Mi(this);")
        .Replace(
            "return a};_.k.remove=function(a){Mi(this);this.j.removeItem(a)};",
            "return a};console.log('[probe] after-Li-get');_.k.remove=function(a){Mi(this);this.j.removeItem(a)};console.log('[probe] after-Li-remove');")
        .Replace(
            "_.k.Xc=function(a){Mi(this);var b=0,c=this.j,d=new _.vi;",
            "console.log('[probe] before-Li-Xc typeof-k=' + typeof _.k);_.k.Xc=function(a){Mi(this);var b=0,c=this.j,d=new _.vi;")
        .Replace(
            "return d};_.k.clear=function(){Mi(this);this.j.clear()};",
            "return d};console.log('[probe] after-Li-Xc');_.k.clear=function(){Mi(this);this.j.clear()};console.log('[probe] after-Li-clear');")
        .Replace(
            "_.k.key=function(a){Mi(this);return this.j.key(a)};_.mb(Ni,Li);",
            "_.k.key=function(a){Mi(this);return this.j.key(a)};console.log('[probe] after-Li-key before-Ni typeof-Ni=' + typeof Ni);_.mb(Ni,Li);")
        .Replace(
            "_.mb(Ni,Li);_.mb(Oi,Ki);Oi.prototype.set=function(a,b){",
            "_.mb(Ni,Li);console.log('[probe] after-Ni-mb typeof-Ni-Ib=' + typeof Ni.Ib + ' typeof-Oi=' + typeof Oi + ' typeof-Ki=' + typeof Ki);_.mb(Oi,Ki);console.log('[probe] after-Oi-mb typeof-Oi-Ib=' + typeof Oi.Ib);Oi.prototype.set=function(a,b){")
        .Replace(
            "this.o.set(this.j+a,b)};Oi.prototype.get=function(a){",
            "this.o.set(this.j+a,b)};console.log('[probe] after-Oi-set');Oi.prototype.get=function(a){")
        .Replace(
            "return this.o.get(this.j+a)};Oi.prototype.remove=function(a){",
            "return this.o.get(this.j+a)};console.log('[probe] after-Oi-get');Oi.prototype.remove=function(a){")
        .Replace(
            "this.o.remove(this.j+a)};Oi.prototype.Xc=function(a){",
            "this.o.remove(this.j+a)};console.log('[probe] after-Oi-remove');Oi.prototype.Xc=function(a){")
        .Replace(
            "return d};var Qi={},wba=typeof Uint8Array",
            "return d};console.log('[probe] after-Oi-Xc before-Qi');var Qi={},wba=typeof Uint8Array")
        .Replace(
            "typeof Int32Array!==\"undefined\";Qi.assign=function(a){",
            "typeof Int32Array!==\"undefined\";console.log('[probe] after-wba wba=' + wba + ' typeof-Uint8Array=' + typeof Uint8Array);Qi.assign=function(a){")
        .Replace(
            "return a};Qi.pn=function(a,b){",
            "return a};console.log('[probe] after-Qi-assign');Qi.pn=function(a,b){")
        .Replace(
            "a.length=b;return a};\nvar xba={sf:function(a,b,c,d,e){",
            "a.length=b;return a};console.log('[probe] after-Qi-pn');\nvar xba={sf:function(a,b,c,d,e){")
        .Replace(
            "}},yba={sf:function(a,b,c,d,e){",
            "}};console.log('[probe] after-xba');var yba={sf:function(a,b,c,d,e){")
        .Replace(
            "tp:function(a){return[].concat.apply([],a)}};\nQi.zA=function(){",
            "tp:function(a){return[].concat.apply([],a)}};console.log('[probe] after-yba');\nQi.zA=function(){")
        .Replace(
            "Qi.assign(Qi,yba))};Qi.zA();",
            "Qi.assign(Qi,yba))};console.log('[probe] before-Qi-zA typeof-Qi-assign=' + typeof Qi.assign);Qi.zA();console.log('[probe] after-Qi-zA typeof-Qi-nf=' + typeof Qi.nf);")
        .Replace(
            "var as=!0;try{new Uint8Array(1)}catch(a){as=!1};var Bj={};",
            "console.log('[probe] before-as');var as=!0;try{new Uint8Array(1)}catch(a){console.log('[probe] as-catch ' + (a && (a.name + ':' + a.message)));as=!1};console.log('[probe] after-as as=' + as);var Bj={};")
        .Replace(
            "Bj=function(a,b,c,d){var e=a&65535|0;",
            "console.log('[probe] before-Bj');Bj=function(a,b,c,d){var e=a&65535|0;")
        .Replace(
            "return e|a<<16|0};for(var Cj={},bs,cs=[],ds=0;ds<256;ds++){",
            "return e|a<<16|0};console.log('[probe] after-Bj before-Cj');for(var Cj={},bs,cs=[],ds=0;ds<256;ds++){")
        .Replace(
            "cs[ds]=bs}Cj=function(a,b,c,d){",
            "cs[ds]=bs}console.log('[probe] after-cs-loop');Cj=function(a,b,c,d){")
        .Replace(
            "return a^-1};var qj={};",
            "return a^-1};console.log('[probe] after-Cj');var qj={};")
        .Replace(
            "var qj={};qj={2:\"need dictionary\",1:\"stream end\",0:\"\",\"-1\":\"file error\",\"-2\":\"stream error\",\"-3\":\"data error\",\"-4\":\"insufficient memory\",\"-5\":\"buffer error\",\"-6\":\"incompatible version\"};",
            "var qj={};console.log('[probe] after-qj-empty');qj={2:\"need dictionary\",1:\"stream end\",0:\"\",\"-1\":\"file error\",\"-2\":\"stream error\",\"-3\":\"data error\",\"-4\":\"insufficient memory\",\"-5\":\"buffer error\",\"-6\":\"incompatible version\"};console.log('[probe] after-qj-map');")
        .Replace(
            "var fj=[0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2,3,3,3,3,4,4,4,4,5,5,5,5,0],ij=[0,0,0,0,1,1,2,2,3,3,4,4,5,5,6,6,7,7,8,8,9,9,10,10,11,11,12,12,13,13],Sj=[0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,2,3,7],uj=[16,17,18,0,8,7,9,6,10,5,11,4,12,3,13,2,14,1,15],vj=Array(576);",
            "console.log('[probe] before-static-arrays');var fj=[0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2,3,3,3,3,4,4,4,4,5,5,5,5,0],ij=[0,0,0,0,1,1,2,2,3,3,4,4,5,5,6,6,7,7,8,8,9,9,10,10,11,11,12,12,13,13],Sj=[0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,2,3,7],uj=[16,17,18,0,8,7,9,6,10,5,11,4,12,3,13,2,14,1,15],vj=Array(576);console.log('[probe] after-vj-array typeof-Si=' + typeof Si + ' vj-length=' + vj.length);")
        .Replace(
            "Si(vj);var wj=Array(60);Si(wj);var hj=Array(512);Si(hj);var ej=Array(256);Si(ej);var gj=Array(29);Si(gj);var jj=Array(30);Si(jj);var Pj,Qj,Rj,Oj=!1;var Kj;",
            "Si(vj);console.log('[probe] after-Si-vj');var wj=Array(60);console.log('[probe] after-wj-array');Si(wj);console.log('[probe] after-Si-wj');var hj=Array(512);console.log('[probe] after-hj-array');Si(hj);console.log('[probe] after-Si-hj');var ej=Array(256);console.log('[probe] after-ej-array');Si(ej);console.log('[probe] after-Si-ej');var gj=Array(29);console.log('[probe] after-gj-array');Si(gj);console.log('[probe] after-Si-gj');var jj=Array(30);console.log('[probe] after-jj-array');Si(jj);console.log('[probe] after-Si-jj');var Pj,Qj,Rj,Oj=!1;console.log('[probe] after-Pj-vars');var Kj;console.log('[probe] after-Kj-var');")
        .Replace(
            "32,128,256,Fj),new Ij(32,128,258,1024,Fj),new Ij(32,258,258,4096,Fj)];var Nj={};",
            "32,128,256,Fj),new Ij(32,128,258,1024,Fj),new Ij(32,258,258,4096,Fj)];console.log('[probe] after-Kj-array typeof-Mj=' + typeof Mj);var Nj={};")
        .Replace(
            "var Tj=Object.prototype.toString;\nMj.prototype.push=function(a,b){",
            "var Tj=Object.prototype.toString;console.log('[probe] before-Mj-push typeof-Mj=' + typeof Mj + ' typeof-Mj-proto=' + (typeof Mj === 'function' ? typeof Mj.prototype : 'no'));\nMj.prototype.push=function(a,b){")
        .Replace(
            "return!0};var uaa=new _.Wj(\"rawColdConfigGroup\");",
            "return!0};console.log('[probe] after-Mj-push');var uaa=new _.Wj(\"rawColdConfigGroup\");console.log('[probe] after-uaa');")
        .Replace(
            "var taa=new _.Wj(\"rawHotConfigGroup\");var gs,hs,is;",
            "var taa=new _.Wj(\"rawHotConfigGroup\");console.log('[probe] after-taa');var gs,hs,is;")
        .Replace(
            "_.Yj=(gs==null?void 0:(hs=gs.yt)==null?void 0:hs.config_)||(gs==null?void 0:(is=gs.ytcfg)==null?void 0:is.data_)||{};_.Ra(\"yt.config_\",_.Yj);",
            "console.log('[probe] before-Yj gs=' + typeof gs);_.Yj=(gs==null?void 0:(hs=gs.yt)==null?void 0:hs.config_)||(gs==null?void 0:(is=gs.ytcfg)==null?void 0:is.data_)||{};console.log('[probe] after-Yj');_.Ra(\"yt.config_\",_.Yj);console.log('[probe] after-Ra-yt-config');")
        .Replace(
            "var ck=[];var rk=/^[\\w.]*$/,kk={q:!0,search_query:!0},jk=String(ik);var sk=new function(){var a=window.document;this.j=window;this.o=a};",
            "var ck=[];console.log('[probe] after-ck');var rk=/^[\\w.]*$/,kk={q:!0,search_query:!0},jk=String(ik);console.log('[probe] before-sk typeof-window-document=' + typeof window.document);var sk=new function(){var a=window.document;this.j=window;this.o=a};console.log('[probe] after-sk');")
        .Replace(
            "_.Ra(\"yt.ads_.signals_.getAdSignalsString\",function(a){return lk(_.vk(a))});_.gb();navigator.userAgent.indexOf(\" (CrKey \" );var zba;",
            "console.log('[probe] before-adsignals');_.Ra(\"yt.ads_.signals_.getAdSignalsString\",function(a){return lk(_.vk(a))});console.log('[probe] after-adsignals');console.log('[probe] before-gb');_.gb();console.log('[probe] after-gb before-userAgent typeof-navigator=' + typeof navigator + ' typeof-userAgent=' + (typeof navigator === 'object' ? typeof navigator.userAgent : 'no'));navigator.userAgent.indexOf(\" (CrKey \" );console.log('[probe] after-userAgent-indexOf');var zba;")
        .Replace(
            "_.Aba=_.Ar?\"webkit\":dba?\"moz\":zr?\"ms\":cba?\"o\":\"\";_.Ra(\"ytDomDomGetNextId\",_.Sa(\"ytDomDomGetNextId\")||function(){return++zba});",
            "console.log('[probe] before-Aba');_.Aba=_.Ar?\"webkit\":dba?\"moz\":zr?\"ms\":cba?\"o\":\"\";console.log('[probe] after-Aba');_.Ra(\"ytDomDomGetNextId\",_.Sa(\"ytDomDomGetNextId\")||function(){return++zba});console.log('[probe] after-ytDomDomGetNextId');")
        .Replace(
            "_.ls=Wd(function(){var a=!1;try{var b=Object.defineProperty({},\"capture\",{get:function(){a=!0}});window.addEventListener(\"test\",null,b)}catch(c){}return a});var ms;",
            "console.log('[probe] before-ls-passive');_.ls=Wd(function(){console.log('[probe] ls-callback-enter');var a=!1;try{var b=Object.defineProperty({},\"capture\",{get:function(){a=!0}});console.log('[probe] ls-before-addEvent typeof-window-add=' + typeof window.addEventListener);window.addEventListener(\"test\",null,b);console.log('[probe] ls-after-addEvent')}catch(c){console.log('[probe] ls-catch ' + (c && (c.name + ':' + c.message)))}return a});console.log('[probe] after-ls-passive');var ms;")
        .Replace(
            "ms=window;_.xm=ms.ytcsi&&ms.ytcsi.now?ms.ytcsi.now:ms.performance&&ms.performance.timing&&ms.performance.now&&ms.performance.timing.navigationStart?function(){return ms.performance.timing.navigationStart+ms.performance.now()}:function(){return(new Date).getTime()};var xk=\"XMLHttpRequest\"in _.Qa?function(){return new XMLHttpRequest}:null;var ns=",
            "console.log('[probe] before-ms');ms=window;console.log('[probe] after-ms typeof-performance=' + typeof ms.performance + ' typeof-ytcsi=' + typeof ms.ytcsi);_.xm=ms.ytcsi&&ms.ytcsi.now?ms.ytcsi.now:ms.performance&&ms.performance.timing&&ms.performance.now&&ms.performance.timing.navigationStart?function(){return ms.performance.timing.navigationStart+ms.performance.now()}:function(){return(new Date).getTime()};console.log('[probe] after-xm');var xk=\"XMLHttpRequest\"in _.Qa?function(){return new XMLHttpRequest}:null;console.log('[probe] after-xk');var ns=")
        .Replace(
            "[].concat(_.ta(ns),[\"client_dev_set_cookie\"]);var Ik={",
            "console.log('[probe] before-ns-concat typeof-ta=' + typeof _.ta + ' ns-length=' + ns.length);[].concat(_.ta(ns),[\"client_dev_set_cookie\"]);console.log('[probe] after-ns-concat');var Ik={")
        .Replace(
            "},Xk=\"app debugcss debugjs expflag force_ad_params force_ad_encrypted force_viral_ad_response_params forced_experiments innertube_snapshots innertube_goldens internalcountrycode internalipoverride absolute_experiments conditional_experiments sbb sr_bns_address\".split(\" \" ).concat(_.ta(ns)),Tk=!1,Qk=Hk;",
            "};console.log('[probe] after-Ik');var Xk=\"app debugcss debugjs expflag force_ad_params force_ad_encrypted force_viral_ad_response_params forced_experiments innertube_snapshots innertube_goldens internalcountrycode internalipoverride absolute_experiments conditional_experiments sbb sr_bns_address\".split(\" \" ).concat(_.ta(ns));console.log('[probe] after-Xk');var Tk=!1,Qk=Hk;")
        .Replace(
            "_.mg=_.Ql();",
            "console.log('[probe] before-scheduler-instance');_.mg=_.Ql();console.log('[probe] after-scheduler-instance');")
        .Replace(
            "var Hs;",
            "console.log('[probe] before-Hs-var');var Hs;")
        .Replace(
            "aa=function(a){a=[\"object\"==typeof globalThis&&globalThis,a,\"object\"==typeof window&&window,\"object\"==typeof self&&self,\"object\"==typeof global&&global];",
            "console.log('[probe] before-aa');aa=function(a){a=[\"object\"==typeof globalThis&&globalThis,a,\"object\"==typeof window&&window,\"object\"==typeof self&&self,\"object\"==typeof global&&global];")
        .Replace(
            "_.A=function(a){return Ja(new _.Ia(new _.Ea(a)))};",
            "console.log('[probe] before-A');_.A=function(a){return Ja(new _.Ia(new _.Ea(a)))};console.log('[probe] after-A');")
        .Replace(
            "_.Ra=function(a,b,c){a=a.split(\".\");",
            "console.log('[probe] before-Ra');_.Ra=function(a,b,c){a=a.split(\".\");")
        .Replace(
            "Qb=function(a,b){b=b===void 0?document:b;",
            "console.log('[probe] before-Qb');Qb=function(a,b){b=b===void 0?document:b;")
        .Replace(
            "_.Qe=function(){!_.Le&&_.Oe&&_.Pe(_.Oe());return _.Le};",
            "console.log('[probe] before-Qe');_.Qe=function(){!_.Le&&_.Oe&&_.Pe(_.Oe());return _.Le};console.log('[probe] after-Qe');")
        .Replace(
            "ni=function(){this.J=null;",
            "console.log('[probe] before-ni');ni=function(){this.J=null;")
        .Replace(
            "oi=function(a,b){return new _.Mg(function(c,d){",
            "console.log('[probe] after-ni-before-oi');oi=function(a,b){return new _.Mg(function(c,d){")
        .Replace(
            "ti=function(){this.data=[];this.j=-1};",
            "console.log('[probe] before-ti');ti=function(){this.data=[];this.j=-1};console.log('[probe] after-ti');")
        .Replace(
            "yi=function(a){wi.call(this,function(){return a});this.v=a};_.Bi=function(){var a=this;",
            "console.log('[probe] before-Bi');yi=function(a){wi.call(this,function(){return a});this.v=a};_.Bi=function(){var a=this;")
        .Replace(
            "Ji=function(){};Ki=function(){};",
            "Ji=function(){};Ki=function(){};console.log('[probe] after-Ki');")
        .Replace(
            "ha(\"Promise.allSettled\",function(a){",
            "console.log('[probe] before-polyfills-end');ha(\"Promise.allSettled\",function(a){")
        .Replace(
            "_.Vj=function(a,b){b=b||{};",
            "console.log('[probe] before-Vj');_.Vj=function(a,b){b=b||{};")
        .Replace(
            "_.om=function(a){function b(e){",
            "console.log('[probe] before-om');_.om=function(a){function b(e){")
        .Replace(
            "Jn=function(){return\"INNERTUBE_API_KEY\"in _.Yj&&\"INNERTUBE_API_VERSION\"in _.Yj};",
            "console.log('[probe] before-Jn');Jn=function(){return\"INNERTUBE_API_KEY\"in _.Yj&&\"INNERTUBE_API_VERSION\"in _.Yj};console.log('[probe] after-Jn');")
        .Replace(
            "_.ar=function(a,b,c){if(!_.C(\"web_csi_action_sampling_enabled\")||!_.Hp(c).actionDisabled){",
            "console.log('[probe] before-ar-def');_.ar=function(a,b,c){console.log('[probe] ar-enter a=' + a);if(!_.C(\"web_csi_action_sampling_enabled\")||!_.Hp(c).actionDisabled){console.log('[probe] ar-after-sampling');")
        .Replace(
            "var d=_.Mp(c),e;if(e=_.C(\"web_csi_debug_sample_enabled\")&&d){",
            "var d=_.Mp(c),e;console.log('[probe] ar-after-Mp d=' + d);if(e=_.C(\"web_csi_debug_sample_enabled\")&&d){")
        .Replace(
            "if(!e){if(a[0]!==\"_\"&&(e=a,_.br.mark)){",
            "console.log('[probe] ar-before-not-e e=' + e);if(!e){console.log('[probe] ar-in-not-e');if(a[0]!==\"_\"&&(e=a,_.br.mark)){console.log('[probe] ar-before-mark-block');")
        .Replace(
            "try{_.br.mark(e,f)}catch(l){_.br.mark(e)}}e=_.Rp(c||\"\");",
            "try{console.log('[probe] ar-before-mark-call');_.br.mark(e,f);console.log('[probe] ar-after-mark-call')}catch(l){console.log('[probe] ar-mark-catch ' + (l && (l.name + ':' + l.message)));_.br.mark(e);console.log('[probe] ar-after-mark-catch-call')}}console.log('[probe] ar-before-Rp');e=_.Rp(c||\"\");console.log('[probe] ar-after-Rp');")
        .Replace(
            "e.tick[a]=b||(0,_.xm)();if(e.callback&&e.callback[a])",
            "console.log('[probe] ar-before-tick-set');e.tick[a]=b||(0,_.xm)();console.log('[probe] ar-after-tick-set');if(e.callback&&e.callback[a])")
        .Replace(
            "e=_.Kp(c);e.gelTicks&&(e.gelTicks[a]=!0);f=_.Jp(c);",
            "console.log('[probe] ar-before-Kp');e=_.Kp(c);console.log('[probe] ar-after-Kp');e.gelTicks&&(e.gelTicks[a]=!0);console.log('[probe] ar-after-gelTicks');f=_.Jp(c);console.log('[probe] ar-after-Jp');")
        .Replace(
            "e=b||(0,_.xm)();f[a]=e;f=_.Hp(c).cttAuthInfo;",
            "console.log('[probe] ar-before-time');e=b||(0,_.xm)();console.log('[probe] ar-after-time');f[a]=e;console.log('[probe] ar-after-f-set');f=_.Hp(c).cttAuthInfo;console.log('[probe] ar-after-ctt');")
        .Replace(
            ":Pq().tick(a,d,b,f);_.cr(c);return e}}};",
            ":(console.log('[probe] ar-before-Pq-tick'),Pq().tick(a,d,b,f),console.log('[probe] ar-after-Pq-tick'));console.log('[probe] ar-before-cr');_.cr(c);console.log('[probe] ar-after-cr return=' + e);return e}}};_.arMini=function(a,b,c){console.log('[probe] arMini-enter a=' + a);if(!_.C(\"web_csi_action_sampling_enabled\")||!_.Hp(c).actionDisabled){console.log('[probe] arMini-body');return 'body'}return 'skip'};console.log('[probe] after-ar-def');")
        .Replace(
            "ao=function(a,b,c,d){var e={startTime:(0,_.xm)(),ticks:{},infos:{}};",
            "console.log('[probe] before-ao');ao=function(a,b,c,d){var e={startTime:(0,_.xm)(),ticks:{},infos:{}};")
        .Replace(
            "na=typeof Object.create==\"function\"?Object.create:function(a){",
            "console.log('[probe] before-runtime-polyfills');na=typeof Object.create==\"function\"?Object.create:function(a){")
        .Replace(
            "ha(\"Symbol\",function(a){",
            "console.log('[probe] before-Symbol-polyfill');ha(\"Symbol\",function(a){")
        .Replace(
            "ha(\"WeakMap\",function(a){",
            "console.log('[probe] before-WeakMap-polyfill');ha(\"WeakMap\",function(a){")
        .Replace(
            "return b});\nha(\"Map\",function(a){",
            "return b});console.log('[probe] after-WeakMap-before-Map');\nha(\"Map\",function(a){console.log('[probe] map-start typeof a=' + typeof a);")
        .Replace(
            "function b(){var h={};return h.wd=h.next=h.head=h}",
            "function b(){console.log('[probe] map-b');var h={};return h.wd=h.next=h.head=h}")
        .Replace(
            "if(function(){if(!a||typeof a!=\"function\"||!a.prototype.entries||typeof Object.seal!=\"function\")return!1;try{var h=Object.seal({x:4}),l=new a(_.z([[h,\"s\"]]));",
            "console.log('[probe] map-before-native-test');if(function(){console.log('[probe] map-native-test-start');if(!a||typeof a!=\"function\"||!a.prototype.entries||typeof Object.seal!=\"function\")return!1;try{console.log('[probe] map-before-seal');var h=Object.seal({x:4});console.log('[probe] map-after-seal');var l=new a(_.z([[h,\"s\"]]));console.log('[probe] map-after-new-native');")
        .Replace(
            "catch(p){return!1}}())return a;var f=new WeakMap;e.prototype.set=function(h,l){",
            "catch(p){console.log('[probe] map-native-catch ' + (p && (p.name + ':' + p.message)));return!1}}())return a;console.log('[probe] map-before-polyfill-weakmap');var f=new WeakMap;console.log('[probe] map-after-polyfill-weakmap');e.prototype.set=function(h,l){")
        .Replace(
            "return this};e.prototype.delete=function(h){",
            "return this};console.log('[probe] map-after-set-proto');e.prototype.delete=function(h){")
        .Replace(
            "!0):!1};e.prototype.clear=function(){",
            "!0):!1};console.log('[probe] map-after-delete-proto');e.prototype.clear=function(){")
        .Replace(
            "this.size=0};e.prototype.has=function(h){",
            "this.size=0};console.log('[probe] map-after-clear-proto');e.prototype.has=function(h){")
        .Replace(
            "e.prototype.has=function(h){return!!d(this,h).entry};e.prototype.get=function(h){",
            "e.prototype.has=function(h){return!!d(this,h).entry};console.log('[probe] map-after-has-proto');e.prototype.get=function(h){")
        .Replace(
            "e.prototype.get=function(h){return(h=d(this,h).entry)&&h.value};e.prototype.entries=function(){",
            "e.prototype.get=function(h){return(h=d(this,h).entry)&&h.value};console.log('[probe] map-after-get-proto');e.prototype.entries=function(){")
        .Replace(
            "e.prototype.entries=function(){return c(this,function(h){return[h.key,h.value]})};e.prototype.keys=function(){",
            "e.prototype.entries=function(){return c(this,function(h){return[h.key,h.value]})};console.log('[probe] map-after-entries-proto');e.prototype.keys=function(){")
        .Replace(
            "e.prototype.values=function(){return c(this,function(h){return h.value})};\ne.prototype.forEach=function(h,l){",
            "e.prototype.values=function(){return c(this,function(h){return h.value})};console.log('[probe] map-after-values-proto');\ne.prototype.forEach=function(h,l){")
        .Replace(
            "e.prototype[Symbol.iterator]=e.prototype.entries;var g=0;return e});",
            "console.log('[probe] map-before-symbol-iterator');e.prototype[Symbol.iterator]=e.prototype.entries;console.log('[probe] map-after-symbol-iterator');var g=0;console.log('[probe] map-before-return-polyfill');return e});")
        .Replace(
            "ha(\"Set\",function(a){",
            "console.log('[probe] before-Set-polyfill');ha(\"Set\",function(a){")
        .Replace(
            "Hs=window;Hs.ytcsi&&(Hs.ytcsi.infoGel=_.gr,Hs.ytcsi.tick=_.hr);var Is;",
            "console.log('[probe] before-Hs');Hs=window;Hs.ytcsi&&(Hs.ytcsi.infoGel=_.gr,Hs.ytcsi.tick=_.hr);console.log('[probe] after-Hs');var Is;")
        .Replace(
            "_.Hba=Is.promise;(function(a){_.hr(\"mm_is\");var b=new ni;",
            "console.log('[probe] before-Hba');_.Hba=Is.promise;_.Hba.then(function(){console.log('[probe] Hba-resolved')}, function(e){console.log('[probe] Hba-rejected ' + (e && (e.name + ':' + e.message)))});console.log('[probe] after-Hba typeof=' + typeof _.Hba);console.log('[probe] before-Hba-iife');(function(a){console.log('[probe] Hba-iife-enter');_.hr(\"mm_is\");console.log('[probe] Hba-iife-after-hr');var b=new ni;console.log('[probe] Hba-iife-after-new-ni typeof-b=' + typeof b);")
        .Replace(
            "b.Mn($h.ERROR,function(c,d,e){_.ek(Error(\"Za`\"+d+\"`\"+e))})})(function(){Is.resolve()});",
            "b.Mn($h.ERROR,function(c,d,e){_.ek(Error(\"Za`\"+d+\"`\"+e))});console.log('[probe] Hba-iife-exit')})(function(){console.log('[probe] Hba-resolve-callback-enter');Is.resolve();console.log('[probe] Hba-resolve-callback-exit')});console.log('[probe] after-Hba-iife');")
        .Replace(
            "_.k.Vh=function(){this.j&&this.j.getId()==\"{base}\"&&this.oe()};_.k.Qa=function(a){",
            "_.k.Vh=function(){console.log('[probe] ni.Vh enter current=' + (this.j && this.j.getId ? this.j.getId() : 'none'));this.j&&this.j.getId()==\"{base}\"&&this.oe();console.log('[probe] ni.Vh exit current=' + (this.j && this.j.getId ? this.j.getId() : 'none'))};_.k.Qa=function(a){")
        .Replace(
            "_.k.oe=function(){if(this.j){var a=this.j.getId(),b=[];",
            "_.k.oe=function(){console.log('[probe] ni.oe enter current=' + (this.j && this.j.getId ? this.j.getId() : 'none'));if(this.j){var a=this.j.getId(),b=[];")
        .Replace(
            "this.ls(a)}};\n_.k.an=function(a){this.j||(",
            "this.ls(a);console.log('[probe] ni.oe exit loaded=' + a + ' current=' + (this.j && this.j.getId ? this.j.getId() : 'none'))}};\n_.k.an=function(a){console.log('[probe] ni.an enter current=' + (this.j && this.j.getId ? this.j.getId() : 'none'));this.j||(")
        .Replace(
            "df(this.j.o,a)};_.k.uA=function(){",
            "df(this.j.o,a);console.log('[probe] ni.an exit current=' + (this.j && this.j.getId ? this.j.getId() : 'none') + ' callbacks=' + this.j.o.length)};_.k.uA=function(){")
        .Replace(
            "_._ModuleManager_initialize=function(a,b){if(!_.Le){if(!_.Oe)return;_.Pe(_.Oe())}_.Le.Vh(a,b)};",
            "console.log('[probe] before-module-manager-init-def');_._ModuleManager_initialize=function(a,b){console.log('[probe] module-manager-init-call typeof-Le=' + typeof _.Le + ' graphPrefix=' + (typeof a === 'string' ? a.substring(0,32) : typeof a));if(!_.Le){if(!_.Oe)return;_.Pe(_.Oe())}_.Le.Vh(a,b);console.log('[probe] module-manager-init-done')};console.log('[probe] after-module-manager-init-def');")
        .Replace(
            "_._ModuleManager_initialize('root/",
            "console.log('[probe] before-module-manager-init-call');_._ModuleManager_initialize('root/")
        .Replace(
            "}catch(e){_._DumpException(e)}",
            "}catch(e){console.log('[probe] caught ' + (e && (e.name + ':' + e.message))); if (_._DumpException) _._DumpException(e); else throw e}")
printfn "instrumented wrapper=%b afterWeak=%b beforeMap=%b beforeSet=%b beforeHba=%b beforeHbaIife=%b afterHbaIife=%b moduleDef=%b moduleCall=%b" (script.Contains("[probe] wrapper-start")) (script.Contains("[probe] after-WeakMap-before-Map")) (script.Contains("[probe] before-Set-polyfill")) (script.Contains("[probe] before-Hs")) (script.Contains("[probe] before-Hba")) (script.Contains("[probe] before-Hba-iife")) (script.Contains("[probe] after-Hba-iife")) (script.Contains("[probe] before-module-manager-init-def")) (script.Contains("[probe] before-module-manager-init-call"))
printfn "instrumented mapAfterSet=%b mapAfterDelete=%b mapBeforeSymbol=%b" (script.Contains("[probe] map-after-set-proto")) (script.Contains("[probe] map-after-delete-proto")) (script.Contains("[probe] map-before-symbol-iterator"))
ignore (Js.Program.runPageScript """
if (typeof navigator === 'undefined') navigator = {};
navigator.userAgent = navigator.userAgent || 'Mozilla/5.0 BrowserBridge/0.1';
navigator.platform = navigator.platform || 'Linux x86_64';
navigator.language = navigator.language || 'en-US';
navigator.languages = navigator.languages || ['en-US'];
if (typeof window !== 'undefined') window.navigator = navigator;
""")
ignore (Js.Program.runPageScript script)
match Js.Runtime.Context.flushConsoleOutput() with
| Some output -> printf "%s" output
| None -> ()

let probe expr =
    let result = Js.Program.runPageScript expr
    let text =
        if result.IsString then Js.Runtime.LegacyManagedRuntime.valueToString result
        elif result.IsUndefined then "undefined"
        elif result.IsNull then "null"
        elif result.IsFunction then "function"
        elif result.IsObject then "object:" + Js.Runtime.LegacyManagedRuntime.valueToString result
        else sprintf "bits=0x%X" (uint64 result.Bits)
    printfn "%s => %s" expr text

probe "typeof default_base"
probe "typeof _"
probe "typeof window"
probe "typeof writeEmbed"
probe "typeof default_base !== 'undefined' && default_base ? typeof default_base._ModuleManager_initialize : 'no-base'"
probe "typeof default_base !== 'undefined' && default_base ? typeof default_base.hr : 'no-base'"
probe "typeof default_base !== 'undefined' && default_base ? typeof default_base.ar : 'no-base'"
probe "typeof default_base !== 'undefined' && default_base ? typeof default_base.fk : 'no-base'"
probe "(function(){try{default_base.hr('probe'); return 'ok'}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{default_base.ar('probe'); return 'ok'}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{default_base.fk(default_base.ar)('probe'); return 'ok'}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{default_base.C('web_csi_action_sampling_enabled'); return 'ok'}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{default_base.Hp(void 0); return 'ok'}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{default_base.Mp(void 0); return 'ok'}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{var x=!default_base.C('web_csi_action_sampling_enabled')||!default_base.Hp(void 0).actionDisabled; return x ? 'ok' : 'no'}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{var f=function(a,b,c){if(!default_base.C('web_csi_action_sampling_enabled')||!default_base.Hp(c).actionDisabled){return 'body'} return 'skip'}; return f('probe')}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{var f=function(a,b,c){console.log('[probe] mini-enter'); if(!default_base.C('web_csi_action_sampling_enabled')||!default_base.Hp(c).actionDisabled){console.log('[probe] mini-body'); return 'body'} return 'skip'}; return f('probe')}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{var f=function(a,b,c){if(!default_base.C('web_csi_action_sampling_enabled')){return 'first'} if(!default_base.Hp(c).actionDisabled){return 'second'} return 'skip'}; return f('probe')}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{return default_base.arMini('probe')}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{var a='probe'; return a[0] !== '_' ? 'ok' : 'bad'}catch(e){return 'caught:' + (e && e.name) + ':' + (e && e.message)}})()"
probe "(function(){try{var a='probe', e; if(a[0] !== '_' && (e=a, default_base.br.mark)){ return 'body:' + e } return 'skip:' + e}catch(ex){return 'caught:' + (ex && ex.name) + ':' + (ex && ex.message)}})()"
probe "(function(){try{var f=function(a){var e; if(a[0] !== '_' && (e=a, default_base.br.mark)){ return 'body:' + e } return 'skip:' + e}; return f('probe')}catch(ex){return 'caught:' + (ex && ex.name) + ':' + (ex && ex.message)}})()"
probe "typeof default_base !== 'undefined' && default_base ? typeof default_base.Hba : 'no-base'"
probe "typeof _ !== 'undefined' && _ ? typeof _.Hba : 'no-underscore'"
probe "typeof default_base !== 'undefined' && default_base && default_base.Hba ? typeof default_base.Hba.then : 'no-hba'"
probe "typeof _ !== 'undefined' && _ && _.Hba ? typeof _.Hba.then : 'no-hba'"
probe "typeof yt"
