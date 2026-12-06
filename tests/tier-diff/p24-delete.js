var o={a:1}; var r=[delete o.a, "a" in o]; var k="b"; o.b=2; r.push(delete o[k], "b" in o); log(r.join())
