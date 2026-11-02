var n=12000; for (var i=0;i<n;i++){ globalThis['g'+i]=i } var s=0; for (var i=0;i<n;i+=1000){ s+=globalThis['g'+i] } var u=''; for (var k=0;k<20000;k++){ u='k'+k } log(s+':'+u)
