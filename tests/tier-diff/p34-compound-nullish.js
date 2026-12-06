var r=[]; try{ var u; u.x += 1 }catch(e){ r.push(e.name) } var o={a:null}; o.a ??= 5; o.b ||= 6; o.c &&= 7; r.push(o.a, o.b, o.c); log(r.join())
