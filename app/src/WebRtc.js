// Full W3C WebRTC + MediaDevices + HTMLMediaElement.srcObject runtime.
// Backed synchronously/asynchronously by __browserRtcRpc, __browserRtcTakeEvent,
// and __browserRtcDispatch installed by BrowserWebRtcRuntime / BrowserDomBridge.
(function () {
  var g = typeof globalThis !== 'undefined' ? globalThis : window;
  if (typeof g.__browserRtcRpc !== 'function' || typeof g.__browserRtcTakeEvent !== 'function') {
    return;
  }

  var hide = function (obj, name, value) {
    Object.defineProperty(obj, name, {
      value: value,
      writable: true,
      configurable: true,
      enumerable: false
    });
  };

  var rpc = function (pcId, op, arg) {
    var raw = g.__browserRtcRpc(pcId | 0, String(op), JSON.stringify(arg || {}));
    if (!raw) return { ok: false, error: 'Empty RPC response' };
    try {
      return JSON.parse(raw);
    } catch (e) {
      return { ok: false, error: String(e) };
    }
  };

  // --- Pure-JS Base64 encode/decode (zero dependency on btoa/atob) ---
  var B64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
  var b64Lookup = null;
  var getB64Lookup = function () {
    if (!b64Lookup) {
      b64Lookup = {};
      for (var i = 0; i < B64.length; i++) b64Lookup[B64.charAt(i)] = i;
    }
    return b64Lookup;
  };

  var bytesToBase64 = function (u8) {
    var out = '';
    var i = 0;
    var len = u8.length;
    while (i < len) {
      var a = u8[i++];
      var hasB = i < len;
      var b = hasB ? u8[i++] : 0;
      var hasC = i < len;
      var c = hasC ? u8[i++] : 0;
      var n = (a << 16) | (b << 8) | c;
      out += B64.charAt((n >> 18) & 63);
      out += B64.charAt((n >> 12) & 63);
      out += hasB ? B64.charAt((n >> 6) & 63) : '=';
      out += hasC ? B64.charAt(n & 63) : '=';
    }
    return out;
  };

  var base64ToUint8Array = function (b64) {
    var map = getB64Lookup();
    var s = String(b64 || '').replace(/[^A-Za-z0-9+/=]/g, '');
    var pad = 0;
    if (s.length >= 2 && s.charAt(s.length - 1) === '=') {
      pad++;
      if (s.charAt(s.length - 2) === '=') pad++;
    }
    var byteLen = ((s.length >> 2) * 3) - pad;
    if (byteLen < 0) byteLen = 0;
    var out = new Uint8Array(byteLen);
    var p = 0;
    for (var i = 0; i < s.length; i += 4) {
      var c0 = map[s.charAt(i)] || 0;
      var c1 = map[s.charAt(i + 1)] || 0;
      var c2 = s.charAt(i + 2) === '=' ? 0 : (map[s.charAt(i + 2)] || 0);
      var c3 = s.charAt(i + 3) === '=' ? 0 : (map[s.charAt(i + 3)] || 0);
      var n = (c0 << 18) | (c1 << 12) | (c2 << 6) | c3;
      if (p < byteLen) out[p++] = (n >> 16) & 255;
      if (p < byteLen) out[p++] = (n >> 8) & 255;
      if (p < byteLen) out[p++] = n & 255;
    }
    return out;
  };

  // --- Lightweight EventTarget mixin ---
  var initEmitter = function (target) {
    hide(target, '_listeners', {});
  };

  var addEv = function (target, type, fn) {
    if (typeof fn !== 'function') return;
    if (!target._listeners) initEmitter(target);
    var list = target._listeners[type];
    if (!list) {
      list = [];
      target._listeners[type] = list;
    }
    if (list.indexOf(fn) < 0) list.push(fn);
  };

  var removeEv = function (target, type, fn) {
    if (!target._listeners) return;
    var list = target._listeners[type];
    if (!list) return;
    var idx = list.indexOf(fn);
    if (idx >= 0) list.splice(idx, 1);
  };

  var makeEvent = function (type, props) {
    var ev;
    if (typeof g.Event === 'function') {
      try {
        ev = new g.Event(type);
      } catch (_e) {
        ev = { type: type };
      }
    } else {
      ev = { type: type };
    }
    if (props) {
      for (var k in props) {
        if (Object.prototype.hasOwnProperty.call(props, k)) {
          ev[k] = props[k];
        }
      }
    }
    return ev;
  };

  var dispatchEv = function (target, ev) {
    if (!ev || !ev.type) return true;
    try { ev.target = target; ev.currentTarget = target; } catch (_e) {}
    var prop = target['on' + ev.type];
    if (typeof prop === 'function') {
      try { prop.call(target, ev); } catch (e) { if (g.console && console.error) console.error(e); }
    }
    var list = target._listeners && target._listeners[ev.type];
    if (list && list.length) {
      var snap = list.slice();
      for (var i = 0; i < snap.length; i++) {
        try { snap[i].call(target, ev); } catch (e) { if (g.console && console.error) console.error(e); }
      }
    }
    return true;
  };

  // --- RTCSessionDescription & RTCIceCandidate ---
  var RTCSessionDescription = function RTCSessionDescription(init) {
    init = init || {};
    this.type = init.type ? String(init.type) : 'offer';
    this.sdp = init.sdp ? String(init.sdp) : '';
  };
  RTCSessionDescription.prototype.toJSON = function () {
    return { type: this.type, sdp: this.sdp };
  };

  var RTCIceCandidate = function RTCIceCandidate(init) {
    if (init === undefined || init === null) init = {};
    this.candidate = init.candidate !== undefined && init.candidate !== null ? String(init.candidate) : '';
    this.sdpMid = init.sdpMid !== undefined && init.sdpMid !== null ? String(init.sdpMid) : null;
    this.sdpMLineIndex = typeof init.sdpMLineIndex === 'number' ? init.sdpMLineIndex : null;
    this.usernameFragment = init.usernameFragment !== undefined && init.usernameFragment !== null ? String(init.usernameFragment) : null;
  };
  RTCIceCandidate.prototype.toJSON = function () {
    return {
      candidate: this.candidate,
      sdpMid: this.sdpMid,
      sdpMLineIndex: this.sdpMLineIndex,
      usernameFragment: this.usernameFragment
    };
  };

  // --- MediaStreamTrack & MediaStream ---
  var trackCounter = 0;
  var streamCounter = 0;

  var MediaStreamTrack = function MediaStreamTrack(info) {
    info = info || {};
    initEmitter(this);
    this.id = info.id ? String(info.id) : ('track-' + (++trackCounter));
    this.kind = info.kind === 'audio' ? 'audio' : 'video';
    this.label = info.label ? String(info.label) : (this.kind === 'audio' ? 'Audio Track' : 'Video Track');
    this.readyState = info.readyState || 'live';
    this.muted = false;
    this.onended = null;
    this.onmute = null;
    this.onunmute = null;
    hide(this, '_enabled', info.enabled !== false);
  };
  Object.defineProperty(MediaStreamTrack.prototype, 'enabled', {
    get: function () { return !!this._enabled; },
    set: function (v) {
      var b = !!v;
      this._enabled = b;
      rpc(0, 'setTrackEnabled', { trackId: this.id, enabled: b });
    },
    configurable: true,
    enumerable: true
  });
  MediaStreamTrack.prototype.stop = function () {
    if (this.readyState === 'ended') return;
    this.readyState = 'ended';
    rpc(0, 'stopTrack', { trackId: this.id });
    dispatchEv(this, makeEvent('ended'));
  };
  MediaStreamTrack.prototype.clone = function () {
    return new MediaStreamTrack({
      id: this.id + '-clone-' + (++trackCounter),
      kind: this.kind,
      label: this.label,
      enabled: this.enabled,
      readyState: this.readyState
    });
  };
  MediaStreamTrack.prototype.getSettings = function () {
    if (this.kind === 'video') return { width: 320, height: 240, frameRate: 15 };
    return { sampleRate: 48000, channelCount: 2, echoCancellation: true };
  };
  MediaStreamTrack.prototype.getCapabilities = function () { return this.getSettings(); };
  MediaStreamTrack.prototype.getConstraints = function () { return {}; };
  MediaStreamTrack.prototype.applyConstraints = function () { return Promise.resolve(); };
  MediaStreamTrack.prototype.addEventListener = function (t, fn) { addEv(this, t, fn); };
  MediaStreamTrack.prototype.removeEventListener = function (t, fn) { removeEv(this, t, fn); };
  MediaStreamTrack.prototype.dispatchEvent = function (ev) { return dispatchEv(this, ev); };

  var MediaStream = function MediaStream(arg, explicitId) {
    initEmitter(this);
    this.id = explicitId ? String(explicitId) : ('stream-' + (++streamCounter));
    this.onaddtrack = null;
    this.onremovetrack = null;
    var tracks = [];
    if (arg && typeof arg.getTracks === 'function') {
      tracks = arg.getTracks().slice();
    } else if (Array.isArray(arg)) {
      for (var i = 0; i < arg.length; i++) {
        if (arg[i]) tracks.push(arg[i]);
      }
    }
    hide(this, '_tracks', tracks);
  };
  Object.defineProperty(MediaStream.prototype, 'active', {
    get: function () {
      for (var i = 0; i < this._tracks.length; i++) {
        if (this._tracks[i].readyState !== 'ended') return true;
      }
      return false;
    },
    configurable: true,
    enumerable: true
  });
  MediaStream.prototype.getTracks = function () { return this._tracks.slice(); };
  MediaStream.prototype.getAudioTracks = function () {
    return this._tracks.filter(function (t) { return t.kind === 'audio'; });
  };
  MediaStream.prototype.getVideoTracks = function () {
    return this._tracks.filter(function (t) { return t.kind === 'video'; });
  };
  MediaStream.prototype.getTrackById = function (id) {
    for (var i = 0; i < this._tracks.length; i++) {
      if (this._tracks[i].id === id) return this._tracks[i];
    }
    return null;
  };
  MediaStream.prototype.addTrack = function (track) {
    if (!track) return;
    if (this.getTrackById(track.id)) return;
    this._tracks.push(track);
    dispatchEv(this, makeEvent('addtrack', { track: track }));
  };
  MediaStream.prototype.removeTrack = function (track) {
    if (!track) return;
    var idx = this._tracks.indexOf(track);
    if (idx >= 0) {
      this._tracks.splice(idx, 1);
      dispatchEv(this, makeEvent('removetrack', { track: track }));
    }
  };
  MediaStream.prototype.clone = function () {
    return new MediaStream(this._tracks.map(function (t) { return t.clone(); }));
  };
  MediaStream.prototype.addEventListener = function (t, fn) { addEv(this, t, fn); };
  MediaStream.prototype.removeEventListener = function (t, fn) { removeEv(this, t, fn); };
  MediaStream.prototype.dispatchEvent = function (ev) { return dispatchEv(this, ev); };

  // --- RTCRtpSender / RTCRtpReceiver / RTCRtpTransceiver ---
  var RTCRtpSender = function RTCRtpSender(track, mid, pc) {
    this.track = track || null;
    hide(this, '_mid', mid || null);
    hide(this, '_pc', pc || null);
  };
  RTCRtpSender.prototype.replaceTrack = function (newTrack) {
    this.track = newTrack || null;
    return Promise.resolve();
  };
  RTCRtpSender.prototype.getParameters = function () { return { encodings: [{}] }; };
  RTCRtpSender.prototype.setParameters = function () { return Promise.resolve(); };
  RTCRtpSender.prototype.getStats = function () {
    return this._pc ? this._pc.getStats() : Promise.resolve(new Map());
  };

  var RTCRtpReceiver = function RTCRtpReceiver(track, mid, pc) {
    this.track = track || null;
    hide(this, '_mid', mid || null);
    hide(this, '_pc', pc || null);
  };
  RTCRtpReceiver.prototype.getStats = function () {
    return this._pc ? this._pc.getStats() : Promise.resolve(new Map());
  };

  var RTCRtpTransceiver = function RTCRtpTransceiver(info, pc) {
    this.mid = info.mid || null;
    this.sender = info.sender || new RTCRtpSender(null, this.mid, pc);
    this.receiver = info.receiver || new RTCRtpReceiver(null, this.mid, pc);
    this.direction = info.direction || 'sendrecv';
    this.currentDirection = info.currentDirection || null;
    this.stopped = !!info.stopped;
    hide(this, '_kind', info.kind || 'video');
    hide(this, '_pc', pc);
  };
  RTCRtpTransceiver.prototype.stop = function () {
    this.stopped = true;
    this.direction = 'stopped';
  };
  RTCRtpTransceiver.prototype.setCodecPreferences = function () {};

  // --- RTCDataChannel ---
  var RTCDataChannel = function RTCDataChannel(pc, dcId, init) {
    init = init || {};
    initEmitter(this);
    hide(this, '_pc', pc);
    this.id = typeof init.id === 'number' ? init.id : dcId;
    this.label = init.label ? String(init.label) : '';
    this.ordered = init.ordered !== false;
    this.maxPacketLifeTime = typeof init.maxPacketLifeTime === 'number' ? init.maxPacketLifeTime : null;
    this.maxRetransmits = typeof init.maxRetransmits === 'number' ? init.maxRetransmits : null;
    this.protocol = init.protocol ? String(init.protocol) : '';
    this.negotiated = !!init.negotiated;
    this.readyState = init.readyState || 'connecting';
    this.binaryType = 'arraybuffer';
    this.bufferedAmountLowThreshold = 0;
    this.onopen = null;
    this.onmessage = null;
    this.onclose = null;
    this.onerror = null;
    this.onbufferedamountlow = null;
  };
  Object.defineProperty(RTCDataChannel.prototype, 'bufferedAmount', {
    get: function () {
      if (!this._pc || this.readyState === 'closed') return 0;
      var res = rpc(this._pc._pcId, 'getBufferedAmount', { dcId: this.id });
      return res && res.ok ? (res.bufferedAmount | 0) : 0;
    },
    configurable: true,
    enumerable: true
  });
  RTCDataChannel.prototype.send = function (data) {
    if (this.readyState !== 'open') {
      throw new Error('InvalidStateError: RTCDataChannel is not open');
    }
    var res;
    if (typeof data === 'string') {
      res = rpc(this._pc._pcId, 'sendDataChannel', { dcId: this.id, data: data, isBinary: false });
    } else if (data instanceof ArrayBuffer) {
      res = rpc(this._pc._pcId, 'sendDataChannel', {
        dcId: this.id,
        data: bytesToBase64(new Uint8Array(data)),
        isBinary: true
      });
    } else if (typeof ArrayBuffer !== 'undefined' && ArrayBuffer.isView && ArrayBuffer.isView(data)) {
      res = rpc(this._pc._pcId, 'sendDataChannel', {
        dcId: this.id,
        data: bytesToBase64(new Uint8Array(data.buffer, data.byteOffset, data.byteLength)),
        isBinary: true
      });
    } else {
      res = rpc(this._pc._pcId, 'sendDataChannel', { dcId: this.id, data: String(data), isBinary: false });
    }
    if (!res || !res.ok) {
      throw new Error((res && res.error) || 'Failed to send DataChannel message');
    }
  };
  RTCDataChannel.prototype.close = function () {
    if (this.readyState === 'closed' || this.readyState === 'closing') return;
    this.readyState = 'closing';
    if (this._pc) {
      rpc(this._pc._pcId, 'closeDataChannel', { dcId: this.id });
    }
    this.readyState = 'closed';
    dispatchEv(this, makeEvent('close'));
  };
  RTCDataChannel.prototype.addEventListener = function (t, fn) { addEv(this, t, fn); };
  RTCDataChannel.prototype.removeEventListener = function (t, fn) { removeEv(this, t, fn); };
  RTCDataChannel.prototype.dispatchEvent = function (ev) { return dispatchEv(this, ev); };

  // --- RTCPeerConnection registry + helpers ---
  var pcs = {};
  var syncTransceivers = function (pc) {
    var res = rpc(pc._pcId, 'getTransceivers', {});
    if (!res || !res.ok || !Array.isArray(res.transceivers)) return;
    var existingByMid = {};
    for (var i = 0; i < pc._transceivers.length; i++) {
      var old = pc._transceivers[i];
      if (old.mid) existingByMid[old.mid] = old;
    }
    var updated = [];
    for (var j = 0; j < res.transceivers.length; j++) {
      var item = res.transceivers[j];
      var tr = item.mid && existingByMid[item.mid];
      if (tr) {
        tr.direction = item.direction || tr.direction;
        tr.currentDirection = item.currentDirection || null;
        tr.stopped = !!item.stopped;
      } else {
        tr = new RTCRtpTransceiver({
          mid: item.mid || null,
          kind: item.kind,
          direction: item.direction,
          currentDirection: item.currentDirection || null,
          stopped: !!item.stopped
        }, pc);
      }
      updated.push(tr);
    }
    pc._transceivers = updated;
  };

  var wrapPromiseOrCallbacks = function (fn, okCb, errCb) {
    var p = new Promise(function (resolve, reject) {
      try {
        resolve(fn());
      } catch (e) {
        reject(e);
      }
    });
    if (typeof okCb === 'function') {
      p.then(okCb, typeof errCb === 'function' ? errCb : function () {});
    }
    return p;
  };

  // --- RTCPeerConnection ---
  var RTCPeerConnection = function RTCPeerConnection(config) {
    initEmitter(this);
    var iceServers = (config && Array.isArray(config.iceServers)) ? config.iceServers : [];
    var res = rpc(0, 'createPeerConnection', { iceServers: iceServers });
    if (!res || !res.ok || !(res.pcId > 0)) {
      throw new Error((res && res.error) || 'Failed to create RTCPeerConnection');
    }
    var pcId = res.pcId | 0;
    hide(this, '_pcId', pcId);
    hide(this, '_dcs', {});
    hide(this, '_transceivers', []);
    hide(this, '_remoteStreams', {});

    this.signalingState = 'stable';
    this.iceGatheringState = 'new';
    this.iceConnectionState = 'new';
    this.connectionState = 'new';
    this.localDescription = null;
    this.remoteDescription = null;
    this.currentLocalDescription = null;
    this.currentRemoteDescription = null;
    this.pendingLocalDescription = null;
    this.pendingRemoteDescription = null;
    this.canTrickleIceCandidates = true;
    this.sctp = null;

    this.onicecandidate = null;
    this.onicecandidateerror = null;
    this.onconnectionstatechange = null;
    this.oniceconnectionstatechange = null;
    this.onicegatheringstatechange = null;
    this.onsignalingstatechange = null;
    this.onnegotiationneeded = null;
    this.ondatachannel = null;
    this.ontrack = null;

    pcs[pcId] = this;
  };

  RTCPeerConnection.prototype.createOffer = function (options, errCb) {
    var pc = this;
    var opts = (typeof options === 'object' && options) ? options : {};
    return wrapPromiseOrCallbacks(function () {
      var res = rpc(pc._pcId, 'createOffer', opts);
      if (!res || !res.ok) throw new Error((res && res.error) || 'createOffer failed');
      return new RTCSessionDescription({ type: res.type || 'offer', sdp: res.sdp || '' });
    }, typeof options === 'function' ? options : null, errCb);
  };

  RTCPeerConnection.prototype.createAnswer = function (options, errCb) {
    var pc = this;
    var opts = (typeof options === 'object' && options) ? options : {};
    return wrapPromiseOrCallbacks(function () {
      var res = rpc(pc._pcId, 'createAnswer', opts);
      if (!res || !res.ok) throw new Error((res && res.error) || 'createAnswer failed');
      return new RTCSessionDescription({ type: res.type || 'answer', sdp: res.sdp || '' });
    }, typeof options === 'function' ? options : null, errCb);
  };

  RTCPeerConnection.prototype.setLocalDescription = function (desc, okCb, errCb) {
    var pc = this;
    return wrapPromiseOrCallbacks(function () {
      var d = desc;
      if (!d) {
        var autoRes = pc.signalingState === 'have-remote-offer'
          ? rpc(pc._pcId, 'createAnswer', {})
          : rpc(pc._pcId, 'createOffer', {});
        if (!autoRes || !autoRes.ok) throw new Error((autoRes && autoRes.error) || 'setLocalDescription implicit failed');
        d = { type: autoRes.type, sdp: autoRes.sdp };
      }
      var res = rpc(pc._pcId, 'setLocalDescription', { type: d.type, sdp: d.sdp });
      if (!res || !res.ok) throw new Error((res && res.error) || 'setLocalDescription failed');
      var stored = new RTCSessionDescription(d);
      pc.localDescription = stored;
      if (stored.type === 'offer' || stored.type === 'pranswer') pc.pendingLocalDescription = stored;
      else { pc.currentLocalDescription = stored; pc.pendingLocalDescription = null; }
      if (res.signalingState) pc.signalingState = res.signalingState;
      syncTransceivers(pc);
    }, okCb, errCb);
  };

  RTCPeerConnection.prototype.setRemoteDescription = function (desc, okCb, errCb) {
    var pc = this;
    return wrapPromiseOrCallbacks(function () {
      if (!desc) throw new TypeError('setRemoteDescription requires a description');
      var res = rpc(pc._pcId, 'setRemoteDescription', { type: desc.type, sdp: desc.sdp });
      if (!res || !res.ok) throw new Error((res && res.error) || 'setRemoteDescription failed');
      var stored = new RTCSessionDescription(desc);
      pc.remoteDescription = stored;
      if (stored.type === 'offer' || stored.type === 'pranswer') pc.pendingRemoteDescription = stored;
      else { pc.currentRemoteDescription = stored; pc.pendingRemoteDescription = null; }
      if (res.signalingState) pc.signalingState = res.signalingState;
      syncTransceivers(pc);
    }, okCb, errCb);
  };

  RTCPeerConnection.prototype.addIceCandidate = function (cand, okCb, errCb) {
    var pc = this;
    return wrapPromiseOrCallbacks(function () {
      if (!cand || cand.candidate === undefined || cand.candidate === null || cand.candidate === '') {
        return;
      }
      var res = rpc(pc._pcId, 'addIceCandidate', {
        candidate: String(cand.candidate),
        sdpMid: cand.sdpMid !== undefined && cand.sdpMid !== null ? String(cand.sdpMid) : '0',
        sdpMLineIndex: typeof cand.sdpMLineIndex === 'number' ? cand.sdpMLineIndex : 0
      });
      if (!res || !res.ok) throw new Error((res && res.error) || 'addIceCandidate failed');
    }, okCb, errCb);
  };

  RTCPeerConnection.prototype.restartIce = function () {
    rpc(this._pcId, 'restartIce', {});
  };

  RTCPeerConnection.prototype.addTransceiver = function (trackOrKind, init) {
    init = init || {};
    var isTrack = trackOrKind && typeof trackOrKind === 'object' && typeof trackOrKind.kind === 'string';
    var kind = isTrack ? trackOrKind.kind : String(trackOrKind || 'video');
    var track = isTrack ? trackOrKind : null;
    var streamIds = [];
    if (Array.isArray(init.streams)) {
      for (var i = 0; i < init.streams.length; i++) {
        if (init.streams[i] && init.streams[i].id) streamIds.push(init.streams[i].id);
      }
    }
    var res = rpc(this._pcId, 'addTransceiver', {
      kind: kind,
      direction: init.direction || 'sendrecv',
      trackId: track ? track.id : undefined,
      streamIds: streamIds
    });
    if (!res || !res.ok) throw new Error((res && res.error) || 'addTransceiver failed');
    syncTransceivers(this);
    for (var j = 0; j < this._transceivers.length; j++) {
      if (this._transceivers[j].mid === res.mid) {
        if (track) this._transceivers[j].sender.track = track;
        return this._transceivers[j];
      }
    }
    var tr = new RTCRtpTransceiver({
      mid: res.mid,
      kind: kind,
      direction: init.direction || 'sendrecv',
      sender: new RTCRtpSender(track, res.mid, this)
    }, this);
    this._transceivers.push(tr);
    return tr;
  };

  RTCPeerConnection.prototype.addTrack = function (track) {
    if (!track) throw new TypeError('addTrack requires a MediaStreamTrack');
    var streamIds = [];
    for (var i = 1; i < arguments.length; i++) {
      if (arguments[i] && arguments[i].id) streamIds.push(arguments[i].id);
    }
    var res = rpc(this._pcId, 'addTrack', {
      kind: track.kind,
      direction: 'sendrecv',
      trackId: track.id,
      streamIds: streamIds
    });
    if (!res || !res.ok) throw new Error((res && res.error) || 'addTrack failed');
    syncTransceivers(this);
    for (var j = 0; j < this._transceivers.length; j++) {
      if (this._transceivers[j].mid === res.mid) {
        this._transceivers[j].sender.track = track;
        return this._transceivers[j].sender;
      }
    }
    var sender = new RTCRtpSender(track, res.mid, this);
    this._transceivers.push(new RTCRtpTransceiver({
      mid: res.mid,
      kind: track.kind,
      direction: 'sendrecv',
      sender: sender
    }, this));
    return sender;
  };

  RTCPeerConnection.prototype.removeTrack = function (sender) {
    if (!sender) return;
    sender.track = null;
    if (sender._mid) rpc(this._pcId, 'removeTrack', { mid: sender._mid });
    syncTransceivers(this);
  };

  RTCPeerConnection.prototype.getTransceivers = function () {
    syncTransceivers(this);
    return this._transceivers.slice();
  };

  RTCPeerConnection.prototype.getSenders = function () {
    syncTransceivers(this);
    return this._transceivers.map(function (t) { return t.sender; });
  };

  RTCPeerConnection.prototype.getReceivers = function () {
    syncTransceivers(this);
    return this._transceivers.map(function (t) { return t.receiver; });
  };

  RTCPeerConnection.prototype.createDataChannel = function (label, options) {
    options = options || {};
    var res = rpc(this._pcId, 'createDataChannel', {
      label: label !== undefined && label !== null ? String(label) : '',
      ordered: options.ordered !== false,
      maxPacketLifeTime: typeof options.maxPacketLifeTime === 'number' ? options.maxPacketLifeTime : undefined,
      maxRetransmits: typeof options.maxRetransmits === 'number' ? options.maxRetransmits : undefined,
      protocol: options.protocol ? String(options.protocol) : '',
      negotiated: !!options.negotiated,
      id: typeof options.id === 'number' ? options.id : undefined
    });
    if (!res || !res.ok) throw new Error((res && res.error) || 'createDataChannel failed');
    var dc = new RTCDataChannel(this, res.dcId | 0, {
      id: res.dcId | 0,
      label: res.label || label || '',
      ordered: options.ordered !== false,
      maxPacketLifeTime: options.maxPacketLifeTime,
      maxRetransmits: options.maxRetransmits,
      protocol: options.protocol || '',
      negotiated: !!options.negotiated,
      readyState: 'connecting'
    });
    this._dcs[dc.id] = dc;
    return dc;
  };

  RTCPeerConnection.prototype.getStats = function () {
    var pc = this;
    return new Promise(function (resolve) {
      var res = rpc(pc._pcId, 'getStats', {});
      var map = new Map();
      if (res && res.ok && Array.isArray(res.stats)) {
        for (var i = 0; i < res.stats.length; i++) {
          var s = res.stats[i];
          if (s && s.id) map.set(s.id, s);
        }
      }
      resolve(map);
    });
  };

  RTCPeerConnection.prototype.close = function () {
    if (this.connectionState === 'closed') return;
    rpc(this._pcId, 'close', {});
    this.connectionState = 'closed';
    this.iceConnectionState = 'closed';
    this.signalingState = 'closed';
    for (var id in this._dcs) {
      if (Object.prototype.hasOwnProperty.call(this._dcs, id)) {
        this._dcs[id].readyState = 'closed';
      }
    }
    delete pcs[this._pcId];
  };

  RTCPeerConnection.prototype.addEventListener = function (t, fn) { addEv(this, t, fn); };
  RTCPeerConnection.prototype.removeEventListener = function (t, fn) { removeEv(this, t, fn); };
  RTCPeerConnection.prototype.dispatchEvent = function (ev) { return dispatchEv(this, ev); };

  // --- navigator.mediaDevices ---
  var mediaDevices = {};
  initEmitter(mediaDevices);
  mediaDevices.ondevicechange = null;
  mediaDevices.addEventListener = function (t, fn) { addEv(mediaDevices, t, fn); };
  mediaDevices.removeEventListener = function (t, fn) { removeEv(mediaDevices, t, fn); };
  mediaDevices.dispatchEvent = function (ev) { return dispatchEv(mediaDevices, ev); };
  mediaDevices.enumerateDevices = function () {
    return new Promise(function (resolve) {
      var res = rpc(0, 'enumerateDevices', {});
      var out = [];
      if (res && res.ok && Array.isArray(res.devices)) {
        for (var i = 0; i < res.devices.length; i++) {
          var d = res.devices[i];
          out.push({
            deviceId: d.deviceId || 'default',
            kind: d.kind || 'videoinput',
            label: d.label || '',
            groupId: d.groupId || '',
            toJSON: function () { return this; }
          });
        }
      }
      resolve(out);
    });
  };
  var openUserMedia = function (op, constraints) {
    constraints = constraints || { video: true, audio: true };
    return new Promise(function (resolve, reject) {
      var res = rpc(0, op, {
        video: constraints.video !== undefined ? constraints.video : false,
        audio: constraints.audio !== undefined ? constraints.audio : false,
        synthetic: !!constraints.synthetic
      });
      if (!res || !res.ok) {
        reject(new Error((res && res.error) || (op + ' failed')));
        return;
      }
      var tracks = [];
      if (Array.isArray(res.tracks)) {
        for (var i = 0; i < res.tracks.length; i++) {
          tracks.push(new MediaStreamTrack(res.tracks[i]));
        }
      }
      resolve(new MediaStream(tracks, res.streamId));
    });
  };
  mediaDevices.getUserMedia = function (constraints) {
    return openUserMedia('getUserMedia', constraints || { audio: true, video: true });
  };
  mediaDevices.getDisplayMedia = function (constraints) {
    return openUserMedia('getDisplayMedia', constraints || { video: true });
  };

  if (g.navigator) {
    Object.defineProperty(g.navigator, 'mediaDevices', {
      value: mediaDevices,
      writable: true,
      configurable: true,
      enumerable: true
    });
  }

  // --- HTMLMediaElement.prototype.srcObject ---
  if (typeof g.HTMLMediaElement === 'function' && g.HTMLMediaElement.prototype) {
    var getVideoTrackId = function (stream) {
      if (!stream || typeof stream.getVideoTracks !== 'function') return '';
      var vt = stream.getVideoTracks();
      return vt && vt.length > 0 && vt[0] ? String(vt[0].id) : '';
    };
    Object.defineProperty(g.HTMLMediaElement.prototype, 'srcObject', {
      get: function () {
        return this._srcObject !== undefined ? this._srcObject : null;
      },
      set: function (stream) {
        var prev = this._srcObject || null;
        var next = stream || null;
        if (prev && prev !== next) {
          var prevTrackId = getVideoTrackId(prev);
          if (prevTrackId) rpc(0, 'bindVideoTrack', { trackId: prevTrackId, nodeId: 0 });
        }
        hide(this, '_srcObject', next);
        if (next) {
          var nodeId = typeof this.__browserNodeId === 'function' ? (this.__browserNodeId() | 0) : 0;
          var nextTrackId = getVideoTrackId(next);
          if (nextTrackId && nodeId > 0) {
            rpc(0, 'bindVideoTrack', { trackId: nextTrackId, nodeId: nodeId });
          }
          if (this.autoplay && typeof this.play === 'function') {
            try { this.play(); } catch (_e) {}
          }
        }
      },
      configurable: true,
      enumerable: true
    });
  }

  // --- Host ring event dispatcher ---
  var handleJsonEvent = function (ev) {
    if (!ev || !ev.kind) return;
    var pc = pcs[ev.pcId | 0];
    if (!pc) return;
    var kind = ev.kind;
    if (kind === 'icecandidate') {
      var candObj = ev.candidate
        ? new RTCIceCandidate({ candidate: ev.candidate, sdpMid: ev.sdpMid || '0', sdpMLineIndex: ev.sdpMLineIndex || 0 })
        : null;
      dispatchEv(pc, makeEvent('icecandidate', { candidate: candObj }));
    } else if (kind === 'connectionstatechange') {
      pc.connectionState = ev.state || pc.connectionState;
      dispatchEv(pc, makeEvent('connectionstatechange'));
    } else if (kind === 'iceconnectionstatechange') {
      pc.iceConnectionState = ev.state || pc.iceConnectionState;
      dispatchEv(pc, makeEvent('iceconnectionstatechange'));
    } else if (kind === 'icegatheringstatechange') {
      pc.iceGatheringState = ev.state || pc.iceGatheringState;
      dispatchEv(pc, makeEvent('icegatheringstatechange'));
    } else if (kind === 'signalingstatechange') {
      pc.signalingState = ev.state || pc.signalingState;
      dispatchEv(pc, makeEvent('signalingstatechange'));
    } else if (kind === 'negotiationneeded') {
      dispatchEv(pc, makeEvent('negotiationneeded'));
    } else if (kind === 'datachannel') {
      var dcId = ev.dcId | 0;
      var dc = pc._dcs[dcId];
      if (!dc) {
        dc = new RTCDataChannel(pc, dcId, {
          id: dcId,
          label: ev.label || '',
          protocol: ev.protocol || '',
          readyState: 'open'
        });
        pc._dcs[dcId] = dc;
        dispatchEv(pc, makeEvent('datachannel', { channel: dc }));
        dispatchEv(dc, makeEvent('open'));
      } else if (dc.readyState !== 'open') {
        dc.readyState = 'open';
        dispatchEv(dc, makeEvent('open'));
      }
    } else if (kind === 'dcmessage') {
      var ch = pc._dcs[ev.dcId | 0];
      if (ch) {
        var payload = ev.data || '';
        if (ev.isBinary) {
          var bytes = base64ToUint8Array(payload);
          if (ch.binaryType === 'blob' && typeof g.Blob === 'function') {
            payload = new g.Blob([bytes]);
          } else {
            payload = bytes.buffer;
          }
        }
        dispatchEv(ch, makeEvent('message', { data: payload, origin: '' }));
      }
    } else if (kind === 'dcclose') {
      var closedCh = pc._dcs[ev.dcId | 0];
      if (closedCh && closedCh.readyState !== 'closed') {
        closedCh.readyState = 'closed';
        dispatchEv(closedCh, makeEvent('close'));
      }
    } else if (kind === 'track') {
      var rTrack = new MediaStreamTrack({
        id: ev.trackId || ('remote-' + ev.pcId + '-' + (ev.mid || '0')),
        kind: ev.mediaKind || 'video',
        label: 'Remote ' + (ev.mediaKind || 'video')
      });
      var streams = [];
      var sids = Array.isArray(ev.streamIds) ? ev.streamIds : ['stream-' + ev.pcId];
      for (var i = 0; i < sids.length; i++) {
        var sid = String(sids[i]);
        var st = pc._remoteStreams[sid];
        if (!st) {
          st = new MediaStream([], sid);
          pc._remoteStreams[sid] = st;
        }
        st.addTrack(rTrack);
        streams.push(st);
      }
      syncTransceivers(pc);
      var transceiver = null;
      for (var k = 0; k < pc._transceivers.length; k++) {
        if (pc._transceivers[k].mid === ev.mid) {
          transceiver = pc._transceivers[k];
          transceiver.receiver.track = rTrack;
          break;
        }
      }
      if (!transceiver) {
        transceiver = new RTCRtpTransceiver({
          mid: ev.mid || '0',
          kind: rTrack.kind,
          receiver: new RTCRtpReceiver(rTrack, ev.mid || '0', pc)
        }, pc);
        pc._transceivers.push(transceiver);
      }
      dispatchEv(pc, makeEvent('track', {
        track: rTrack,
        streams: streams,
        receiver: transceiver.receiver,
        transceiver: transceiver
      }));
    } else if (kind === 'error') {
      dispatchEv(pc, makeEvent('error', { message: ev.message || 'RTC error' }));
    }
  };

  hide(g, '__browserRtcDispatch', function (_pcId, _subType) {
    while (true) {
      var raw = g.__browserRtcTakeEvent();
      if (!raw) break;
      try {
        handleJsonEvent(JSON.parse(raw));
      } catch (e) {
        if (g.console && console.error) console.error(e);
      }
    }
  });

  // Expose constructors on globalThis / window
  if (typeof Symbol === 'function' && Symbol.toStringTag) Object.defineProperty(RTCPeerConnection.prototype, Symbol.toStringTag, { value: 'RTCPeerConnection', configurable: true });
  var exports = {
    RTCPeerConnection: RTCPeerConnection,
    webkitRTCPeerConnection: RTCPeerConnection,
    RTCDataChannel: RTCDataChannel,
    RTCSessionDescription: RTCSessionDescription,
    RTCIceCandidate: RTCIceCandidate,
    MediaStream: MediaStream,
    MediaStreamTrack: MediaStreamTrack,
    RTCRtpSender: RTCRtpSender,
    RTCRtpReceiver: RTCRtpReceiver,
    RTCRtpTransceiver: RTCRtpTransceiver
  };
  for (var name in exports) {
    if (Object.prototype.hasOwnProperty.call(exports, name)) {
      hide(g, name, exports[name]);
      if (g.window && g.window !== g) hide(g.window, name, exports[name]);
    }
  }
})();
