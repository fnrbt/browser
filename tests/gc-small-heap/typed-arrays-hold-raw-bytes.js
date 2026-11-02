// A typed array's storage is raw bytes, not references. Storage of 65535 elements or more is a
// "large" array whose length word the collector reads: the buffers here are above that size, are
// promoted, and are written with values that look like heap offsets (multiples of 8, the shape of
// a compressed reference) while young objects are stored into old holders around them. The
// objects allocated right after each buffer (the witnesses) must survive every collection
// unchanged, and every byte must read back.
function churn(n){ var last=null; for(var i=0;i<n;i++){ last={i:i,pad:[i,i,i]} } return last }
var bad=0;
var u8=new Uint8Array(66000);
var w1=[{tag:'after-u8',v:1},{tag:'after-u8',v:2}];
var u16=new Uint16Array(12000);
var w2=[{tag:'after-u16',v:3}];
var u32=new Uint32Array(8000);
var w3=[{tag:'after-u32',v:4}];
var holders=[]; for(var k=0;k<50;k++) holders.push({young:null,k:k});
churn(60000);                              // buffers, witnesses and holders are old now
for(var round=0;round<8;round++){
  for(var i=0;i<u8.length;i++) u8[i]=(i*8+round)&0xF8;           // low three bits clear
  for(var i=0;i<u16.length;i++) u16[i]=(i*8+0x4200+round*8)&0xFFF8;    // offsets with the low bits clear
  for(var i=0;i<u32.length;i++) u32[i]=(i*8+0x40000+round*8)>>>0;     // offsets into the heap
  for(var j=0;j<holders.length;j++) holders[j].young={v:round+j};     // old-to-young stores
  churn(30000);
  // Promoted data that dies again: old space fills, so full collections run with the buffers live
  // (a store into a typed array marks no card, only a full collection reads the whole buffer).
  var keep=[]; for(var i=0;i<5000;i++) keep.push({i:i,pad:[i,i]});
  churn(20000); keep=null;
  for(var i=0;i<u8.length;i++) if(u8[i]!==((i*8+round)&0xF8)) bad++;
  for(var i=0;i<u32.length;i++) if(u32[i]!==((i*8+0x40000+round*8)>>>0)) bad++;
  for(var i=0;i<u16.length;i++) if(u16[i]!==((i*8+0x4200+round*8)&0xFFF8)) bad++;
  for(var j=0;j<holders.length;j++) if(holders[j].young.v!==round+j) bad++;
  if(w1[0].v!==1||w1[1].v!==2||w1[1].tag!=='after-u8'||w2[0].v!==3||w2[0].tag!=='after-u16'||w3[0].v!==4||w3[0].tag!=='after-u32') bad++;
}
log(bad)
