function Point(x, y) {
  this.x = x;
  this.y = y;
}
Point.prototype.getX = function() {
  return this.x;
};
var p = new Point(3, 4);
console.log(p.getX());
