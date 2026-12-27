"use strict";

// Dice Dragons couch co-op: the phone's sound effects, as window.PhoneSfx.
//   PhoneSfx.unlock()            call from a user gesture (also hooked here on the first touch, tap or key)
//   PhoneSfx.play(name, volume)  click, toggle, roll, land, bust, hot, turn, lucky; volume 0..1 on top of the mix
//   PhoneSfx.setVolume(v)        0..1, remembered in localStorage "dd.sfxVol"
// Plain WebAudio (no <audio> elements, so a tap sounds at once). Browsers keep audio muted until a touch (iOS
// Safari most of all), so the files are fetched and decoded only after the first unlock: the first tap is silent.
// Anything that fails leaves the page silent, never broken. Sources and licences: sfx/LICENSE.txt.
(() => {
  const FILES = {
    click: "click.wav",   // any button (Slap Soccer's ui_button: Kenney switch_004)
    toggle: "toggle.wav", // a die picked or put back (Slap Soccer's ui_toggle: Kenney switch_002)
    roll: "roll.wav",     // the dice start tumbling, 0.55 s
    land: "land.wav",     // one die lands, very short; several play 50 ms apart
    bust: "bust.mp3",     // NO DICE
    hot: "hot.mp3",       // HOT DICE
    turn: "turn.mp3",     // YOUR TURN
    lucky: "lucky.mp3",   // a Lucky Strike lands
  };
  // [loudness, pitch spread] per sound. Taps are quiet (Juice 1, they repeat all game); events are louder.
  const MIX = {
    click: [0.5, 0.08], toggle: [0.5, 0.08], roll: [0.6, 0.05], land: [0.4, 0.12],
    bust: [0.7, 0], hot: [0.75, 0], turn: [0.8, 0], lucky: [0.9, 0],
  };
  const VOL_KEY = "dd.sfxVol";

  const clamp01 = v => Math.max(0, Math.min(1, v));
  const buffers = {};
  let ctx = null, out = null, loading = false;
  let volume = 1;
  try {
    const saved = parseFloat(localStorage.getItem(VOL_KEY));
    if (isFinite(saved)) volume = clamp01(saved);
  } catch { /* a private tab: full volume */ }

  // Old Safari only has the callback form of decodeAudioData.
  const decode = data => new Promise((resolve, reject) => {
    const p = ctx.decodeAudioData(data, resolve, reject);
    if (p && typeof p.then === "function") p.then(resolve, reject);
  });

  function load() {
    if (loading || !ctx || typeof fetch !== "function") return;
    loading = true;
    Object.keys(FILES).forEach(name => {
      fetch(`sfx/${FILES[name]}`)
        .then(response => { if (!response.ok) throw new Error(String(response.status)); return response.arrayBuffer(); })
        .then(decode)
        .then(buffer => { buffers[name] = buffer; })
        .catch(() => { /* that one stays silent */ });
    });
  }

  function unlock() {
    try {
      if (!ctx) {
        const Context = window.AudioContext || window.webkitAudioContext;
        if (!Context) return;
        // Mix with the player's own music instead of stopping it, and leave the ringer switch its say (Safari 17+).
        try { if (navigator.audioSession) navigator.audioSession.type = "ambient"; } catch { /* older browsers */ }
        ctx = new Context();
        out = ctx.createGain();
        out.gain.value = volume;
        out.connect(ctx.destination);
      }
      if (ctx.state !== "running") {
        const resumed = ctx.resume && ctx.resume();
        if (resumed && typeof resumed.catch === "function") resumed.catch(() => {});
        // Older iOS only unlocks once something has played inside the gesture: one silent sample.
        const prime = ctx.createBufferSource();
        prime.buffer = ctx.createBuffer(1, 1, 22050);
        prime.connect(ctx.destination);
        prime.start(0);
      }
      load();
    } catch { /* no sound is fine */ }
  }

  function play(name, vol = 1) {
    try {
      const buffer = buffers[name];
      if (!ctx || !buffer || ctx.state !== "running" || document.hidden || volume <= 0) return;
      const mix = MIX[name] || [1, 0];
      const source = ctx.createBufferSource(), gain = ctx.createGain();
      source.buffer = buffer;
      if (mix[1]) source.playbackRate.value = 1 + (Math.random() * 2 - 1) * mix[1];
      gain.gain.value = Math.max(0, mix[0] * vol);
      source.connect(gain);
      gain.connect(out);
      source.start(0);
    } catch { /* no sound is fine */ }
  }

  function setVolume(v) {
    volume = clamp01(Number(v) || 0);
    try { localStorage.setItem(VOL_KEY, String(volume)); } catch { /* a private tab: it only lasts this visit */ }
    if (out) out.gain.value = volume;
  }

  for (const type of ["pointerdown", "touchend", "click", "keydown"])
    document.addEventListener(type, unlock, { capture: true, passive: true });

  window.PhoneSfx = { unlock, play, setVolume, get volume() { return volume; } };
})();
