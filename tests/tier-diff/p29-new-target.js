function F(){ return new.target===F } log([new F(), F()].join())
