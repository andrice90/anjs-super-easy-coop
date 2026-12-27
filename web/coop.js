// The game's side of co-op for web games. With server.mjs running it also gets phones and players on other PCs. Opened without
// it (a plain static page) it's couch co-op with keyboards and controllers, and the game's code is the same.
//
//   import { connect } from "./coop/coop.js";
//   const coop = await connect(config);
//   coop.on("start", () => { ...new game... });
//   coop.on("join", seat => { ...put them in... });      also at the start, once for each player
//   coop.on("leave", seat => { ...take them out... });
//   each frame:  coop.update();  for (const p of coop.playing) p.input.moveX, p.pressed("A")
//
// One screen is the host: the game runs there. Guests draw what the host shares:
//   if (coop.isHost) coop.share(whatToDraw); else draw(coop.shared);

import { Session, BUTTONS, readConfig, scale } from "./session.js";

const DEAD_ZONE = 0.18, STALE_MS = 1000, SEND_MS = 33, REDIAL_MS = 1000;
export const KEYBOARDS = {
  keyboard: { name: "WASD", up: "KeyW", down: "KeyS", left: "KeyA", right: "KeyD", A: "Space", B: "KeyE", X: "KeyQ", Y: "KeyF", L: "KeyZ", R: "KeyC", Start: "Enter" },
  keyboard2: { name: "ARROWS", up: "ArrowUp", down: "ArrowDown", left: "ArrowLeft", right: "ArrowRight", A: "Slash", B: "Period", X: "Comma", Y: "KeyM", Start: "NumpadEnter" },
}; // no Ctrl: with the other player's W it closes the tab. A game with other keys changes these before connect()
const MOUSE = { 0: ["X", "R2"], 2: ["R"] };
const PAD_BUTTONS = { 0: "A", 1: "B", 2: "X", 3: "Y", 4: "L", 5: "R", 6: "L2", 7: "R2", 8: "Select", 9: "Start", 12: "Up", 13: "Down", 14: "Left", 15: "Right" };
const bit = name => 1 << BUTTONS.indexOf(name);
const noInput = () => ({ moveX: 0, moveY: 0, aimX: 0, aimY: 0, lookX: 0, lookY: 0, held: 0, pressed: 0 });

class Seat {
  constructor() { this.input = noInput(); this.next = noInput(); this.fedAt = -Infinity; }
  /** Went down since the last update. */
  pressed(button) { return (this.input.pressed & bit(button)) !== 0; }
  held(button) { return (this.input.held & bit(button)) !== 0; }

  feed([moveX, moveY, aimX, aimY, lookX, lookY, held, pressed]) {
    const n = this.next, length = Math.max(1, Math.hypot(moveX, moveY)), aim = Math.max(1, Math.hypot(aimX, aimY));
    n.pressed |= pressed | (held & ~n.held);
    n.held = held;
    n.moveX = moveX / length; n.moveY = moveY / length; n.aimX = aimX / aim; n.aimY = aimY / aim;
    n.lookX += lookX; n.lookY += lookY;
    this.fedAt = performance.now();
  }
  sample() {
    if (performance.now() - this.fedAt > STALE_MS) this.next = { ...noInput(), pressed: this.next.pressed };
    this.input = { ...this.next };
    this.next.pressed = this.next.lookX = this.next.lookY = 0;
  }
}

class Coop {
  constructor(config, link) {
    this.config = readConfig(config);
    this.seats = [];
    this.phase = "lobby";
    this.paused = false;
    this.result = "";
    this.blocker = "";
    this.info = {};
    this.vote = null;
    this.shared = null;
    this.isHost = true;
    this.online = false;
    /** Set to move bots: seat => ({ moveX, moveY, held: ["A"] }) */
    this.botInput = null;
    /** Set for a game that's aimed with the mouse: seat => [x, y], where that player is on the page. The mouse is the WASD player's. */
    this.aimFrom = null;
    /** Nobody else at this PC: both sides of the keyboard and every pad are the one player's. */
    this.alone = !this.config.modes.controllers;
    this.mouse = { x: 0, y: 0, lookX: 0, lookY: 0, held: 0, pressed: 0, used: false };
    this.handlers = {};
    this.told = {};
    this.keys = new Set();
    this.keysPressed = new Set();
    this.link = link;
    this.sentAt = 0;
    this.outbox = new Map();
    addEventListener("keydown", e => {
      if (e.target.closest && e.target.closest("input, textarea")) return;
      if (!e.repeat) { this.keys.add(e.code); this.keysPressed.add(e.code); }
      if (Object.values(KEYBOARDS).some(k => Object.values(k).includes(e.code))) e.preventDefault(); // no scrolling by arrow or space
    });
    addEventListener("keyup", e => this.keys.delete(e.code));
    addEventListener("blur", () => { this.keys.clear(); this.mouse.held = 0; });
    const mouse = this.mouse, bits = e => (MOUSE[e.button] || []).reduce((b, name) => b | bit(name), 0);
    addEventListener("pointermove", e => {
      mouse.x = e.clientX; mouse.y = e.clientY; mouse.used = true;
      if (document.pointerLockElement) { mouse.lookX += e.movementX; mouse.lookY -= e.movementY; }
    });
    addEventListener("mousedown", e => { if (!(e.target.closest && e.target.closest("button, input, a, .coop-lobby"))) { mouse.held |= bits(e); mouse.pressed |= bits(e); } });
    addEventListener("mouseup", e => { mouse.held &= ~bits(e); });
    addEventListener("contextmenu", e => { if (this.usesMouse) e.preventDefault(); });
  }

