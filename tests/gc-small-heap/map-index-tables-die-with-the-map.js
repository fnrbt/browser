var pad='x'; for (var i=0;i<10;i++) pad=pad+pad; var t=0; for (var i=0;i<1000;i++){ var m=new Map(); for (var j=0;j<9;j++){ m.set(pad+i+'_'+j,j) } t+=m.get(pad+i+'_3') } log(t)
