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
  var senderCounter = 0;

  var shallowClone = function (obj) {
    if (!obj || typeof obj !== 'object') return obj;
    if (Array.isArray(obj)) return obj.map(shallowClone);
    var out = {};
    for (var k in obj) {
      if (Object.prototype.hasOwnProperty.call(obj, k)) {
        out[k] = shallowClone(obj[k]);
      }
    }
    return out;
  };

  var defaultTrackSettings = function (kind) {
    if (kind === 'video') return { width: 320, height: 240, frameRate: 15 };
    return { sampleRate: 48000, channelCount: 2, echoCancellation: true, noiseSuppression: true, autoGainControl: true };
  };

  var defaultTrackCapabilities = function (kind) {
    if (kind === 'video') {
      return {
        width: { min: 1, max: 1920 },
        height: { min: 1, max: 1080 },
        frameRate: { min: 1, max: 60 }
      };
    }
    return {
      sampleRate: { min: 8000, max: 48000 },
      channelCount: { min: 1, max: 2 },
      echoCancellation: [true, false],
      noiseSuppression: [true, false],
      autoGainControl: [true, false]
    };
  };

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
    hide(this, '_constraints', info.constraints && typeof info.constraints === 'object' ? shallowClone(info.constraints) : {});
    hide(this, '_settings', info.settings && typeof info.settings === 'object' ? shallowClone(info.settings) : defaultTrackSettings(this.kind));
    hide(this, '_capabilities', info.capabilities && typeof info.capabilities === 'object' ? shallowClone(info.capabilities) : defaultTrackCapabilities(this.kind));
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
      readyState: this.readyState,
      constraints: this._constraints,
      settings: this._settings,
      capabilities: this._capabilities
    });
  };
  MediaStreamTrack.prototype.getSettings = function () {
    return shallowClone(this._settings || defaultTrackSettings(this.kind));
  };
  MediaStreamTrack.prototype.getCapabilities = function () {
    return shallowClone(this._capabilities || defaultTrackCapabilities(this.kind));
  };
  MediaStreamTrack.prototype.getConstraints = function () {
    return shallowClone(this._constraints || {});
  };
  MediaStreamTrack.prototype.applyConstraints = function (constraints) {
    var track = this;
    var nextConstraints = constraints && typeof constraints === 'object' ? shallowClone(constraints) : {};
    return new Promise(function (resolve, reject) {
      var res = rpc(0, 'applyTrackConstraints', { trackId: track.id, constraints: nextConstraints });
      if (!res || !res.ok) {
        reject(new Error((res && res.error) || 'applyConstraints failed'));
        return;
      }
      track._constraints = nextConstraints;
      if (res.settings && typeof res.settings === 'object') {
        track._settings = shallowClone(res.settings);
      }
      resolve();
    });
  };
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

  // --- RTCIceTransport / RTCDtlsTransport / RTCSctpTransport ---
  var RTCIceTransport = function RTCIceTransport(pc) {
    initEmitter(this);
    hide(this, '_pc', pc || null);
    this.role = 'controlling';
    this.component = 'rtp';
    this.state = 'new';
    this.gatheringState = 'new';
    this.onstatechange = null;
    this.ongatheringstatechange = null;
    this.onselectedcandidatepairchange = null;
  };
  RTCIceTransport.prototype.getLocalCandidates = function () { return []; };
  RTCIceTransport.prototype.getRemoteCandidates = function () { return []; };
  RTCIceTransport.prototype.getSelectedCandidatePair = function () { return null; };
  RTCIceTransport.prototype.getLocalParameters = function () { return null; };
  RTCIceTransport.prototype.getRemoteParameters = function () { return null; };
  RTCIceTransport.prototype.addEventListener = function (t, fn) { addEv(this, t, fn); };
  RTCIceTransport.prototype.removeEventListener = function (t, fn) { removeEv(this, t, fn); };
  RTCIceTransport.prototype.dispatchEvent = function (ev) { return dispatchEv(this, ev); };

  var RTCDtlsTransport = function RTCDtlsTransport(iceTransport, pc) {
    initEmitter(this);
    hide(this, '_pc', pc || null);
    this.iceTransport = iceTransport || new RTCIceTransport(pc);
    this.state = 'new';
    this.onstatechange = null;
    this.onerror = null;
  };
  RTCDtlsTransport.prototype.getRemoteCertificates = function () { return []; };
  RTCDtlsTransport.prototype.addEventListener = function (t, fn) { addEv(this, t, fn); };
  RTCDtlsTransport.prototype.removeEventListener = function (t, fn) { removeEv(this, t, fn); };
  RTCDtlsTransport.prototype.dispatchEvent = function (ev) { return dispatchEv(this, ev); };

  var RTCSctpTransport = function RTCSctpTransport(dtlsTransport, pc) {
    initEmitter(this);
    hide(this, '_pc', pc || null);
    this.transport = dtlsTransport || null;
    this.state = 'connecting';
    this.maxMessageSize = 262144;
    this.maxChannels = 65535;
    this.onstatechange = null;
  };
  RTCSctpTransport.prototype.addEventListener = function (t, fn) { addEv(this, t, fn); };
  RTCSctpTransport.prototype.removeEventListener = function (t, fn) { removeEv(this, t, fn); };
  RTCSctpTransport.prototype.dispatchEvent = function (ev) { return dispatchEv(this, ev); };

  var setTransportState = function (tr, nextState) {
    if (!tr || !nextState || tr.state === nextState) return;
    tr.state = nextState;
    dispatchEv(tr, makeEvent('statechange'));
  };

  var mapConnectionToDtlsState = function (connState) {
    if (connState === 'new') return 'new';
    if (connState === 'connecting') return 'connecting';
    if (connState === 'connected') return 'connected';
    if (connState === 'failed') return 'failed';
    if (connState === 'closed') return 'closed';
    return null;
  };

  var ensureSctpTransport = function (pc) {
    if (!pc.sctp) {
      var sctp = new RTCSctpTransport(pc._dtlsTransport, pc);
      if (pc.connectionState === 'connected') sctp.state = 'connected';
      else if (pc.connectionState === 'closed') sctp.state = 'closed';
      pc.sctp = sctp;
    }
    return pc.sctp;
  };

  var queryCapabilities = function (kind) {
    var k = String(kind || '');
    if (k !== 'audio' && k !== 'video') return null;
    var res = rpc(0, 'getCapabilities', { kind: k });
    if (!res || !res.ok) return null;
    if (res.capabilities && typeof res.capabilities === 'object') {
      return shallowClone(res.capabilities);
    }
    return {
      codecs: Array.isArray(res.codecs) ? shallowClone(res.codecs) : [],
      headerExtensions: Array.isArray(res.headerExtensions) ? shallowClone(res.headerExtensions) : []
    };
  };

  var defaultSendParameters = function () {
    return {
      transactionId: 'tx-1',
      codecs: [],
      headerExtensions: [],
      rtcp: { cname: '', reducedSize: true },
      encodings: [{ active: true }]
    };
  };

  // --- RTCRtpSender / RTCRtpReceiver / RTCRtpTransceiver ---
  var RTCRtpSender = function RTCRtpSender(track, mid, pc) {
    this.track = track || null;
    this.transport = pc ? pc._dtlsTransport : null;
    hide(this, '_mid', mid || null);
    hide(this, '_senderId', mid || ('sender-' + (++senderCounter)));
    hide(this, '_pc', pc || null);
    hide(this, '_lastParams', null);
  };
  RTCRtpSender.getCapabilities = queryCapabilities;
  RTCRtpSender.prototype.replaceTrack = function (newTrack) {
    var sender = this;
    var pc = sender._pc;
    return new Promise(function (resolve, reject) {
      var trackId = newTrack ? String(newTrack.id) : '';
      if (pc) {
        var res = rpc(pc._pcId, 'replaceTrack', {
          pcId: pc._pcId,
          senderId: sender._senderId,
          trackId: trackId
        });
        if (!res || !res.ok) {
          reject(new Error((res && res.error) || 'replaceTrack failed'));
          return;
        }
      }
      sender.track = newTrack || null;
      resolve();
    });
  };
  RTCRtpSender.prototype.getParameters = function () {
    if (this._pc) {
      var res = rpc(this._pc._pcId, 'getParameters', {
        pcId: this._pc._pcId,
        senderId: this._senderId
      });
      if (res && res.ok && res.params && typeof res.params === 'object') {
        this._lastParams = shallowClone(res.params);
        return shallowClone(res.params);
      }
    }
    return this._lastParams ? shallowClone(this._lastParams) : defaultSendParameters();
  };
  RTCRtpSender.prototype.setParameters = function (params) {
    var sender = this;
    if (!params || typeof params !== 'object') {
      return Promise.reject(new TypeError('setParameters requires a parameters object'));
    }
    var copy = shallowClone(params);
    return new Promise(function (resolve, reject) {
      if (sender._pc) {
        var res = rpc(sender._pc._pcId, 'setParameters', {
          pcId: sender._pc._pcId,
          senderId: sender._senderId,
          params: copy
        });
        if (!res || !res.ok) {
          reject(new Error((res && res.error) || 'setParameters failed'));
          return;
        }
      }
      sender._lastParams = copy;
      resolve();
    });
  };
  RTCRtpSender.prototype.getStats = function () {
    return this._pc ? this._pc.getStats() : Promise.resolve(new Map());
  };

  var RTCRtpReceiver = function RTCRtpReceiver(track, mid, pc) {
    this.track = track || null;
    this.transport = pc ? pc._dtlsTransport : null;
    hide(this, '_mid', mid || null);
    hide(this, '_pc', pc || null);
  };
  RTCRtpReceiver.getCapabilities = queryCapabilities;
  RTCRtpReceiver.prototype.getParameters = function () {
    return {
      codecs: [],
      headerExtensions: [],
      rtcp: { cname: '', reducedSize: true }
    };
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
    if (this.stopped) return;
    this.stopped = true;
    this.direction = 'stopped';
    this.currentDirection = 'stopped';
    if (this._pc) {
      rpc(this._pc._pcId, 'stopTransceiver', {
        pcId: this._pc._pcId,
        mid: this.mid || ''
      });
    }
  };
  RTCRtpTransceiver.prototype.setCodecPreferences = function (codecs) {
    if (!Array.isArray(codecs)) {
      throw new TypeError('setCodecPreferences requires an array of RTCRtpCodecCapability');
    }
    if (this._pc) {
      var res = rpc(this._pc._pcId, 'setCodecPreferences', {
        pcId: this._pc._pcId,
        mid: this.mid || '',
        codecs: codecs
      });
      if (!res || !res.ok) {
        throw new Error((res && res.error) || 'setCodecPreferences failed');
      }
    }
  };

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
        if (item.mid) {
          tr.mid = item.mid;
          tr.sender._mid = item.mid;
          tr.sender._senderId = item.mid;
          tr.receiver._mid = item.mid;
        }
        tr.sender.transport = pc._dtlsTransport;
        tr.receiver.transport = pc._dtlsTransport;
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

  var normalizeRtcConfig = function (config) {
    config = config || {};
    return {
      iceServers: Array.isArray(config.iceServers) ? shallowClone(config.iceServers) : [],
      iceTransportPolicy: config.iceTransportPolicy ? String(config.iceTransportPolicy) : 'all',
      bundlePolicy: config.bundlePolicy ? String(config.bundlePolicy) : 'balanced',
      rtcpMuxPolicy: config.rtcpMuxPolicy ? String(config.rtcpMuxPolicy) : 'require',
      iceCandidatePoolSize: typeof config.iceCandidatePoolSize === 'number' ? (config.iceCandidatePoolSize | 0) : 0
    };
  };

  // --- RTCPeerConnection ---
  var RTCPeerConnection = function RTCPeerConnection(config) {
    initEmitter(this);
    var normalized = normalizeRtcConfig(config);
    var res = rpc(0, 'createPeerConnection', {
      iceServers: normalized.iceServers,
      iceTransportPolicy: normalized.iceTransportPolicy,
      bundlePolicy: normalized.bundlePolicy,
      rtcpMuxPolicy: normalized.rtcpMuxPolicy,
      iceCandidatePoolSize: normalized.iceCandidatePoolSize
    });
    if (!res || !res.ok || !(res.pcId > 0)) {
      throw new Error((res && res.error) || 'Failed to create RTCPeerConnection');
    }
    var pcId = res.pcId | 0;
    var iceTransport = new RTCIceTransport(this);
    var dtlsTransport = new RTCDtlsTransport(iceTransport, this);
    hide(this, '_pcId', pcId);
    hide(this, '_config', normalized);
    hide(this, '_dcs', {});
    hide(this, '_transceivers', []);
    hide(this, '_remoteStreams', {});
    hide(this, '_iceTransport', iceTransport);
    hide(this, '_dtlsTransport', dtlsTransport);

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

  RTCPeerConnection.prototype.getConfiguration = function () {
    var res = rpc(this._pcId, 'getConfiguration', { pcId: this._pcId });
    if (res && res.ok && res.config && typeof res.config === 'object') {
      this._config = normalizeRtcConfig(res.config);
    }
    return shallowClone(this._config);
  };

  RTCPeerConnection.prototype.setConfiguration = function (config) {
    if (!config || typeof config !== 'object') {
      throw new TypeError('setConfiguration requires an RTCConfiguration object');
    }
    var nextConfig = normalizeRtcConfig(config);
    var res = rpc(this._pcId, 'setConfiguration', { pcId: this._pcId, config: nextConfig });
    if (!res || !res.ok) {
      throw new Error((res && res.error) || 'setConfiguration failed');
    }
    this._config = nextConfig;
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
      if (stored.sdp && stored.sdp.indexOf('m=application') >= 0) ensureSctpTransport(pc);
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
      if (stored.sdp && stored.sdp.indexOf('m=application') >= 0) ensureSctpTransport(pc);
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
        sdpMLineIndex: typeof cand.sdpMLineIndex === 'number' ? cand.sdpMLineIndex : 0,
        usernameFragment: cand.usernameFragment !== undefined && cand.usernameFragment !== null ? String(cand.usernameFragment) : undefined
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
    ensureSctpTransport(this);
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
    setTransportState(this._iceTransport, 'closed');
    setTransportState(this._dtlsTransport, 'closed');
    if (this.sctp) setTransportState(this.sctp, 'closed');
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
        var self = this;
        var prev = this._srcObject || null;
        var next = stream || null;
        if (prev && prev !== next) {
          if (this._srcObjectAddTrackListener && typeof prev.removeEventListener === 'function') {
            prev.removeEventListener('addtrack', this._srcObjectAddTrackListener);
          }
          hide(this, '_srcObjectAddTrackListener', null);
          var prevTrackId = getVideoTrackId(prev);
          if (prevTrackId) rpc(0, 'bindVideoTrack', { trackId: prevTrackId, nodeId: 0 });
        }
        hide(this, '_srcObject', next);
        if (typeof this.__browserBindSrcObject === 'function') {
          this.__browserBindSrcObject(!!next);
        }
        if (next) {
          if (prev !== next && typeof next.addEventListener === 'function') {
            var onAddTrack = function (ev) {
              if (self._srcObject !== next) return;
              if (ev && ev.track && ev.track.kind !== 'video') return;
              var nodeId = typeof self.__browserNodeId === 'function' ? (self.__browserNodeId() | 0) : 0;
              if (nodeId <= 0) return;
              var trackId = getVideoTrackId(next) || (ev && ev.track && ev.track.id ? String(ev.track.id) : '');
              if (trackId) {
                rpc(0, 'bindVideoTrack', { trackId: trackId, nodeId: nodeId });
              }
            };
            hide(this, '_srcObjectAddTrackListener', onAddTrack);
            next.addEventListener('addtrack', onAddTrack);
          }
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
      setTransportState(pc._dtlsTransport, mapConnectionToDtlsState(pc.connectionState));
      if (pc.sctp) {
        if (pc.connectionState === 'connected') setTransportState(pc.sctp, 'connected');
        else if (pc.connectionState === 'closed') setTransportState(pc.sctp, 'closed');
      }
      dispatchEv(pc, makeEvent('connectionstatechange'));
    } else if (kind === 'iceconnectionstatechange') {
      pc.iceConnectionState = ev.state || pc.iceConnectionState;
      if (pc._iceTransport) setTransportState(pc._iceTransport, pc.iceConnectionState);
      dispatchEv(pc, makeEvent('iceconnectionstatechange'));
    } else if (kind === 'icegatheringstatechange') {
      pc.iceGatheringState = ev.state || pc.iceGatheringState;
      if (pc._iceTransport && pc._iceTransport.gatheringState !== pc.iceGatheringState) {
        pc._iceTransport.gatheringState = pc.iceGatheringState;
        dispatchEv(pc._iceTransport, makeEvent('gatheringstatechange'));
      }
      dispatchEv(pc, makeEvent('icegatheringstatechange'));
    } else if (kind === 'signalingstatechange') {
      pc.signalingState = ev.state || pc.signalingState;
      dispatchEv(pc, makeEvent('signalingstatechange'));
    } else if (kind === 'negotiationneeded') {
      dispatchEv(pc, makeEvent('negotiationneeded'));
    } else if (kind === 'datachannel') {
      ensureSctpTransport(pc);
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
    RTCRtpTransceiver: RTCRtpTransceiver,
    RTCDtlsTransport: RTCDtlsTransport,
    RTCIceTransport: RTCIceTransport,
    RTCSctpTransport: RTCSctpTransport
  };
  for (var name in exports) {
    if (Object.prototype.hasOwnProperty.call(exports, name)) {
      hide(g, name, exports[name]);
      if (g.window && g.window !== g) hide(g.window, name, exports[name]);
    }
  }
})();
