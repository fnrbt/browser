// ES Module utility file
export function add(a, b) { return a + b; }
export function multiply(a, b) { return a * b; }
export const PI = 3.14159;
export function metadata() { return import.meta; }

export class Vector {
  constructor(x, y) { this.x = x; this.y = y; }
  magnitude() { return Math.sqrt(this.x * this.x + this.y * this.y); }
  add(other) { return new Vector(this.x + other.x, this.y + other.y); }
}

export default function greet(name) {
  return "Hello, " + name + "!";
}
