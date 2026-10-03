function mk(i){ return {v:i}; }
var bad = 0, badc = 0;
for (var k=0;k<300000;k++){
  var arr=[];
  arr.push(mk(1),mk(2),mk(3),mk(4),mk(5),mk(6),mk(7),mk(8),mk(9),mk(10),mk(11),mk(12));
  for (var j=0;j<12;j++) { var e = arr[j]; if (!e || e.v!==j+1) bad++; }
}
log('push-bad=' + bad);
for (var k=0;k<100000;k++){
  var r=[].concat([mk(1),mk(2),mk(3)],[mk(4),mk(5)],mk(6),[mk(7)],mk(8));
  for (var j=0;j<8;j++) { var e = r[j]; if (!e || e.v!==j+1) badc++; }
}
log('concat-bad=' + badc);
