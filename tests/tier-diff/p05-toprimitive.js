var o={[Symbol.toPrimitive](h){return h}}; var d=new Date(0); log([o+"", `${o}`, +{[Symbol.toPrimitive](){return 7}}, d+1===String(d)+"1", o*1].join())
