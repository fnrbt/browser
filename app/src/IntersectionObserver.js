// IntersectionObserver for documents on the DOM ring (the VM document mode has its own,
// sampled from layout). Each observed element is reported once after observe() and again
// whenever its intersection with the viewport changes, checked on scroll / resize and on a
// slow timer; the geometry comes from getBoundingClientRect.
(function () {
  if (typeof globalThis.IntersectionObserver === 'function') return;
  var hide = function (obj, name, value) {
    Object.defineProperty(obj, name, { value: value, writable: true, configurable: true, enumerable: false });
  };
  var observers = [];
  var scheduled = false;
  var now = function () {
    return (typeof performance !== 'undefined' && performance.now) ? performance.now() : Date.now();
  };
  var viewport = function () {
    var w = globalThis.innerWidth || (document.documentElement && document.documentElement.clientWidth) || 0;
    var h = globalThis.innerHeight || (document.documentElement && document.documentElement.clientHeight) || 0;
    return { x: 0, y: 0, top: 0, left: 0, width: w, height: h, right: w, bottom: h };
  };
  var rectOf = function (el) {
    try {
      var r = el.getBoundingClientRect();
      return { x: r.left, y: r.top, top: r.top, left: r.left, width: r.width, height: r.height, right: r.left + r.width, bottom: r.top + r.height };
    } catch (_) {
      return { x: 0, y: 0, top: 0, left: 0, width: 0, height: 0, right: 0, bottom: 0 };
    }
  };
  var entryFor = function (el, root) {
    var b = rectOf(el);
    var left = Math.max(b.left, root.left), top = Math.max(b.top, root.top);
    var right = Math.min(b.right, root.right), bottom = Math.min(b.bottom, root.bottom);
    var w = Math.max(0, right - left), h = Math.max(0, bottom - top);
    var intersecting = right >= left && bottom >= top && (w > 0 || h > 0 || (b.width === 0 && b.height === 0 && left <= right && top <= bottom));
    var area = b.width * b.height;
    var ratio = intersecting ? (area > 0 ? (w * h) / area : 1) : 0;
    return {
      target: el, time: now(), rootBounds: root, boundingClientRect: b,
      intersectionRect: { x: left, y: top, top: top, left: left, width: w, height: h, right: left + w, bottom: top + h },
      isIntersecting: intersecting, isVisible: intersecting, intersectionRatio: ratio
    };
  };
  var check = function () {
    scheduled = false;
    var root = viewport();
    for (var i = 0; i < observers.length; i++) {
      var o = observers[i];
      var changed = [];
      for (var j = 0; j < o._targets.length; j++) {
        var t = o._targets[j];
        var e = entryFor(t.el, root);
        if (t.last === undefined || t.last !== e.isIntersecting) {
          t.last = e.isIntersecting;
          changed.push(e);
        }
      }
      if (changed.length) {
        try { o._callback.call(o, changed, o); }
        catch (err) { if (typeof reportError === 'function') reportError(err); }
      }
    }
  };
  var schedule = function () {
    if (!scheduled) { scheduled = true; setTimeout(check, 0); }
  };
  function IntersectionObserver(callback, options) {
    if (!(this instanceof IntersectionObserver)) throw new TypeError("Constructor IntersectionObserver requires 'new'");
    if (typeof callback !== 'function') throw new TypeError('IntersectionObserver callback must be callable');
    options = options || {};
    var thresholds = options.threshold === undefined ? [0] : [].concat(options.threshold);
    hide(this, '_callback', callback);
    hide(this, '_targets', []);
    Object.defineProperty(this, 'root', { value: options.root || null, enumerable: true });
    Object.defineProperty(this, 'rootMargin', { value: options.rootMargin || '0px 0px 0px 0px', enumerable: true });
    Object.defineProperty(this, 'thresholds', { value: Object.freeze(thresholds.slice().sort()), enumerable: true });
  }
  hide(IntersectionObserver.prototype, 'observe', function (el) {
    if (!el || typeof el !== 'object') throw new TypeError("IntersectionObserver.observe requires an Element");
    for (var i = 0; i < this._targets.length; i++) if (this._targets[i].el === el) return;
    this._targets.push({ el: el, last: undefined });
    if (observers.indexOf(this) < 0) observers.push(this);
    schedule();
  });
  hide(IntersectionObserver.prototype, 'unobserve', function (el) {
    this._targets = this._targets.filter(function (t) { return t.el !== el; });
  });
  hide(IntersectionObserver.prototype, 'disconnect', function () {
    this._targets.length = 0;
    var i = observers.indexOf(this);
    if (i >= 0) observers.splice(i, 1);
  });
  hide(IntersectionObserver.prototype, 'takeRecords', function () { return []; });
  hide(globalThis, 'IntersectionObserver', IntersectionObserver);
  addEventListener('scroll', schedule, true);
  addEventListener('resize', schedule);
  setInterval(function () { if (observers.length) schedule(); }, 500);
})();
