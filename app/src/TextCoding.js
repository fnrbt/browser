// TextEncoder / TextDecoder (UTF-8 only) for documents on the DOM ring. Installed only when
// the names are free. Other labels are accepted by TextDecoder only for UTF-8 aliases.
(function () {
  var hide = function (obj, name, value) {
    Object.defineProperty(obj, name, { value: value, writable: true, configurable: true, enumerable: false });
  };
  var getter = function (obj, name, fn) {
    Object.defineProperty(obj, name, { get: fn, configurable: true, enumerable: true });
  };
  var utf8 = function (str) {
    str = String(str);
    var out = [];
    for (var i = 0; i < str.length; i++) {
      var c = str.charCodeAt(i);
      if (c >= 0xD800 && c <= 0xDBFF && i + 1 < str.length) {
        var d = str.charCodeAt(i + 1);
        if (d >= 0xDC00 && d <= 0xDFFF) { c = 0x10000 + ((c - 0xD800) << 10) + (d - 0xDC00); i++; }
        else c = 0xFFFD;
      } else if (c >= 0xD800 && c <= 0xDFFF) c = 0xFFFD;
      if (c < 0x80) out.push(c);
      else if (c < 0x800) out.push(0xC0 | (c >> 6), 0x80 | (c & 63));
      else if (c < 0x10000) out.push(0xE0 | (c >> 12), 0x80 | ((c >> 6) & 63), 0x80 | (c & 63));
      else out.push(0xF0 | (c >> 18), 0x80 | ((c >> 12) & 63), 0x80 | ((c >> 6) & 63), 0x80 | (c & 63));
    }
    return out;
  };
  if (typeof globalThis.TextEncoder !== 'function') {
    var TextEncoder = function TextEncoder() {
      if (!(this instanceof TextEncoder)) throw new TypeError("Constructor TextEncoder requires 'new'");
    };
    getter(TextEncoder.prototype, 'encoding', function () { return 'utf-8'; });
    hide(TextEncoder.prototype, 'encode', function (input) {
      return new Uint8Array(utf8(input === undefined ? '' : input));
    });
    hide(TextEncoder.prototype, 'encodeInto', function (input, dest) {
      var str = String(input), read = 0, written = 0;
      for (var i = 0; i < str.length; i++) {
        var c = str.charCodeAt(i), units = 1;
        if (c >= 0xD800 && c <= 0xDBFF && i + 1 < str.length) {
          var d = str.charCodeAt(i + 1);
          if (d >= 0xDC00 && d <= 0xDFFF) units = 2;
        }
        var bytes = utf8(str.substr(i, units));
        if (written + bytes.length > dest.length) break;
        for (var k = 0; k < bytes.length; k++) dest[written++] = bytes[k];
        read += units; i += units - 1;
      }
      return { read: read, written: written };
    });
    hide(globalThis, 'TextEncoder', TextEncoder);
    if (typeof Symbol === 'function' && Symbol.toStringTag) Object.defineProperty(TextEncoder.prototype, Symbol.toStringTag, { value: 'TextEncoder', configurable: true });
  }
  if (typeof globalThis.TextDecoder !== 'function') {
    var labels = ['utf-8', 'utf8', 'unicode-1-1-utf-8'];
    var TextDecoder = function TextDecoder(label, options) {
      if (!(this instanceof TextDecoder)) throw new TypeError("Constructor TextDecoder requires 'new'");
      var l = label === undefined ? 'utf-8' : String(label).trim().toLowerCase();
      if (labels.indexOf(l) < 0) throw new RangeError("The encoding label provided ('" + label + "') is invalid.");
      options = options || {};
      hide(this, '_fatal', !!options.fatal);
      hide(this, '_ignoreBOM', !!options.ignoreBOM);
    };
    getter(TextDecoder.prototype, 'encoding', function () { return 'utf-8'; });
    getter(TextDecoder.prototype, 'fatal', function () { return this._fatal; });
    getter(TextDecoder.prototype, 'ignoreBOM', function () { return this._ignoreBOM; });
    hide(TextDecoder.prototype, 'decode', function (input) {
      if (input === undefined || input === null) return '';
      var bytes;
      if (input instanceof ArrayBuffer) bytes = new Uint8Array(input);
      else if (ArrayBuffer.isView(input)) bytes = new Uint8Array(input.buffer, input.byteOffset, input.byteLength);
      else throw new TypeError("The provided value is not of type '(ArrayBuffer or ArrayBufferView)'");
      var fatal = this._fatal, out = '', chunk = [];
      var bad = function () {
        if (fatal) throw new TypeError('The encoded data was not valid for encoding utf-8');
        return 0xFFFD;
      };
      var i = 0, n = bytes.length;
      if (!this._ignoreBOM && n >= 3 && bytes[0] === 0xEF && bytes[1] === 0xBB && bytes[2] === 0xBF) i = 3;
      while (i < n) {
        var b = bytes[i], cp, need = 0, min = 0;
        if (b < 0x80) { cp = b; }
        else if (b >= 0xC2 && b <= 0xDF) { cp = b & 31; need = 1; min = 0x80; }
        else if (b >= 0xE0 && b <= 0xEF) { cp = b & 15; need = 2; min = 0x800; }
        else if (b >= 0xF0 && b <= 0xF4) { cp = b & 7; need = 3; min = 0x10000; }
        else { cp = bad(); i++; chunk.push(cp); continue; }
        var j = 1;
        for (; j <= need; j++) {
          var c = bytes[i + j];
          if (i + j >= n || (c & 0xC0) !== 0x80) break;
          cp = (cp << 6) | (c & 63);
        }
        if (j <= need || cp < min || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF)) {
          cp = bad(); i += Math.max(1, j);
        } else i += need + 1;
        if (cp >= 0x10000) { cp -= 0x10000; chunk.push(0xD800 + (cp >> 10), 0xDC00 + (cp & 1023)); }
        else chunk.push(cp);
        if (chunk.length >= 4096) { out += String.fromCharCode.apply(null, chunk); chunk = []; }
      }
      return out + String.fromCharCode.apply(null, chunk);
    });
    hide(globalThis, 'TextDecoder', TextDecoder);
  }
})();
