/* Jellyfin Federation adaptive web player preview. No upstream credentials or byte splicing. */
(function () {
  'use strict';
  // Registration only: the standard web player keeps ownership of playback.
  // This runs before DOMContentLoaded, even when the adaptive preview is off.
  if (!window.FederationRecoveryBridge) window.FederationRecoveryBridge = async function () {
    return class FederationRecoveryBridge {
      constructor(deps) {
        this.name = 'Federation playback recovery'; this.id = 'federation-recovery-bridge'; this.type = 'misc';
        if (deps && deps.playbackManager) window.__federationRecoveryManager = deps.playbackManager;
      }
    };
  };
  if (window.FederationAdaptivePlayer) return;
  var TICKS = 10000000;
  function normalize(value) { return String(value || '').trim().toLowerCase(); }
  function field(object, name) { return object && (object[name] !== undefined ? object[name] : object[name[0].toLowerCase() + name.slice(1)]); }
  function matchTrack(current, alternatives, type, index) {
    if (type === 'Subtitle' && (index == null || index < 0)) return -1;
    var streams = field(current, 'Streams') || current.MediaStreams || [];
    var old = streams.find(function (s) { return field(s, 'Type') === type && field(s, 'Index') === index; });
    if (!old) return null;
    var language = normalize(field(old, 'Language'));
    var title = normalize(field(old, 'Title'));
    // Unknown tracks are not enough evidence that two copies contain the same language/commentary.
    if (!language || language === 'und' || language === 'unk') return null;
    var matching = alternatives.filter(function (s) {
      return field(s, 'Type') === type && normalize(field(s, 'Language')) === language
        && normalize(field(s, 'Title')) === title && !!field(s, 'IsForced') === !!field(old, 'IsForced')
        && !!field(s, 'IsHearingImpaired') === !!field(old, 'IsHearingImpaired');
    });
    return matching.length === 1 ? field(matching[0], 'Index') : null;
  }
  function compatible(current, next, audio, subtitle) {
    if (!field(current, 'TimelineId') || field(current, 'TimelineId') !== field(next, 'TimelineId')) return null;
    var duration = field(current, 'RunTimeTicks');
    var otherDuration = field(next, 'RunTimeTicks');
    var title = normalize(field(current, 'TimelineName'));
    if (!title || title !== normalize(field(next, 'TimelineName')) || !(duration > 0) || !(otherDuration > 0)
      || Math.abs(duration - otherDuration) > TICKS / 4) return null;
    var streams = field(next, 'Streams') || [];
    var a = matchTrack(current, streams, 'Audio', audio);
    var s = matchTrack(current, streams, 'Subtitle', subtitle);
    return a == null || s == null ? null : { audio: a, subtitle: s };
  }
  function choose(state, sources, now, failed) {
    if (state.pinned) return null;
    var current = sources.find(function (s) { return field(s, 'Id') === state.currentId; });
    var eligible = sources.filter(function (s) {
      return field(s, 'Id') !== state.currentId && (!state.rejected[field(s, 'Id')] || now >= state.rejected[field(s, 'Id')])
        && compatible(state.reference, s, state.audio, state.subtitle);
    }).sort(function (a, b) { return field(b, 'Score') - field(a, 'Score'); });
    var best = eligible[0];
    if (!best) { state.pendingId = null; return null; }
    if (failed) return best;
    if (!current || now - state.lastSwitch < 45000 || field(best, 'Score') < field(current, 'Score') + 6) {
      state.pendingId = null; return null;
    }
    if (state.pendingId !== field(best, 'Id')) { state.pendingId = field(best, 'Id'); state.pendingSince = now; }
    return now - state.pendingSince >= 20000 ? best : null;
  }
  function bufferedAhead(video, at) {
    for (var i = 0; i < video.buffered.length; i++) {
      if (video.buffered.start(i) <= at + 0.05 && video.buffered.end(i) > at) return video.buffered.end(i) - at;
    }
    return 0;
  }
  function hlsOptions(startPosition) {
    return {
      maxBufferLength: 45, maxMaxBufferLength: 60, maxBufferSize: 128 * 1024 * 1024,
      backBufferLength: 30, startPosition: Math.max(0, startPosition), enableWorker: false,
      manifestLoadingTimeOut: 20000, manifestLoadingMaxRetry: 3,
      fragLoadingTimeOut: 20000, fragLoadingMaxRetry: 3,
      fragLoadingRetryDelay: 1000, fragLoadingMaxRetryDelay: 8000
    };
  }
  function nextQualityCap(currentCap, defaultCap, failed, healthyMs) {
    var current = currentCap > 0 ? currentCap : defaultCap;
    if (!(current > 0) || !(defaultCap > 0)) return null;
    if (failed) {
      var lower = Math.max(2000000, Math.floor(current * 0.6));
      return lower < current ? lower : null;
    }
    if (currentCap > 0 && healthyMs >= 60000 && current < defaultCap) {
      return Math.min(defaultCap, Math.ceil(current * 1.25));
    }
    return null;
  }
  // Automatic starts only. A source bitrate describes the original file,
  // not the smaller rendition its owner can deliver on a narrow uplink.
  function oneOffer(row, clientLimit, recovery) {
    if (!row || (field(row, 'AutoEligible') !== true && !(recovery && field(row, 'FallbackEligible') === true)) || !field(row, 'OwnerKey')) return null;
    var rate = Number(field(row, 'Bitrate')), height = Number(field(row, 'Height')), width = Number(field(row, 'Width'));
    var budget = field(row, 'BudgetMbps'), limit = Number(field(row, 'MaxHeight') || 0);
    if (!(rate > 0 && height > 0 && width > 0 && clientLimit > 0)
      || ![rate, height, width, limit, clientLimit].every(Number.isFinite) || limit < 0) return null;
    if (budget != null && !(Number.isFinite(budget) && budget > 0)) return null;
    // When the link has no measured or manual cap, trial at a modest rate.
    // A trial must still prove that it can actually keep up with playback.
    var configured = field(row, 'ConfiguredCapMbps');
    var ceiling = Math.min(80000000, clientLimit, (budget == null ? 10 : budget) * 1000000,
      configured > 0 ? configured * 1000000 : Infinity);
    var needsOwner = rate > ceiling || (limit > 0 && height > limit);
    var picture = Math.min(height, limit || height);
    return { row: row, rate: rate, height: picture, width: width * picture / height,
      ceiling: Math.floor(ceiling), deliver: Math.min(rate, ceiling), needsOwner: needsOwner,
      viable: !needsOwner || field(row, 'CanConvert') === true };
  }
  function otherOwner(policy, next, recovery) {
    return field(policy.reference, 'AutoEligible') === true
      && (field(next, 'AutoEligible') === true || (recovery && field(next, 'FallbackEligible') === true
        && policy.owners && policy.owners.get(field(next, 'Id')) === field(next, 'OwnerKey')))
      && field(next, 'OwnerKey') && field(next, 'OwnerKey') !== field(policy.reference, 'OwnerKey')
      && field(next, 'Id') !== policy.currentId
      && compatible(policy.reference, next, policy.audio, policy.subtitle);
  }
  function starter(policy, sources, clientLimit) {
    if (!policy.once || policy.pinned) return null;
    var from = oneOffer(policy.reference, clientLimit);
    // If the selected original already fits, leave it alone. Only spend an
    // extra negotiation to avoid starting with a constrained heavy copy.
    if (!from || !from.needsOwner || from.rate <= from.ceiling) return null;
    return sources.map(s => oneOffer(s, clientLimit))
      .filter(o => o && !o.needsOwner && o.rate <= from.rate * 0.65 && otherOwner(policy, o.row))
      .sort((a, b) => b.height - a.height || a.rate - b.rate)[0] || null;
  }
  function nextOffer(policy, sources, clientLimit, failed) {
    if (!policy.once || policy.pinned || policy.rescued || (!failed && policy.tried)) return null;
    var from = oneOffer(policy.reference, clientLimit);
    if (!from) return null;
    var options = sources.map(s => oneOffer(s, clientLimit, failed))
      .filter(o => o && o.viable && otherOwner(policy, o.row, failed) && !policy.rejected[field(o.row, 'Id')]);
    if (failed) {
      // One emergency retreat. Never promote again for this play.
      return options.filter(o => !o.needsOwner && o.rate < (policy.delivered || from.deliver))
        .sort((a, b) => a.rate - b.rate)[0] || null;
    }
    return options.filter(o => o.height > from.height * 1.15 && o.width > from.width * 1.15
      && o.deliver >= Math.max(2000000, from.deliver * 1.25))
      .sort((a, b) => b.height - a.height || b.deliver - a.deliver)[0] || null;
  }
  function upgradeReady(candidate, current, elapsed, at, start) {
    var video = candidate.video, playing = current.video;
    if (at < 0 || video.readyState < 3 || video.seeking || !(playing.playbackRate > 0)
      || !(playing.videoWidth > 0 && playing.videoHeight > 0)
      || !(video.videoWidth > playing.videoWidth * 1.15 && video.videoHeight > playing.videoHeight * 1.15)) return false;
    var ahead = bufferedAhead(video, at);
    // The waiting player must have a continuous reserve at the actual join
    // point AND have filled it faster than real time, including encoder setup.
    var filled = at + ahead - start;
    return ahead >= 10 * playing.playbackRate && elapsed > 0 && filled >= elapsed * playing.playbackRate * 1.2;
  }
  var core = { oneOffer: oneOffer, starter: starter, nextOffer: nextOffer, upgradeReady: upgradeReady, compatible: compatible, choose: choose, bufferedAhead: bufferedAhead, hlsOptions: hlsOptions, nextQualityCap: nextQualityCap };
  window.__federationAdaptiveCore = core;
  var hlsLoading;
  function loadHls(api) {
    if (window.FederationHls) return Promise.resolve(window.FederationHls);
    if (!hlsLoading) hlsLoading = new Promise(function (resolve, reject) {
      var script = document.createElement('script');
      var previousHls = window.Hls;
      var deadline = setTimeout(function () { hlsLoading = null; script.remove(); reject(new Error('Player library timed out')); }, 10000);
      script.src = api.getUrl('Plugins/Federation/Adaptive/Hls');
      script.onload = function () { clearTimeout(deadline); window.FederationHls = window.Hls; window.Hls = previousHls; resolve(window.FederationHls); };
      script.onerror = function () { clearTimeout(deadline); hlsLoading = null; script.remove(); reject(new Error('Player library unavailable')); };
      document.head.appendChild(script);
    });
    return hlsLoading;
  }
  function delay(ms, signal) {
    return new Promise(function (resolve, reject) {
      var timer = setTimeout(done, ms);
      function done() { if (signal) signal.removeEventListener('abort', cancel); resolve(); }
      function cancel() { clearTimeout(timer); signal.removeEventListener('abort', cancel); reject(new Error('Cancelled')); }
      if (signal) { if (signal.aborted) cancel(); else signal.addEventListener('abort', cancel, { once: true }); }
    });
  }
  // A decoder can leave play() pending. The preparation deadline must
  // still release the hidden player and its reservation.
  async function playPrepared(video, signal) {
    if (signal.aborted) throw new Error('Cancelled');
    var cancel;
    var stopped = new Promise((_, reject) => {
      cancel = () => reject(new Error('Cancelled'));
      signal.addEventListener('abort', cancel, { once: true });
    });
    try { await Promise.race([video.play(), stopped]); }
    finally { signal.removeEventListener('abort', cancel); }
  }

  // Align the muted decoder before making it visible. For small differences
  // correct only the hidden player's speed, avoiding repeated seeks.
  async function alignPrepared(entry, current, clock, upgrade, signal) {
    var video = entry.video;
    try {
      while (true) {
        if (signal.aborted || entry.error || video.error || video.ended || entry.disposed) throw new Error('Replacement failed');
        var drift = clock() - entry.offset - video.currentTime;
        if (!video.seeking && video.readyState >= 3 && Math.abs(drift) <= (upgrade ? 0.035 : 0.15)) return;
        if (!video.seeking) {
          if (upgrade && Math.abs(drift) < 0.4) {
            video.playbackRate = 1 + Math.max(-0.2, Math.min(0.2, drift * 3));
          } else video.currentTime = clock() - entry.offset;
        }
        await delay(30, signal);
      }
    } finally { if (!entry.disposed) video.playbackRate = current.video.playbackRate; }
  }

  var profile = {
    Name: 'Federation prepared web playback', MaxStreamingBitrate: 80000000,
    DirectPlayProfiles: [],
    TranscodingProfiles: [{ Container: 'ts', Type: 'Video', VideoCodec: 'h264', AudioCodec: 'aac', Protocol: 'hls',
      Context: 'Streaming', MaxAudioChannels: '2', MinSegments: 2, SegmentLength: 2, BreakOnNonKeyFrames: false }],
    CodecProfiles: [], ContainerProfiles: [], SubtitleProfiles: [
      { Format: 'srt', Method: 'Encode' }, { Format: 'ass', Method: 'Encode' },
      { Format: 'ssa', Method: 'Encode' }, { Format: 'pgssub', Method: 'Encode' },
      { Format: 'dvdsub', Method: 'Encode' }, { Format: 'vtt', Method: 'Encode' }]
  };
  window.FederationAdaptivePlayer = async function () {
    return class FederationPreparedPlayer {
      constructor(dependencies) {
        this.name = 'Federation adaptive web preview'; this.id = 'federation-adaptive'; this.type = 'mediaplayer'; this.priority = -1;
        this.isLocalPlayer = true; this.deps = dependencies; this.revision = 0; this.active = null; this.pending = new Set();
        this.preparing = null; this.timer = null; this.enabled = true; this.lastTime = 0;
        this.qualityCap = null; this.lastQualityChange = 0; this.healthySince = 0;
      }
      canPlayMediaType(type) { return type === 'Video'; }
      canPlayItem(item, options) {
        var federated = !window.NativeShell && !!window.MediaSource && (item.Type === 'Movie' || item.Type === 'Episode') && !(item.PartCount > 1)
          && ((item.ProviderIds && item.ProviderIds.FederationKey)
          || (item.MediaSources || []).some(function (s) { return /\/Plugins\/Federation\/Stream\?/.test(s.Path || ''); }));
        // jellyfin-web treats an alternate MediaSourceId as a separate local
        // item during startup. Federation copies are sources of this same item.
        // Resolve an explicit copy through PlaybackInfo inside this player instead.
        if (federated && options && !options.federationVersionLookup && options.mediaSourceId
            && normalize(options.mediaSourceId).replace(/-/g, '') !== normalize(item.Id).replace(/-/g, '')) {
          this.initialSourceId = options.mediaSourceId; this.initialItemId = item.Id;
          options.mediaSourceId = null;
        }
        return federated;
      }
      supportsPlayMethod(method) { return method === 'Transcode'; }
      getDeviceProfile() { return Promise.resolve(JSON.parse(JSON.stringify(profile))); }
      supports(feature) { return feature === 'PlaybackRate'; }
      canSetAudioStreamIndex() { return false; }
      canSetSubtitleStreamIndex() { return false; }
      currentMediaSource() { return this.active && this.active.source; }
      playSessionId() { return this.active && this.active.session; }
      playMethod() { return 'Transcode'; }
      currentSrc() { return this.active && this.active.url; }
      currentTime(value) {
        if (!this.active) return this.lastTime;
        var initialOffset = this.streamInfo && this.streamInfo.transcodingOffsetTicks || 0;
        if (value != null) { this.cancelPreparation(); this.active.video.currentTime = value / 1000 + initialOffset / TICKS - this.active.offset; return; }
        return (this.active.video.currentTime + this.active.offset - initialOffset / TICKS) * 1000;
      }
      duration() { return this.active ? this.active.source.RunTimeTicks / 10000 : 0; }
      seekable() { return true; }
      paused() { return !this.active || this.active.video.paused; }
      pause() { this.cancelPreparation(); if (this.active) this.active.video.pause(); }
      unpause() { return this.active ? this.active.video.play() : Promise.resolve(); }
      resume() { return this.unpause(); }
      getVolume() { return this.active ? this.active.video.volume * 100 : 100; }
      setVolume(value) { if (this.active) this.active.video.volume = Math.max(0, Math.min(1, value / 100)); }
      isMuted() { return this.active ? this.active.video.muted : false; }
      setMute(value) { if (this.active) this.active.video.muted = value; }
      getPlaybackRate() { return this.active ? this.active.video.playbackRate : 1; }
      setPlaybackRate(value) { this.cancelPreparation(); if (this.active) this.active.video.playbackRate = value; }
      getSupportedPlaybackRates() { return [0.5, 0.75, 1, 1.25, 1.5, 2]; }
      getBufferedRanges() {
        if (!this.active) return [];
        var ranges = [], video = this.active.video;
        for (var i = 0; i < video.buffered.length; i++) ranges.push({ start: (video.buffered.start(i) + this.active.offset) * TICKS,
          end: (video.buffered.end(i) + this.active.offset) * TICKS });
        return ranges;
      }
      getStats() { return []; }
      emit(name, args) { this.deps.events.trigger(this, name, args || []); }
      authorization(api) {
        return 'MediaBrowser Client="Federation adaptive web", Device="Browser", DeviceId="' + String(api.deviceId()).replace(/["\r\n]/g, '') + '", Version="1", Token="' + api.accessToken() + '"';
      }
      sameViewer() { return !this.viewer || (this.api && this.api.getCurrentUserId() === this.viewer); }
      async request(path, method, signal) {
        if (!this.sameViewer()) throw new Error('Playback cancelled');
        var response = await fetch(this.api.getUrl('Plugins/Federation/Adaptive/' + path), {
          method: method || 'GET', headers: { Authorization: this.authorization(this.api) }, signal: signal, cache: 'no-store'
        });
        if (!response.ok) throw new Error('Adaptive request refused (' + response.status + ')');
        return response.status === 204 ? null : response.json();
      }
      // Keep the timeout through the JSON body. Preparation already
      // supplies its own deadline and cancellation signal.
      async boundedRequest(ms, run) {
        var control = new AbortController();
        this.pending.add(control);
        var timer = setTimeout(() => control.abort(), ms);
        try { return await run(control.signal); }
        finally { clearTimeout(timer); this.pending.delete(control); }
      }
      async sources(signal) {
        if (!signal) return this.boundedRequest(4000, token => this.sources(token));
        var result = await this.request(this.item.Id + '/Sources', 'GET', signal);
        var rows = field(result, 'Sources') || [];
        rows.singleUpgrade = field(result, 'SingleUpgrade') === true;
        return rows;
      }
      async clientLimit() {
        var manager = this.deps.playbackManager;
        try {
          var limit = manager && typeof manager.getMaxStreamingBitrate === 'function'
            ? await manager.getMaxStreamingBitrate(this) : 0;
          return Number.isFinite(limit) && limit > 0 ? limit : 0;
        } catch (_) { return 0; }
      }
      async playbackInfo(id, position, audio, subtitle, signal, offer) {
        if (!signal) return this.boundedRequest(12000, token => this.playbackInfo(id, position, audio, subtitle, token, offer));
        var defaultCap = await this.clientLimit();
        if (!this.sameViewer()) throw new Error('Playback cancelled');
        var maxBitrate = this.qualityCap > 0 && defaultCap > 0 ? Math.min(this.qualityCap, defaultCap) : (this.qualityCap || defaultCap);
        var device = await this.getDeviceProfile();
        if (offer) {
          if (!(defaultCap > 0)) throw new Error('No client bitrate available');
          // A starter should leave headroom for preparation, not inflate
          // its small file to the full available upload.
          maxBitrate = Math.floor(Math.min(defaultCap, offer.ceiling, offer.rate * 1.1));
          device.MaxStreamingBitrate = maxBitrate;
          if (offer.height > 0) device.CodecProfiles = [{ Type: 'Video', Codec: 'h264', Conditions: [
            { Condition: 'LessThanEqual', Property: 'Height', Value: String(offer.height), IsRequired: true },
            { Condition: 'LessThanEqual', Property: 'Width', Value: String(Math.max(2, 2 * Math.floor(offer.width / 2))), IsRequired: true }
          ] }];
        }
        if (signal.aborted || !this.sameViewer()) throw new Error('Playback cancelled');
        var response = await fetch(this.api.getUrl('Items/' + this.item.Id + '/PlaybackInfo'), {
          method: 'POST', signal: signal, headers: { Authorization: this.authorization(this.api), 'Content-Type': 'application/json' },
          body: JSON.stringify({ UserId: this.api.getCurrentUserId(), MediaSourceId: id, StartTimeTicks: Math.round(position * TICKS),
            AudioStreamIndex: audio, SubtitleStreamIndex: subtitle == null ? -1 : subtitle, DeviceProfile: device,
            IsPlayback: true, AutoOpenLiveStream: false, EnableDirectPlay: false, EnableDirectStream: false,
            MaxStreamingBitrate: maxBitrate, AllowVideoStreamCopy: false, AllowAudioStreamCopy: false })
        });
        if (!response.ok) throw new Error('Replacement refused');
        var result = await response.json();
        if (!result.MediaSources || !result.MediaSources[0] || result.MediaSources[0].Id !== id || !result.MediaSources[0].TranscodingUrl) throw new Error('Replacement unavailable');
        return result;
      }
      async play(options) {
        this.cleanup();
        var revision = this.revision;
        try { await this.startPlayback(options, revision); }
        catch (error) {
          if (revision === this.revision) this.cleanup();
          throw error;
        }
      }
      async startPlayback(options, revision) {
        this.item = options.item;
        var preset = this.item.PresetMediaSource;
        var preferred = this.initialItemId === this.item.Id ? this.initialSourceId : null;
        if (!preferred && preset && preset.Id && normalize(preset.Id) !== normalize(this.item.Id)) preferred = preset.Id;
        this.initialSourceId = null; this.initialItemId = null;
        this.qualityCap = null;
        this.streamInfo = options;
        this.api = this.deps.ServerConnections.getApiClient(this.item.ServerId);
        this.viewer = this.api.getCurrentUserId();
        if (!this.viewer) throw new Error('Sign in to play');
        this.disabledKey = 'federationAdaptiveDisabled:' + this.viewer;
        try { this.enabled = localStorage.getItem(this.disabledKey) !== 'true'; } catch (_) { this.enabled = true; }
        this.createSurface();
        this.opening = new AbortController();
        var sources = await this.sources();
        if (revision !== this.revision || !this.sameViewer()) throw new Error('Playback cancelled');
        if (preferred && (preferred !== options.mediaSource.Id || !options.mediaSource.TranscodingUrl)) {
          var replacement = await this.playbackInfo(preferred, options.playerStartPositionTicks / TICKS || 0,
            options.mediaSource.DefaultAudioStreamIndex, options.mediaSource.DefaultSubtitleStreamIndex, null);
          if (revision !== this.revision || !this.sameViewer()) throw new Error('Playback cancelled');
          this.stopEncoding(options.playSessionId);
          Object.assign(options.mediaSource, replacement.MediaSources[0]);
          options.url = this.api.getUrl(options.mediaSource.TranscodingUrl);
          options.playSessionId = replacement.PlaySessionId;
          options.transcodingOffsetTicks = this.offsetFor(options.url, options.playerStartPositionTicks / TICKS || 0) * TICKS;
        }
        if (revision !== this.revision || !this.sameViewer()) throw new Error('Playback cancelled');
        var current = sources.find(function (s) { return field(s, 'Id') === options.mediaSource.Id; });
        // Jellyfin's static source id can differ from the provider's deterministic id.
        // Resolve it from the exact source-bound Path; never guess a different copy.
        if (!current) {
          var original = new URL(options.mediaSource.Path, this.api.serverAddress());
          var server = original.searchParams.get('serverId'), remote = original.searchParams.get('itemId');
          current = sources.find(function (s) { return field(s, 'StaticIdentity') === server + ':' + normalize(remote).replace(/-/g, ''); });
        }
        if (!current) throw new Error('Source is no longer available');
        this.policy = { pinned: !!(preferred || preset), once: sources.singleUpgrade === true,
          currentId: field(current, 'Id'), reference: current, audio: options.mediaSource.DefaultAudioStreamIndex,
          subtitle: options.mediaSource.DefaultSubtitleStreamIndex == null ? -1 : options.mediaSource.DefaultSubtitleStreamIndex,
          lastSwitch: Date.now(), rejected: {}, pendingId: null };
        this.qualityCap = null; this.lastQualityChange = 0; this.healthySince = Date.now();
        var position = options.playerStartPositionTicks / TICKS || 0;
        if (this.policy.once) {
          this.modeText.textContent = this.policy.pinned ? ' Manual copy' : ' Start small, upgrade once';
          this.policy.tried = position > 0 || field(current, 'AutoEligible') !== true;
          this.modeToggle.disabled = this.policy.pinned || !field(current, 'AutoEligible');
          if (this.policy.tried && !this.policy.pinned) this.modeText.textContent = this.modeToggle.disabled
            ? ' Current copy only' : ' Emergency fallback only';
          this.policy.owners = new Map(sources.filter(s => field(s, 'AutoEligible') === true)
            .map(s => [field(s, 'Id'), field(s, 'OwnerKey')]));
          if (this.policy.audio == null) {
            var audio = (field(current, 'Streams') || []).filter(s => field(s, 'Type') === 'Audio');
            if (audio.length === 1) this.policy.audio = field(audio[0], 'Index');
          }
          // Never replace a resume or manual selection with a different starter.
          if (this.enabled && !this.policy.pinned && position === 0) {
            var offer = starter(this.policy, sources, await this.clientLimit());
            if (revision !== this.revision || !this.sameViewer()) throw new Error('Playback cancelled');
            if (offer) await this.startSmaller(offer, options, revision);
          }
        }
        if (revision !== this.revision || !this.sameViewer()) throw new Error('Playback cancelled');
        this.initialOffset = options.transcodingOffsetTicks || 0;
        var initial;
        try {
          initial = await this.openSource(options.mediaSource, options.url, options.playSessionId,
            this.offsetFor(options.url, options.transcodingOffsetTicks / TICKS || 0), options.playerStartPositionTicks / TICKS || 0, this.opening.signal);
        } catch (error) {
          if (revision !== this.revision || !this.enabled || this.policy.pinned) throw error;
          initial = await this.recoverStartup(sources, options);
          options.mediaSource = initial.source; options.playSessionId = initial.session; options.url = initial.url;
        }
        if (revision !== this.revision || !this.sameViewer()) { this.disposeSource(initial); throw new Error('Playback cancelled'); }
        this.active = initial;
        initial.video.controls = true; initial.video.style.visibility = 'visible'; initial.video.muted = false;
        this.bind(initial);
        await initial.video.play();
        if (revision !== this.revision || this.active !== initial) return;
        if (this.policy.once) this.showControls();
        this.refreshTrackControls(); this.schedule();
      }
      async startSmaller(offer, options, revision) {
        var tracks = otherOwner(this.policy, offer.row);
        if (!tracks) return;
        var id = field(offer.row, 'Id'), pendingSession, api = this.api;
        try {
          var result = await this.boundedRequest(3000, signal => this.playbackInfo(id, 0, tracks.audio, tracks.subtitle, signal, offer));
          if (!result.PlaySessionId || result.PlaySessionId === options.playSessionId) return;
          pendingSession = result.PlaySessionId;
          var source = result.MediaSources[0];
          if (revision !== this.revision || !this.enabled || !this.sameViewer() || this.policy.pinned
              || !this.matchActual(offer.row, source, tracks)) return;
          var url = api.getUrl(source.TranscodingUrl);
          this.stopEncoding(options.playSessionId, api);
          options.mediaSource = source; options.url = url; options.playSessionId = pendingSession;
          options.transcodingOffsetTicks = 0;
          this.policy.currentId = id; this.policy.reference = offer.row;
          this.policy.audio = this.audioStreamIndex = tracks.audio;
          this.policy.subtitle = this.subtitleStreamIndex = tracks.subtitle;
          if ('audioStreamIndex' in options) options.audioStreamIndex = tracks.audio;
          if ('subtitleStreamIndex' in options) options.subtitleStreamIndex = tracks.subtitle;
          pendingSession = null;
        } catch (_) { /* Keep the original play if the smaller copy is unavailable. */ }
        finally { if (pendingSession) this.stopEncoding(pendingSession, api); }
      }
      matchActual(candidate, source, tracks) {
        if (!source || source.Id !== field(candidate, 'Id') || !source.TranscodingUrl || !source.MediaStreams) return false;
        if (this.policy.once && ((source.DefaultAudioStreamIndex != null && source.DefaultAudioStreamIndex !== tracks.audio)
            || (source.DefaultSubtitleStreamIndex != null && source.DefaultSubtitleStreamIndex !== tracks.subtitle))) return false;
        var actual = compatible(this.policy.reference, Object.assign({}, candidate, {
          RunTimeTicks: source.RunTimeTicks, Streams: source.MediaStreams
        }), this.policy.audio, this.policy.subtitle);
        return !!actual && actual.audio === tracks.audio && actual.subtitle === tracks.subtitle;
      }
      async recoverStartup(sources, options) {
        var position = options.playerStartPositionTicks / TICKS || 0;
        var revision = this.revision;
        for (var attempt = 0; attempt < 2 && this.enabled && revision === this.revision; attempt++) {
          var emergency = this.policy.once && nextOffer(this.policy, sources, await this.clientLimit(), true);
          var candidate = this.policy.once ? (emergency && emergency.row) : choose(this.policy, sources, Date.now(), true);
          if (!candidate) throw new Error('No replacement source is available');
          var entry = null;
          try {
            var tracks = compatible(this.policy.reference, candidate, this.policy.audio, this.policy.subtitle);
            if (!tracks) throw new Error('Replacement tracks do not match');
            var result = await this.playbackInfo(field(candidate, 'Id'), position, tracks.audio, tracks.subtitle, null);
            if (revision !== this.revision || !this.sameViewer()) throw new Error('Playback cancelled');
            var source = result.MediaSources && result.MediaSources[0];
            var url = this.api.getUrl(source.TranscodingUrl);
            var session = result.PlaySessionId || new URL(url, this.api.serverAddress()).searchParams.get('PlaySessionId');
            if (!session || session === options.playSessionId || source.Id !== field(candidate, 'Id')) throw new Error('Replacement unavailable');
            var actual = compatible(this.policy.reference, Object.assign({}, candidate, { RunTimeTicks: source.RunTimeTicks, Streams: source.MediaStreams }), this.policy.audio, this.policy.subtitle);
            if (!actual || actual.audio !== tracks.audio || actual.subtitle !== tracks.subtitle || revision !== this.revision || !this.sameViewer()) throw new Error('Replacement changed');
            entry = await this.openSource(source, url, session, this.offsetFor(url, position), position, this.opening && this.opening.signal);
            if (revision !== this.revision || !this.enabled) throw new Error('Playback cancelled');
            sources = await this.sources();
            if (revision !== this.revision || !this.enabled || !this.stillEligible(sources, candidate, tracks)) throw new Error('Replacement changed');
            this.policy.rejected[this.policy.currentId] = Date.now() + 120000;
            this.policy.audio = tracks.audio; this.policy.subtitle = tracks.subtitle;
            this.policy.currentId = field(candidate, 'Id'); this.policy.reference = candidate; this.policy.lastSwitch = Date.now();
            if (this.policy.once) this.policy.rescued = true;
            return entry;
          } catch (_) {
            if (entry) this.disposeSource(entry);
            if (revision !== this.revision) break;
            this.policy.rejected[field(candidate, 'Id')] = Date.now() + 60000;
          }
        }
        throw new Error('No replacement source is available');
      }
      stillEligible(sources, candidate, tracks) {
        if (!this.sameViewer()) return false;
        return sources.some(s => {
          if (field(s, 'Id') !== field(candidate, 'Id')) return false;
          var fresh = compatible(this.policy.reference, s, this.policy.audio, this.policy.subtitle);
          return fresh && fresh.audio === tracks.audio && fresh.subtitle === tracks.subtitle;
        });
      }
      offsetFor(url, fallback) {
        return /copytimestamps=true/i.test(url) || /\.m3u8(?:\?|$)/i.test(url) ? 0 : fallback;
      }
      createSurface() {
        var surface = document.createElement('div');
        surface.className = 'federation-adaptive-surface';
        // Colours come from the badge script's theme tokens (.federation-adaptive-*).
        surface.style.cssText = 'position:fixed;inset:0;z-index:10000;display:flex;align-items:center;justify-content:center;';
        var bar = this.bar = document.createElement('div'); bar.className = 'federation-adaptive-bar';
        bar.style.cssText = 'position:absolute;top:1rem;left:1rem;display:flex;gap:.7rem;align-items:center;z-index:2;padding:.6rem;max-width:calc(100% - 2rem);box-sizing:border-box;';
        ['pointermove', 'pointerdown', 'focusin', 'keydown'].forEach(event =>
          surface.addEventListener(event, () => { if (this.policy && this.policy.once) this.showControls(); }));
        var close = document.createElement('button'); close.className = 'emby-button raised'; close.textContent = 'Close player';
        close.onclick = () => this.deps.playbackManager.stop(this);
        var toggle = this.modeToggle = document.createElement('input'); toggle.type = 'checkbox'; toggle.checked = this.enabled;
        this.modeText = document.createTextNode(' Automatic server switching');
        var label = document.createElement('label'); label.append(toggle, this.modeText);
        toggle.onchange = () => {
          this.enabled = toggle.checked;
          if (!this.enabled) this.cancelPreparation();
          else this.schedule();
          try { localStorage.setItem(this.disabledKey, String(!this.enabled)); } catch (_) { /* session only */ }
        };
        var fullscreen = document.createElement('button'); fullscreen.className = 'emby-button raised'; fullscreen.textContent = 'Fullscreen';
        fullscreen.onclick = () => { if (document.fullscreenElement) document.exitFullscreen(); else if (surface.requestFullscreen) surface.requestFullscreen().catch(function () {}); };
        bar.append(close, label, fullscreen);
        this.audioSelect = document.createElement('select'); this.audioSelect.className = 'emby-select-withcolor'; this.audioSelect.setAttribute('aria-label', 'Audio track');
        this.audioSelect.onchange = () => this.deps.playbackManager.setAudioStreamIndex(Number(this.audioSelect.value), this);
        this.subtitleSelect = document.createElement('select'); this.subtitleSelect.className = 'emby-select-withcolor'; this.subtitleSelect.setAttribute('aria-label', 'Subtitle track');
        this.subtitleSelect.onchange = () => this.deps.playbackManager.setSubtitleStreamIndex(Number(this.subtitleSelect.value), this);
        bar.append(this.audioSelect, this.subtitleSelect);
        bar.style.flexWrap = 'wrap';
        this.notice = document.createElement('div'); this.notice.className = 'federation-adaptive-notice'; this.notice.setAttribute('role', 'status'); this.notice.setAttribute('aria-live', 'polite');
        this.notice.style.cssText = 'position:absolute;bottom:5rem;right:1rem;max-width:calc(100% - 2rem);box-sizing:border-box;overflow-wrap:anywhere;padding:.6rem;pointer-events:none;display:none;z-index:3;';
        surface.append(bar, this.notice); document.body.appendChild(surface); this.surface = surface;
      }
      showControls() {
        if (!this.bar) return;
        clearTimeout(this.barTimer);
        this.bar.removeAttribute('data-idle');
        this.barTimer = setTimeout(() => {
          if (this.bar && this.active && !this.active.video.paused) this.bar.setAttribute('data-idle', '1');
        }, 3500);
      }
      showNotice(text) {
        if (!this.notice) return;
        this.notice.textContent = text;
        this.notice.style.display = 'block';
        clearTimeout(this.noticeTimer);
        this.noticeTimer = setTimeout(() => { if (this.notice) this.notice.style.display = 'none'; }, 3500);
      }
      refreshTrackControls() {
        var source = this.active.source;
        [[this.audioSelect, 'Audio', source.DefaultAudioStreamIndex], [this.subtitleSelect, 'Subtitle', source.DefaultSubtitleStreamIndex]].forEach(function (group) {
          var select = group[0]; select.replaceChildren();
          if (group[1] === 'Subtitle') { var off = document.createElement('option'); off.value = '-1'; off.textContent = 'Subtitles off'; select.appendChild(off); }
          (source.MediaStreams || []).filter(function (s) { return s.Type === group[1]; }).forEach(function (s) {
            var option = document.createElement('option'); option.value = String(s.Index); option.textContent = s.DisplayTitle || s.Title || s.Language || group[1]; select.appendChild(option);
          });
          select.value = String(group[2] == null ? -1 : group[2]);
        });
      }
      async openSource(source, url, session, offset, at, signal, offer) {
        var parsed = new URL(url, this.api.serverAddress());
        if (parsed.origin !== new URL(this.api.serverAddress()).origin) throw new Error('Replacement must use the receiving server');
        parsed.searchParams.set('federationPrepared', '1');
        if (offer && offer.needsOwner) parsed.searchParams.set('federationOwnerOnly', '1');
        var video = document.createElement('video'); video.preload = 'auto'; video.playsInline = true; video.muted = true;
        video.style.cssText = 'position:absolute;width:100%;height:100%;object-fit:contain;visibility:hidden;';
        this.surface.appendChild(video);
        var entry = { video: video, source: source, url: parsed.href, session: session, offset: offset, hls: null, disposed: false, api: this.api };
        try {
          if (/\.m3u8(?:\?|$)/i.test(parsed.pathname + parsed.search)) {
            {
              var Hls = await loadHls(this.api);
              if (signal && signal.aborted) throw new Error('Playback cancelled');
              if (!Hls || !Hls.isSupported()) throw new Error('HLS is not supported');
              var options = hlsOptions(at - offset);
              // Select one rendition without enabling the HLS client's own
              // oscillating quality decisions on top of the one-time handoff.
              if (this.policy && this.policy.once && !this.policy.pinned && field(this.policy.reference, 'AutoEligible')) {
                options.autoStartLoad = false;
                if (!this.policy.tried || offer) {
                  // Do not download a minute of both copies while deciding.
                  options.maxBufferLength = 14;
                  options.maxMaxBufferLength = 20;
                  options.maxBufferSize = 32 * 1024 * 1024;
                }
              }
              entry.hls = new Hls(options);
              if (options.autoStartLoad === false) entry.hls.on(Hls.Events.MANIFEST_PARSED, (_, data) => {
                if (entry.disposed || !entry.hls) return;
                var index = data.levels.length - 1;
                if (offer) {
                  while (index >= 0 && data.levels[index].bitrate > offer.ceiling * 1.1) index--;
                  if (index < 0) { entry.error = true; return; }
                }
                entry.hls.startLevel = index;
                entry.hls.loadLevel = index;
                entry.hls.startLoad(Math.max(0, at - offset));
              });
              entry.hls.attachMedia(video); entry.hls.loadSource(parsed.href);
              entry.hls.on(Hls.Events.ERROR, (_, data) => {
                if (!data.fatal) return;
                if (this.restartLoading(entry, data)) return;
                clearTimeout(entry.reloadTimer);
                entry.reloadTimer = null;
                if (this.active === entry) this.schedule(true);
                entry.error = true;
                console.warn('[Federation] HLS playback failed', {
                  type: data.type, details: data.details,
                  status: data.response && data.response.code,
                  fragment: data.frag && data.frag.sn
                });
              });
            }
          } else video.src = parsed.href;
          var until = Date.now() + 18000;
          while (video.readyState < 1) {
            if (Date.now() >= until || entry.error || video.error || (signal && signal.aborted)) throw new Error('Replacement did not load');
            await delay(50, signal);
          }
          if (at - offset > 0.1) video.currentTime = Math.max(0, at - offset);
          return entry;
        } catch (error) { this.disposeSource(entry); throw error; }
      }
      // Keep the current MediaSource and its buffered timeline intact when
      // hls.js has exhausted its own retries on a transient network failure.
      // Never reload a manifest, switch a named file or bypass a refusal here.
      restartLoading(entry, failure) {
        if (entry !== this.active || entry.disposed || entry.error || entry.video.error || entry.video.ended ||
            !this.sameViewer() || !entry.hls || failure.type !== 'networkError' ||
            !['fragLoadError', 'fragLoadTimeOut', 'levelLoadError', 'levelLoadTimeOut'].includes(failure.details)) return false;
        var status = Number(failure.response && failure.response.code || 0);
        if (![0, 408, 502, 503, 504].includes(status)) return false;
        var network = failure.networkDetails;
        if (network && typeof network.getResponseHeader === 'function') {
          try { if (network.getResponseHeader('Retry-After') != null) return false; }
          catch (_) { return false; }
        }
        var headers = network && network.headers || failure.response && failure.response.headers;
        if (headers && (typeof headers.get === 'function' ? headers.get('Retry-After') != null :
          Object.keys(headers).some(key => key.toLowerCase() === 'retry-after'))) return false;
        if (entry.reloadTimer != null) return true;
        var now = Date.now();
        if (!entry.reloadUntil || now >= entry.reloadUntil) {
          entry.reloadUntil = now + 45000;
          entry.reloads = 0;
        }
        if (entry.reloads >= 2) return false;
        var delayMs = entry.reloads++ === 0 ? 250 : 900;
        entry.reloadTimer = setTimeout(() => {
          entry.reloadTimer = null;
          if (entry !== this.active || entry.disposed || entry.error || entry.video.error || entry.video.ended || !this.sameViewer()) return;
          try {
            // Use the current playhead, including a seek made during the gap.
            // skipSeekToStartPosition preserves queued frames and pause state.
            entry.hls.startLoad(Math.max(0, entry.video.currentTime), true);
          } catch (_) {
            entry.error = true;
            this.schedule(true);
          }
        }, delayMs);
        return true;
      }
      bind(entry) {
        var video = entry.video;
        ['timeupdate', 'pause', 'volumechange', 'waiting'].forEach((name) => video.addEventListener(name, () => {
          if (this.active !== entry) return;
          if (name === 'pause' && this.policy && this.policy.once) this.showControls();
          if (name === 'timeupdate' && !video.seeking && !video.error && !entry.error && video.readyState >= 2 && entry.confirmed !== video.currentTime + entry.offset) { entry.confirmed = video.currentTime + entry.offset; this.waitingAt = 0; if (!this.healthySince) this.healthySince = Date.now(); this.lastTime = this.currentTime(); }
          if (name === 'waiting' && !video.seeking && !this.waitingAt) {
            this.waitingAt = Date.now(); this.healthySince = 0;
            // A short pause can heal on its own. A persistent stall should
            // not have to wait for the next ten-second ranking poll.
            clearTimeout(entry.stallTimer);
            var started = this.waitingAt;
            entry.stallTimer = setTimeout(() => {
              if (this.active === entry && this.waitingAt === started && !video.seeking && !video.paused &&
                  bufferedAhead(video, video.currentTime) < 1 && this.sameViewer()) this.schedule(true);
            }, 3250);
            console.debug('[Federation] Playback waiting', { bufferedSeconds: Math.round(bufferedAhead(video, video.currentTime) * 10) / 10 });
          }
          this.emit(name);
        }));
        video.addEventListener('playing', () => { if (this.active === entry) { this.waitingAt = 0; if (!this.healthySince) this.healthySince = Date.now(); this.emit('unpause'); } });
        video.addEventListener('seeking', () => {
          if (this.active !== entry) return;
          // A ranking result for the old position cannot move the viewer
          // back there or consume a recovery attempt after a deliberate skip.
          entry.seekGeneration = (entry.seekGeneration || 0) + 1;
          entry.confirmed = 0;
          this.waitingAt = 0; this.healthySince = 0; clearTimeout(entry.stallTimer);
          this.cancelPreparation();
        });
        video.addEventListener('error', () => { if (this.active === entry) { entry.error = true; this.schedule(true); } });
        video.addEventListener('ended', () => { if (this.active === entry) { this.lastTime = this.currentTime(); this.emit('stopped'); this.cleanup(); } });
      }
      schedule(immediate) {
        clearTimeout(this.timer);
        if (!this.active) return;
        var revision = this.revision;
        var once = this.policy && this.policy.once;
        if (once && (this.policy.pinned || this.policy.rescued || (!immediate && this.policy.tried))) return;
        var wait = once && !this.policy.checked ? 3000 : 9000 + Math.random() * 2000;
        this.timer = setTimeout(() => this.evaluate().finally(() => {
          if (revision !== this.revision) return;
          // A failure during a trial might already have fired the error
          // handler while it was still busy. Allow exactly one recovery wakeup.
          if (once && this.active && this.active.error && this.policy.tried && !this.policy.rescued && !this.policy.rescueQueued) {
            this.policy.rescueQueued = true;
            this.schedule(true);
          } else this.schedule();
        }), immediate ? 0 : wait);
      }
      async evaluate() {
        if (!this.enabled || !this.active || this.active.reloadTimer != null || this.policy.pinned || this.preparing || this.evaluating || document.fullscreenElement === this.active.video
          || document.pictureInPictureElement === this.active.video || (this.paused() && !this.active.error)) return;
        if (this.active.video.seeking) return;
        var revision = this.revision, entry = this.active, seekGeneration = entry.seekGeneration;
        this.evaluating = true;
        try {
          var sources = await this.sources();
          if (revision !== this.revision || entry !== this.active || entry.video.seeking
              || seekGeneration !== entry.seekGeneration || !this.sameViewer()) return;
          var failed = this.active.error || !sources.some((s) => field(s, 'Id') === this.policy.currentId)
            || (this.waitingAt && Date.now() - this.waitingAt > 3000 && bufferedAhead(this.active.video, this.active.video.currentTime) < 1);
          var current = sources.find((s) => field(s, 'Id') === this.policy.currentId);
          var healthyMs = !failed && this.healthySince ? Date.now() - this.healthySince : 0;
          if (!this.enabled || (failed && Date.now() < (this.nextRecovery || 0))) return;
          if (this.policy.once) {
            // Only a persistent stall or a playback failure can break a lock.
            // A ranking change alone never causes a downgrade.
            if (sources.singleUpgrade !== true || this.policy.rescued || !(entry.confirmed > 0)) return;
            var emergency = !!entry.error || (this.waitingAt && Date.now() - this.waitingAt > 3000
              && bufferedAhead(entry.video, entry.video.currentTime) < 1);
            if (!emergency && (this.policy.tried || failed || this.waitingAt || healthyMs < 2000
                || document.hidden || entry.video.playbackRate !== 1
                || field(this.policy.reference, 'RunTimeTicks') / TICKS - entry.confirmed < 22)) return;
            var limit = await this.clientLimit();
            if (!limit || revision !== this.revision || entry !== this.active || entry.video.seeking
                || seekGeneration !== entry.seekGeneration || !this.enabled || !this.sameViewer()) return;
            // A fresh response can remove a permission, budget or matching owner.
            if (!emergency && (!current || field(current, 'OwnerKey') !== field(this.policy.reference, 'OwnerKey')
                || field(current, 'AutoEligible') !== true || !compatible(this.policy.reference, current, this.policy.audio, this.policy.subtitle))) return;
            var offer = nextOffer(this.policy, sources, limit, !!emergency);
            this.policy.checked = (this.policy.checked || 0) + 1;
            if (!offer) {
              if (this.policy.checked >= 3) this.policy.tried = true;
              return;
            }
            if (emergency) this.policy.rescued = true;
            else {
              this.policy.tried = true;
              this.showNotice('Checking a sharper copy · up to ' + (offer.ceiling / 1000000).toFixed(1) + ' Mbps');
            }
            await this.prepare(offer.row, !!emergency, offer);
            return;
          }
          // A stall calls for fewer bits, not the highest score at any cost.
          // Full host loss can still use the best compatible original.
          var choices = failed && current && !this.active.error
            ? sources.filter(s => field(s, 'Id') === this.policy.currentId
                || (field(s, 'Bitrate') > 0 && field(s, 'Bitrate') < field(current, 'Bitrate')))
            : sources;
          var next = choose(this.policy, choices, Date.now(), failed);
          if (failed) {
            if (!(this.active.confirmed > 0) || this.failures >= 2) return;
            this.nextRecovery = Date.now() + 30000;
            this.failures = (this.failures || 0) + 1;
            if (next) await this.prepare(next, true);
            else if (current && !this.active.error) await this.adjustQuality(current, true, 0);
          } else {
            if (healthyMs > 60000) this.failures = 0;
            if (current && await this.adjustQuality(current, false, healthyMs)) return;
            if (next && entry === this.active && !entry.video.seeking && entry.seekGeneration === seekGeneration) await this.prepare(next, false);
          }
        } catch (_) { /* A ranking service outage must not stop a playable stream. */ }
        finally { if (revision === this.revision) this.evaluating = false; }
      }
      async adjustQuality(source, failed, healthyMs) {
        var now = Date.now();
        if (now - this.lastQualityChange < 45000) return false;
        var defaultCap = this.deps.playbackManager.getMaxStreamingBitrate(this);
        var nextCap = nextQualityCap(this.qualityCap, defaultCap, failed, healthyMs);
        if (!nextCap) return false;
        var previous = this.qualityCap;
        this.qualityCap = nextCap;
        this.lastQualityChange = now;
        try {
          await this.prepare(source, failed);
          return true;
        } catch (_) {
          this.qualityCap = previous;
          return false;
        }
      }
      async prepare(next, failed, offer) {
        if (this.preparing || !this.active) return;
        var preparation = { abort: new AbortController(), candidate: null, lease: null, revision: this.revision };
        this.preparing = preparation;
        var api = this.api;
        var signal = preparation.abort.signal;
        var timeout = setTimeout(() => preparation.abort.abort(), 20000);
        try {
          var grant = await this.request('Preparation', 'POST', signal); preparation.lease = field(grant, 'Lease');
          if (!preparation.lease || signal.aborted || preparation.revision !== this.revision || !this.sameViewer()) throw new Error('Inactive preparation');
          var tracks = compatible(this.policy.reference, next, this.policy.audio, this.policy.subtitle);
          if (!tracks) throw new Error('Tracks no longer match');
          var current = this.active;
          var clock = () => failed
            ? Math.max(current.confirmed, offer && Number.isFinite(current.video.currentTime) ? current.video.currentTime + current.offset : 0)
            : current.video.currentTime + current.offset;
          var position = clock() + (failed ? 0 : (offer ? 6 : 2) * current.video.playbackRate);
          var result = await this.playbackInfo(field(next, 'Id'), position, tracks.audio, tracks.subtitle, signal, offer);
          var source = result.MediaSources && result.MediaSources[0];
          if (!source || source.Id !== field(next, 'Id') || !source.TranscodingUrl) throw new Error('Replacement unavailable');
          if (!this.matchActual(next, source, tracks)) throw new Error('Replacement metadata changed');
          var url = this.api.getUrl(source.TranscodingUrl);
          preparation.session = result.PlaySessionId || new URL(url, this.api.serverAddress()).searchParams.get('PlaySessionId');
          if (!preparation.session || preparation.session === current.session) {
            preparation.session = null;
            throw new Error('Expected a fresh play');
          }
          if (signal.aborted || this.active !== current || !this.sameViewer()) throw new Error('Preparation cancelled');
          var opened = performance.now();
          var entry = await this.openSource(source, url, preparation.session, this.offsetFor(url, position), position, signal, offer);
          preparation.candidate = entry;
          entry.video.playbackRate = current.video.playbackRate;
          // Buffer the projected position while the old source remains audible.
          while (true) {
            if (entry.error || entry.video.error || signal.aborted || this.active !== current || current.video.paused && !failed) throw new Error('Replacement failed');
            var at = clock() - entry.offset;
            if (offer && !failed && (document.hidden || this.waitingAt || current.video.seeking
                || current.video.playbackRate !== 1 || current.video.ended || current.error)) throw new Error('Original needs the connection');
            if (offer && entry.video.videoHeight > offer.height) throw new Error('Replacement exceeded the picture limit');
            if (at >= 0 && (offer && !failed ? upgradeReady(entry, current, (performance.now() - opened) / 1000, at, position - entry.offset)
                : bufferedAhead(entry.video, at) >= 2 && entry.video.readyState >= 3)) {
              entry.video.currentTime = at;
              await playPrepared(entry.video, signal);
              break;
            }
            await delay(100, signal);
          }
          // Validate permission/source membership again immediately before handoff.
          var fresh = await this.sources(signal);
          if (!this.stillEligible(fresh, next, tracks)) throw new Error('Replacement permission changed');
          if (offer) {
            var replacement = fresh.find(s => field(s, 'Id') === field(next, 'Id'));
            var live = oneOffer(replacement, await this.clientLimit(), failed);
            if (!fresh.singleUpgrade || !live || !live.viable || live.ceiling < offer.ceiling
                || live.needsOwner !== offer.needsOwner || field(replacement, 'OwnerKey') !== field(next, 'OwnerKey')
                || !otherOwner(this.policy, replacement, failed)) throw new Error('Replacement conditions changed');
          }
          await alignPrepared(entry, current, clock, offer && !failed, signal);
          if (signal.aborted || preparation.revision !== this.revision || this.active !== current || !this.enabled || !this.sameViewer()) throw new Error('Preparation cancelled');
          if (offer && !failed && (current.video.paused || current.video.seeking || current.video.ended || current.error
              || document.fullscreenElement === current.video || document.pictureInPictureElement === current.video
              || document.hidden || this.waitingAt || current.video.playbackRate !== 1
              || !upgradeReady(entry, current, (performance.now() - opened) / 1000, clock() - entry.offset, position - entry.offset)))
            throw new Error('No longer ready for a stable upgrade');
          entry.video.volume = current.video.volume;
          var muted = current.video.muted;
          entry.video.controls = true; this.bind(entry);
          this.active = entry; current.video.muted = true; entry.video.muted = muted;
          if (offer) {
            this.policy.delivered = offer.deliver;
            this.policy.upgraded = !failed;
            this.policy.tried = true;
            if (failed) this.policy.rescued = true;
          }
          entry.video.style.visibility = 'visible'; current.video.style.visibility = 'hidden'; current.video.pause();
          if (failed) this.policy.rejected[this.policy.currentId] = Date.now() + 120000;
          this.waitingAt = 0; this.healthySince = Date.now();
          this.policy.currentId = field(next, 'Id'); this.policy.reference = next;
          this.policy.audio = tracks.audio; this.policy.subtitle = tracks.subtitle; this.policy.lastSwitch = Date.now(); this.policy.pendingId = null;
          this.audioStreamIndex = tracks.audio; this.subtitleStreamIndex = tracks.subtitle;
          if (this.streamInfo) { this.streamInfo.mediaSource = source; this.streamInfo.playSessionId = entry.session; this.streamInfo.url = entry.url; }
          preparation.candidate = null; preparation.session = null;
          this.disposeSource(current); this.refreshTrackControls(); this.emit('timeupdate');
          this.showNotice(offer ? (failed ? 'Staying on the lighter copy' : 'Upgraded to ' + entry.video.videoHeight + 'p')
            : 'Switched to ' + field(next, 'Name'));
        } catch (_) {
          if (!preparation.cancelled && preparation.revision === this.revision && this.policy) {
            this.policy.rejected[field(next, 'Id')] = Date.now() + 60000;
            if (offer && !failed && this.active && !this.active.error) this.showNotice('Keeping the current copy for smooth playback');
          }
        }
        finally {
          clearTimeout(timeout);
          if (preparation.candidate) this.disposeSource(preparation.candidate);
          else if (preparation.session) this.stopEncoding(preparation.session, api);
          if (preparation.lease) fetch(api.getUrl('Plugins/Federation/Adaptive/Preparation/' + encodeURIComponent(String(preparation.lease))), { method: 'DELETE', headers: { Authorization: this.authorization(api) } }).catch(function () {});
          if (this.preparing === preparation) {
            this.preparing = null;
            if (offer && this.active && this.active.hls && this.active.hls.config && preparation.revision === this.revision) {
              var defaults = hlsOptions(0);
              ['maxBufferLength', 'maxMaxBufferLength', 'maxBufferSize'].forEach(k => { this.active.hls.config[k] = defaults[k]; });
            }
            if (offer && !failed && this.policy && !this.policy.upgraded && preparation.revision === this.revision) {
              if (preparation.cancelled) this.policy.tried = false;
            }
          }
        }
      }
      stopEncoding(session, api) {
        api = api || this.api;
        if (session && api) fetch(api.getUrl('Videos/ActiveEncodings', { deviceId: api.deviceId(), playSessionId: session }),
          { method: 'DELETE', headers: { Authorization: this.authorization(api) } }).catch(function () {});
      }
      disposeSource(entry) {
        if (!entry || entry.disposed) return; entry.disposed = true;
        clearTimeout(entry.stallTimer); clearTimeout(entry.reloadTimer);
        if (entry.hls) entry.hls.destroy();
        entry.video.pause(); entry.video.removeAttribute('src'); entry.video.load(); entry.video.remove(); this.stopEncoding(entry.session, entry.api);
      }
      cancelPreparation() { if (this.preparing) { this.preparing.cancelled = true; this.preparing.abort.abort(); } }
      cleanup() {
        this.nextRecovery = 0; this.failures = 0; this.waitingAt = 0;
        this.streamInfo = null;
        this.revision++; this.evaluating = false;
        if (this.opening) this.opening.abort();
        this.pending.forEach(control => control.abort()); this.pending.clear();
        clearTimeout(this.timer); clearTimeout(this.noticeTimer); clearTimeout(this.barTimer);
        this.bar = null; this.notice = null;
        this.cancelPreparation();
        var old = this.active; this.active = null; this.disposeSource(old);
        if (this.surface) this.surface.remove(); this.surface = null;
      }
      stop() { this.lastTime = this.currentTime(); this.emit('stopped'); this.cleanup(); return Promise.resolve(); }
      destroy() { this.cleanup(); }
    };
  };
}());
