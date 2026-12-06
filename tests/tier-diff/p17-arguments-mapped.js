function f(a){arguments[0]=2; return a} function g(a){ a=3; return arguments[0]} log([f(1), g(1)].join())
