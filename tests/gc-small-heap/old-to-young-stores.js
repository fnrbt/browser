// Every kind of store into an object that has survived a collection (it is in old space),
// of a value allocated after it: a named property, a new property, an array element, a
// variable in a closure's environment, a global, and pushes that relocate an old array
// (its old copy becomes a forwarding stub in old space). Each is read back after more collections.
function fill(n){ var last=null; for(var i=0;i<n;i++){ last={i:i,pad:[i,i,i]} } return last }
var olds=[]; var envs=[];
for(var k=0;k<200;k++){
  (function(k){ var cell=null; olds.push({named:null,arr:[0,0,0,0],grow:[1],k:k});
    envs.push({set:function(v){ cell=v },get:function(){ return cell }}) })(k)
}
fill(120000);                       // holders, arrays and environments are old now
var glob=null; var bad=0;
for(var round=0;round<30;round++){
  for(var j=0;j<olds.length;j++){
    var o=olds[j];
    o.named={v:round+j};
    o['extra'+(j%8)]={v:round-j};
    o.arr[j%4]={v:round*j};
    envs[j].set({v:round+1});
    glob={v:round};
    o.grow.push({v:round});
  }
  fill(40000);
  for(var j=0;j<olds.length;j++){
    var o=olds[j];
    if(o.named.v!==round+j) bad++;
    if(o['extra'+(j%8)].v!==round-j) bad++;
    if(o.arr[j%4].v!==round*j) bad++;
    if(envs[j].get().v!==round+1) bad++;
    if(o.grow.length!==round+2||o.grow[round+1].v!==round) bad++;
  }
  if(glob.v!==round) bad++;
}
log(bad)
