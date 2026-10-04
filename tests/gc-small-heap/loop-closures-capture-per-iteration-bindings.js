var fs=[]; var n=0; for(let i=0;i<120000;i++){ var g=function(){ return i }; if(i%30000==0) fs.push(g); n+=g()&1 } log(n+':'+fs.map(function(f){return f()}).join(','))