  on(event, run) { (this.handlers[event] ||= []).push(run); return this; }
  emit(event, ...args) { for (const run of this.handlers[event] || []) run(...args); }
  send(message) { this.link.send(message); }

  get usesMouse() { return !!(this.aimFrom || document.pointerLockElement); }
  get playing() { return this.seats.filter(s => s.playing); }
  seat(id) { return this.seats.find(s => s.id === id); }
  isLocal(seat) { return seat.screen === this.screen; }
  /** How much bigger a number gets with this many players (config.scaling). */
  scale(what, players = this.playing.length) {
    if (!(what in this.config.scaling) && !this.told["scale " + what]) { this.told["scale " + what] = () => { }; console.warn(`Co-op: "${what}" isn't in the config's scaling, so it never grows`); }
    return scale(this.config, what, players);
  }

  // The game (host)
  start() { this.send({ t: "start" }); }
  /** One player with every device here, straight into the game: for a title screen's own PLAY. False if others are in the lobby. */
  playSolo() {
    if (!this.isHost || this.phase === "playing" || this.seats.some(s => s.screen !== this.screen)) return false;
    this.alone = true;
    this.send({ t: "solo", key: "keyboard" });
    return true;
  }
  end(result) { this.send({ t: "end", result }); }
  toLobby() { this.send({ t: "lobby" }); }
  pause(on) { this.send({ t: "pause", on }); }
  addBot() { this.send({ t: "addBot" }); }
  removeBot() { this.send({ t: "removeBot" }); }
  kick(seat) { this.send({ t: "kick", seat: seat.id }); }
  /** What a player sees on their phone: { title, text, yourTurn, choices: [{ label, k, a, b, on, off, style }], stats: [["HP", 3]] } */
  view(seat, view) {
    const clean = { title: "", text: "", yourTurn: false, ...view, stats: (view.stats || []).map(([l, v]) => [l, String(v)]), choices: (view.choices || []).map(c => ({ a: 0, b: 0, on: false, off: false, style: "", ...c })) };
    const text = JSON.stringify(clean);
    if (text === seat.sentView) return;
    seat.sentView = text;
    this.send({ t: "view", seat: seat.id, view: clean });
  }
  buzz(seat, ...pattern) { this.send({ t: "buzz", seat: seat && seat.id, p: pattern }); }
  openVote(title, options, seconds, done) { this.voteDone = done; this.send({ t: "openVote", title, options, seconds }); }
  /** Everything a guest needs to draw this moment. Send it each frame: it goes out about 30 times a second, and only if there are guests. */
  share(data) { this.shared = this.toShare = data; }
  announce(name, data) { this.send({ t: "announce", name, data }); }

  // Any screen
  join(key, name) { this.send({ t: "join", key, source: key.startsWith("pad") ? "pad" : "keyboard", name }); }
  leave(seat) { this.send({ t: "leave", seat: seat.id }); }
  setName(seat, v) { this.send({ t: "name", seat: seat.id, v }); }
  nextColor(seat, by = 1) { this.send({ t: "color", seat: seat.id, v: by }); }
  setCharacter(seat, v) { this.send({ t: "character", seat: seat.id, v }); }
  setReady(seat, on) { this.send({ t: "ready", seat: seat.id, on }); }
  castVote(seat, v) { this.send({ t: "vote", seat: seat.id, v }); }
  emote(seat, v) { this.send({ t: "emote", seat: seat.id, v }); }
  choose(seat, c) { this.send({ t: "do", seat: seat.id, k: c.k, a: c.a, b: c.b }); }
  /** A guest's message to the host, and announce's answer to everyone: coop.hear("name", (data, fromScreen) => ...). */
  tell(name, data) { this.send({ t: "tell", name, data }); }
  hear(name, run) { this.told[name] = run; }

