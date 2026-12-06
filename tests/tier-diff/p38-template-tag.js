function t(s){ return s } var a=t`x`, b=t`x`; function g(){ return t`y` } log([a===b, g()===g(), Object.isFrozen(a), a.raw[0]].join())
