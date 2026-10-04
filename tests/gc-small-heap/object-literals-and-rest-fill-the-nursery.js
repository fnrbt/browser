function r(a,...rest){ return rest.length+a } var n=0; var keep={k:1}; for(var i=0;i<60000;i++){ var o={}; var p={a:i,b:keep}; n+=r(1,o,p,i)+p.b.k } log(n)
