var r=[]; function t(){r.push("t"); return {}} function c(){r.push("c"); return 1} t().x = c(); function k(){r.push("k"); return "x"} t()[k()] = c(); log(r.join())
