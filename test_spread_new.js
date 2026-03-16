function Point(x, y) {
    console.log("args: " + x + "," + y);
    this.x = x;
    this.y = y;
}
var args = [10, 20];
var p = new Point(...args);
console.log("result: " + p.x + "," + p.y);

// Compare with normal call
var p2 = new Point(10, 20);
console.log("normal: " + p2.x + "," + p2.y);
