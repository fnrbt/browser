var s=Symbol("q"); var r=[]; try{ ""+s; r.push("no") }catch(e){ r.push(e.name) } try{ s*2; r.push("no") }catch(e){ r.push(e.name) } try{ +s; r.push("no") }catch(e){ r.push(e.name) } log(r.join())
