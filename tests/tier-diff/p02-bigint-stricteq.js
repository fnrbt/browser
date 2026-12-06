var a=5n, b=5n; var r=[a===b, a!==b, -a === -b]; switch(a){case 5n: r.push("hit"); break; default: r.push("miss")} log(r.join())
