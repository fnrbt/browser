var o={x:1, y:2, [Symbol.unscopables]:{y:true}}; var y=9; with(o){ log([x,y].join()) }
