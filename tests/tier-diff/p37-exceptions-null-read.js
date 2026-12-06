var r=[]; try{ null.x }catch(e){ r.push(e.name) } try{ undefined[0] }catch(e){ r.push(e.name) } log(r.join())
