var p={get g(){return this.v}}; var o=Object.create(p); o.v=4; var k="g"; log([o.g,o[k]].join())
