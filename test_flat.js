var nested = [1, [2, 3], [4, [5, 6]]];
console.log("flat(): " + JSON.stringify(nested.flat()));
console.log("flat(2): " + JSON.stringify(nested.flat(2)));
console.log("flat(Infinity): " + JSON.stringify(nested.flat(Infinity)));
