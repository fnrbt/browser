var f; var n=0; for(var i=0;i<300000;i++){ f=function(){ return i }; n++ } log(n+':'+typeof f)
