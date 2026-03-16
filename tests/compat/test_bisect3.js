function Point(x, y) {
  this.x = x;
  this.y = y;
}
Point.prototype.dist = function() {
  return this.x * this.x + this.y * this.y;
};
var p = new Point(3, 4);
console.log(p.dist());
console.log(p.x);
