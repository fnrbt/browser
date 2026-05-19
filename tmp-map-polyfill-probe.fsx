#r "js/bin/Debug/net10.0/Js.dll"

let code = """
var _ = {};
_.z = function(a) { return a[Symbol.iterator](); };
var wa = function(a, b) { return Object.prototype.hasOwnProperty.call(a, b); };
var Ka = function(a) { return { next: a }; };
var la = Object.defineProperty;
var ha = function(name, callback) {
  console.log('ha ' + name + ' before');
  var parts = name.split('.');
  var owner = globalThis;
  for (var i = 0; i < parts.length - 1; i++) owner = owner[parts[i]];
  owner[parts[parts.length - 1]] = callback(owner[parts[parts.length - 1]]);
  console.log('ha ' + name + ' after');
};
ha("Map",function(a){console.log('map-start typeof a=' + typeof a);function b(){console.log('map-b');var h={};return h.wd=h.next=h.head=h}function c(h,l){var m=h[1];return Ka(function(){if(m){for(;m.head!=h[1];)m=m.wd;for(;m.next!=m.head;)return m=m.next,{done:!1,value:l(m)};m=null}return{done:!0,value:void 0}})}function d(h,l){var m=l&&typeof l;m=="object"||m=="function"?f.has(l)?m=f.get(l):(m=""+ ++g,f.set(l,m)):m="p_"+l;var n=h[0][m];if(n&&wa(h[0],m))for(h=0;h<n.length;h++){var p=n[h];if(l!==l&&p.key!==p.key||l===p.key)return{id:m,list:n,index:h,entry:p}}return{id:m,list:n,index:-1,entry:void 0}}function e(h){this[0]={};this[1]=b();this.size=0;if(h){h=_.z(h);for(var l;!(l=h.next()).done;)l=l.value,this.set(l[0],l[1])}}console.log('map-before-native-test');if(function(){if(!a||typeof a!="function"||!a.prototype.entries||typeof Object.seal!="function")return!1;try{var h=Object.seal({x:4}),l=new a(_.z([[h,"s"]]));if(l.get(h)!="s"||l.size!=1||l.get({x:4})||l.set({x:4},"t")!=l||l.size!=2)return!1;var m=l.entries(),n=m.next();if(n.done||n.value[0]!=h||n.value[1]!="s")return!1;n=m.next();return n.done||n.value[0].x!=4||n.value[1]!="t"||!m.next().done?!1:!0}catch(p){console.log('native-catch ' + p);return!1}}())return a;console.log('before weakmap');var f=new WeakMap;console.log('after weakmap');e.prototype.set=function(h,l){h=h===0?0:h;var m=d(this,h);m.list||(m.list=this[0][m.id]=[]);m.entry?m.entry.value=l:(m.entry={next:this[1],wd:this[1].wd,head:this[1],key:h,value:l},m.list.push(m.entry),this[1].wd.next=m.entry,this[1].wd=m.entry,this.size++);return this};console.log('after set proto');e.prototype.delete=function(h){h=d(this,h);return h.entry&&h.list?(h.list.splice(h.index,1),h.list.length||delete this[0][h.id],h.entry.wd.next=h.entry.next,h.entry.next.wd=h.entry.wd,h.entry.head=null,this.size--,!0):!1};console.log('after delete proto');e.prototype.clear=function(){this[0]={};this[1]=this[1].wd=b();this.size=0};console.log('after clear proto');e.prototype.has=function(h){return!!d(this,h).entry};console.log('after has proto');e.prototype.get=function(h){return(h=d(this,h).entry)&&h.value};console.log('after get proto');e.prototype.entries=function(){return c(this,function(h){return[h.key,h.value]})};console.log('after entries proto');e.prototype.keys=function(){return c(this,function(h){return h.key})};e.prototype.values=function(){return c(this,function(h){return h.value})};console.log('after values proto');e.prototype.forEach=function(h,l){for(var m=this.entries(),n;!(n=m.next()).done;)n=n.value,h.call(l,n[1],n[0],this)};console.log('after forEach proto');e.prototype[Symbol.iterator]=e.prototype.entries;console.log('after symbol iterator');var g=0;return e});
var m = new Map([[{a:1}, 2]]);
console.log('final ' + m.size);
typeof Map;
"""

ignore (Js.Program.runPageScript code)
match Js.Runtime.Context.flushConsoleOutput() with
| Some output -> printf "%s" output
| None -> ()
