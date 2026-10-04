var keep=[]; for(var i=0;i<4000;i++){ keep.push({a:i,b:[i,i+1],c:'s'+i}) } var n=0; for(var r=0;r<40;r++){ for(var j=0;j<20000;j++){ var t={j:j}; n+=t.j&1 } } log(keep.length+':'+keep[3999].c+':'+n)