  receive(m) {
    switch (m.t) {
      case "welcome": this.screen = m.screen; this.isHost = m.host === m.screen; this.config = m.config; break;
      case "session": this.onSession(m); break;
      case "input": { const s = this.seat(m.seat); if (s) s.feed(m.i); break; }
      case "shared": this.shared = m.data; break;
      case "told": case "announced": if (this.told[m.name]) this.told[m.name](m.data, m.from); break;
      case "chose": { const s = this.seat(m.seat); if (s) this.emit("chose", s, m.k, m.a, m.b); break; }
      case "emote": { const s = this.seat(m.seat); if (s) this.emit("emote", s, this.config.emotes[m.emote]); break; }
      case "voted": { const done = this.voteDone; this.voteDone = null; if (done) done(m.winner); break; }
      case "refused": if (this.phase === "lobby") this.alone = !this.config.modes.controllers; this.emit("refused", m.why); break;
    }
  }

  onSession(m) {
    const wasPhase = this.phase, before = this.seats, wasPlaying = new Set(this.playing);
    this.seats = m.seats.map(s => Object.assign(before.find(o => o.id === s.id) || new Seat(), s)); // the same object, so what the game hung on it stays
    this.phase = m.phase; this.paused = m.paused; this.result = m.result; this.blocker = m.blocker; this.info = m.info; this.vote = m.vote;
    this.isHost = m.host === this.screen;
    if (this.phase === "playing" && wasPhase !== "playing") { wasPlaying.clear(); for (const s of this.seats) s.sentView = null; this.emit("start"); }
    if (this.phase === "playing") {
      for (const s of this.playing) if (!wasPlaying.has(s)) this.emit("join", s);
      for (const s of wasPlaying) if (!this.playing.includes(s)) this.emit("leave", s);
    }
    if (this.phase === "ended" && wasPhase === "playing") this.emit("end", this.result);
    if (this.phase === "lobby" && wasPhase !== "lobby") { this.shared = null; this.alone = !this.config.modes.controllers; this.emit("lobby"); }
    this.emit("change");
  }

  /** Call once at the start of every frame: it reads this PC's devices and settles everyone's controls. */
  update() {
    this.link.tick();
    this.newPads = [];
    this.confirms = new Set(); // seats that pressed A or Start here, for menus: input itself is for the game
    this.wantsPause = this.keysPressed.has("Escape");
    this.wantsSolo = this.keysPressed.has(KEYBOARDS.keyboard.Start);
    const all = Object.keys(KEYBOARDS).map(key => [key, this.readKeyboard(KEYBOARDS[key])]);
    if (this.usesMouse) this.addMouse(all[0][1]);
    for (const pad of navigator.getGamepads ? navigator.getGamepads() : []) if (pad && pad.connected) all.push(["pad" + pad.index, this.readPad(pad)]);
    for (const [key, i] of all) if (key.startsWith("pad")) {
      if (i[6] & bit("Start") & ~(this["start " + key] || 0) && (this.alone || this.seats.some(s => s.screen === this.screen && s.key === key && s.playing))) this.wantsPause = true;
      this["start " + key] = i[6];
    }
    if (this.alone) this.device("keyboard", all.map(([, i]) => i).reduce((sum, i) => {
      for (const at of [0, 2]) if (i[at] || i[at + 1]) { sum[at] = i[at]; sum[at + 1] = i[at + 1]; }
      return [...sum.slice(0, 4), sum[4] + i[4], sum[5] + i[5], sum[6] | i[6], sum[7] | i[7]];
    }));
    else for (const [key, i] of all) this.device(key, i);
    this.keysPressed.clear();
    this.mouse.pressed = this.mouse.lookX = this.mouse.lookY = 0;
    if (this.isHost && this.botInput)
      for (const s of this.playing) if (s.bot) {
        const i = this.botInput(s) || {};
        s.feed([i.moveX || 0, i.moveY || 0, i.aimX || 0, i.aimY || 0, 0, 0, (i.held || []).reduce((b, name) => b | bit(name), 0), 0]);
      }
    for (const s of this.seats) s.sample();
    if (performance.now() - this.sentAt < SEND_MS) return;
    this.sentAt = performance.now();
    if (this.outbox.size) { this.send({ t: "input", s: [...this.outbox].map(([id, i]) => [id, ...i]) }); this.outbox.clear(); }
    if (this.toShare && this.isHost && this.online) { this.send({ t: "share", data: this.toShare }); this.toShare = null; }
  }

  device(key, i) {
    const held = i[6], pressed = i[7] | (held & ~(this["held " + key] || 0));
    this["held " + key] = held;
    const seat = this.seats.find(s => s.screen === this.screen && s.key === key);
    if (!seat) { if (pressed & (bit("A") | bit("Start"))) this.newPads.push(key); return; }
    if (pressed & (bit("A") | bit("Start"))) this.confirms.add(seat);
    if (this.isHost) { seat.feed(i); return; }
    const was = this.outbox.get(seat.id);
    if (was) { i[4] += was[4]; i[5] += was[5]; i[7] |= was[7]; }
    i[7] |= pressed;
    this.outbox.set(seat.id, i);
  }

  addMouse(i) {
    const m = this.mouse, seat = this.seats.find(s => s.screen === this.screen && s.key === "keyboard" && s.playing), from = seat && m.used && this.aimFrom && this.aimFrom(seat);
    if (from) { const x = m.x - from[0], y = from[1] - m.y, l = Math.hypot(x, y); if (l > 1) { i[2] = x / l; i[3] = y / l; } }
    i[4] += m.lookX; i[5] += m.lookY; i[6] |= m.held; i[7] |= m.pressed;
  }

  readKeyboard(k) {
    const on = code => this.keys.has(code) || this.keysPressed.has(code), axis = (minus, plus) => (on(plus) ? 1 : 0) - (on(minus) ? 1 : 0);
    let held = 0, pressed = 0;
    for (const b of BUTTONS) if (k[b]) { if (this.keys.has(k[b])) held |= bit(b); if (this.keysPressed.has(k[b])) pressed |= bit(b); }
    return [axis(k.left, k.right), axis(k.down, k.up), 0, 0, 0, 0, held, pressed];
  }

  readPad(pad) {
    const stick = (x, y) => { const l = Math.hypot(x || 0, y || 0); return l < DEAD_ZONE ? [0, 0] : [x, -y]; };
    let held = 0;
    for (const [i, name] of Object.entries(PAD_BUTTONS)) if (pad.buttons[i] && pad.buttons[i].pressed) held |= bit(name);
    let [x, y] = stick(pad.axes[0], pad.axes[1]);
    if (!x && !y) { x = (held & bit("Right") ? 1 : 0) - (held & bit("Left") ? 1 : 0); y = (held & bit("Up") ? 1 : 0) - (held & bit("Down") ? 1 : 0); }
    return [x, y, ...stick(pad.axes[2], pad.axes[3]), 0, 0, held, 0];
  }
}

/** The same after a reload, different in every tab. */
function tabToken() {
  try {
    let token = sessionStorage.getItem("coop.tab");
    if (!token) sessionStorage.setItem("coop.tab", token = Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, "0")).join(""));
    return token;
  } catch { return ""; }
}

/** No server: the session runs in this page, for keyboards and controllers. */
function localLink(coop, config) {
  const session = new Session(config);
  const screen = session.addScreen(m => coop.receive(structuredClone(m)));
  coop.link = { send: m => { session.hearScreen(screen, m); session.tick(); }, tick: () => session.tick() };
}

/** config: the parsed easycoop.json. The server's own copy wins when there is one. */
export async function connect(config, { server = location.host } = {}) {
  const coop = new Coop(config, null);
  if (server && await fetch(`${location.protocol}//${server}/coop/here`).then(r => r.ok && r.text()).catch(() => "") === "easycoop") {
    const open = () => new Promise((done, failed) => {
      const socket = new WebSocket(`${location.protocol === "https:" ? "wss" : "ws"}://${server}/screen?token=${tabToken()}`);
      socket.onmessage = e => { const m = JSON.parse(e.data); coop.receive(m); if (m.t === "welcome") { coop.online = true; done(); } };
      socket.onclose = () => {
        failed(new Error("refused"));
        if (!coop.online) return;
        coop.online = false;
        coop.emit("disconnected");
        const redial = () => open().catch(() => setTimeout(redial, REDIAL_MS));
        setTimeout(redial, REDIAL_MS);
      };
      coop.link = { send: m => { if (socket.readyState === 1) socket.send(JSON.stringify(m)); }, tick() { } };
    });
    await open();
  } else localLink(coop, config);
  return coop;
}
