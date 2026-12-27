// Who's playing and what phase the game's in, for web games. The same rules as the C# CoopSession and the same phone page.
// Used by server.mjs (with phones and other PCs) and, when a game runs with no server, by coop.js inside the page.
//
// The browser tab that has the TV is the host screen: the game runs there. Other tabs are guests. This never touches the network:
// screens and phones are objects with a send(message) function.

export const BUTTONS = ["A", "B", "X", "Y", "L", "R", "L2", "R2", "Start", "Select", "Up", "Down", "Left", "Right"];
export const COLORS = ["#ff5447", "#3b80ff", "#61c245", "#fac233", "#b26bff", "#ff8a2b", "#33b3a8", "#ff6fb5", "#a0d911", "#8d6e63", "#7f8cff", "#c0c6d4"];
const MAX_NAME = 14, LOBBY_GRACE_MS = 30000, BUZZ_EVERY_MS = 100;

export const cleanName = (raw, fallback) => String(raw ?? "").replace(/[^\p{L}\p{N} \-_'.!]/gu, "").slice(0, MAX_NAME).trim() || fallback;

const DEFAULTS = {
  gameId: "my-game", title: "My Game", maxPlayers: 4, minPlayers: 1, dropIn: true, botsFillAway: true, awaySeconds: 25,
  modes: { lan: true, phones: true, controllers: true }, sync: "realtime", view: "shared", death: "revive", characters: [], repeatCharacters: true, emotes: [], scaling: {},
};

export function readConfig(given = {}) {
  const c = { ...DEFAULTS, ...given, modes: { ...DEFAULTS.modes, ...given.modes }, phone: { layout: "stick", buttons: [], hostName: "game", ...given.phone } };
  for (const b of c.phone.buttons) if (!BUTTONS.includes(b.id)) throw new Error(`easycoop.json: phone button "${b.id}" isn't one of ${BUTTONS.join(", ")}`);
  if (!["stick", "twinstick", "pad", "choices"].includes(c.phone.layout)) throw new Error(`easycoop.json: phone layout "${c.phone.layout}"`);
  c.maxPlayers = Math.max(1, Math.min(64, c.maxPlayers));
  return c;
}

/** 1 plus the config's share for each player past the first, so solo stays as it was. */
export const scale = (config, what, players) => 1 + (config.scaling[what] || 0) * Math.max(0, players - 1);

const emptyView = () => ({ title: "", text: "", yourTurn: false, choices: [], stats: [] });

export class Session {
  constructor(config, now = () => performance.now()) {
    this.config = readConfig(config);
    this.now = now;
    this.seats = [];
    this.phase = "lobby";
    this.paused = false;
    this.result = "";
    this.vote = null;
    this.screens = new Map(); // id to { id, send }
    this.host = null;
    this.phones = new Map();  // token to { token, seat, send, last, buzzed }
    this.info = {};           // extra facts for the screens: the join address
    this.nextSeat = 1;
    this.nextScreen = 1;
    this.changed = true;
  }

  // ---------- Screens ----------

  /** token: the tab's own secret, which gets its players their seats back after a drop or a reload. */
  addScreen(send, token = "") {
    const screen = { id: this.nextScreen++, send, token };
    this.screens.set(screen.id, screen);
    for (const s of this.seats) if (token && s.token === token && !s.here) { s.screen = screen.id; this.back(s); }
    if (!this.host) this.host = screen;
    send({ t: "welcome", screen: screen.id, host: this.host.id, config: this.config });
    this.changed = true;
    this.tick();
    return screen;
  }

  dropScreen(screen) {
    this.screens.delete(screen.id);
    for (const s of this.seats.filter(s => s.screen === screen.id)) { // phones and bots sit at no screen: they stay
      if (s.playing && this.phase === "playing" && screen !== this.host) this.away(s);
      else this.remove(s);
    }
    if (screen !== this.host) return;
    // The game ran in that tab, so it's gone. Whoever's next can start another.
    this.host = this.screens.values().next().value || null;
    this.toLobby();
  }

  toScreens(message) { for (const s of this.screens.values()) s.send(message); }

  hearScreen(screen, m) {
    const isHost = screen === this.host;
    const seat = this.seats.find(s => s.id === m.seat);
    const theirs = seat && (seat.screen === screen.id || isHost);
    switch (m.t) {
      case "join": {
        const key = String(m.key);
        let s = this.seats.find(o => o.screen === screen.id && o.key === key);
        if (!s) s = this.admit(m.source === "pad" ? "pad" : "keyboard", screen.id, key, m.name, screen.token);
        if (!s) screen.send({ t: "refused", key, why: this.fullReason() });
        else if (this.phase === "playing" && !s.playing) this.setReady(s, true); // one press is enough to drop in
        break;
      }
      case "input":
        for (const [id, ...i] of m.s) {
          const s = this.seats.find(o => o.id === id);
          if (s && s.screen === screen.id && screen !== this.host) this.input(s, i);
        }
        break;
      case "leave": if (theirs) this.remove(seat); break;
      case "name": if (theirs) { seat.name = cleanName(m.v, seat.name); this.changed = true; } break;
      case "color": if (theirs) this.stepColor(seat, m.v); break;
      case "character": if (theirs) this.setCharacter(seat, m.v); break;
      case "ready": if (theirs) this.setReady(seat, !!m.on); break;
      case "vote": if (theirs) this.castVote(seat, m.v); break;
      case "emote": if (theirs) this.emote(seat, m.v); break;
      case "do": if (theirs) this.choose(seat, m.k, m.a, m.b); break;
      case "tell": if (this.host) this.host.send({ t: "told", name: m.name, data: m.data, from: screen.id }); break;
      default: if (isHost) this.hearHost(m, seat);
    }
  }

  hearHost(m, seat) {
    switch (m.t) {
      case "start": this.start(); break;
      case "solo": this.solo(m.key); break;
      case "end": this.end(m.result); break;
      case "lobby": this.toLobby(); break;
      case "pause": this.pause(m.on); break;
      case "addBot": this.addBot(); break;
      case "removeBot": this.removeBot(); break;
      case "kick": if (seat) this.kick(seat); break;
      case "view": if (seat) { seat.view = { ...emptyView(), ...m.view }; this.changed = true; } break;
      case "banner": this.banner = String(m.v); this.changed = true; break;
      case "buzz": this.buzz(seat, m.p); break;
      case "openVote":
        this.vote = { title: String(m.title), options: m.options.map(String), cast: new Map(), endsAt: this.now() + m.seconds * 1000 };
        this.changed = true;
        break;
      case "share": for (const s of this.screens.values()) if (s !== this.host) s.send({ t: "shared", data: m.data }); break;
      case "announce": this.toScreens({ t: "announced", name: m.name, data: m.data }); break;
    }
  }

  // ---------- Phones ----------

  helloPhone(token, send) {
    if (typeof token !== "string" || token.length < 16 || token.length > 64) return null;
    let phone = this.phones.get(token);
    if (!phone) this.phones.set(token, phone = { token, seat: null, buzzed: -Infinity });
    phone.send = send;
    phone.last = null;
    const c = this.config;
    send({
      t: "hello", known: !!phone.seat, title: c.title, maxName: MAX_NAME, characters: c.characters, emotes: c.emotes, layout: c.phone.layout,
      buttons: c.phone.buttons.map(b => ({ id: BUTTONS.indexOf(b.id), label: b.label || b.id })),
    });
    if (phone.seat) this.back(phone.seat);
    this.changed = true;
    return phone;
  }

  dropPhone(phone, send) {
    if (phone.send !== send) return; // it's back on a newer socket already
    phone.send = null;
    if (phone.seat) this.away(phone.seat);
    else this.phones.delete(phone.token);
  }

  hearPhone(phone, m) {
    const seat = phone.seat;
    if (m.t === "join") {
      if (seat) { seat.name = cleanName(m.name, seat.name); this.changed = true; return; }
      const s = this.admit("phone", 0, "phone", m.name);
      if (!s) { phone.send({ t: "refused", why: this.fullReason() }); return; }
      s.phone = phone;
      phone.seat = s;
      return;
    }
    if (!seat) return;
    switch (m.t) {
      case "color": this.stepColor(seat, m.v); break;
      case "character": this.setCharacter(seat, m.v); break;
      case "ready": this.setReady(seat, !!m.on); break;
      case "do": this.choose(seat, m.k, m.a, m.b); break;
      case "vote": this.castVote(seat, m.v); break;
      case "emote": this.emote(seat, m.v); break;
      case "leave": this.remove(seat); break;
      case "cap": if (seat.captain) this.captainSays(seat, m); break;
    }
  }

  captainSays(me, m) {
    switch (m.cmd) {
      case "start": this.start(); break;
      case "addBot": this.addBot(); break;
      case "removeBot": this.removeBot(); break;
      case "pause": this.pause(true); break;
      case "resume": this.pause(false); break;
      case "lobby": this.toLobby(); break;
      case "kick": { const s = this.seats.find(o => o.id === m.v); if (s && s !== me) this.kick(s); break; }
    }
  }

  /** The phone's 15 bytes as [mx, my, ax, ay, lookX, lookY, held, pressed]. */
  static decodeInput(b) {
    return [b.readInt8(3) / 127, b.readInt8(4) / 127, b.readInt8(5) / 127, b.readInt8(6) / 127, b.readInt16LE(7) / 8, b.readInt16LE(9) / 8, b.readUInt16LE(11), b.readUInt16LE(13)];
  }

  input(seat, i) {
    if (!this.host || i.length !== 8 || !i.every(Number.isFinite)) return;
    this.host.send({ t: "input", seat: seat.id, i });
  }

  buzz(seat, pattern) {
    const p = pattern.map(ms => Math.max(0, Math.min(500, ms | 0)));
    for (const phone of this.phones.values()) {
      if (!phone.seat || !phone.send || (seat && phone.seat !== seat) || this.now() - phone.buzzed < BUZZ_EVERY_MS) continue;
      phone.buzzed = this.now();
      phone.send({ t: "buzz", p });
    }
  }

  // ---------- Seats ----------

  fullReason() { return this.phase === "playing" && !this.config.dropIn ? "THE GAME HAS STARTED. YOU CAN JOIN THE NEXT ONE." : "THE GAME IS FULL"; }

  admit(source, screen, key, name, token = "") {
    if (this.phase === "playing" && !this.config.dropIn && source !== "bot") return null;
    if (this.seats.length >= this.config.maxPlayers) {
      const bot = this.phase !== "playing" && source !== "bot" && this.seats.findLast(s => s.source === "bot"); // a person beats a bot to the last seat
      if (!bot) return null;
      this.remove(bot);
    }
    const free = COLORS.findIndex((_, c) => !this.seats.some(s => s.color === c));
    const s = {
      id: this.nextSeat++, source, screen, key, token, name: cleanName(name, "PLAYER " + (this.seats.length + 1)), color: free < 0 ? this.seats.length % COLORS.length : free,
      character: -1, ready: source === "bot", here: true, playing: false, botTookOver: false, awaySince: 0, view: emptyView(), phone: null,
    };
    s.character = this.config.characters.findIndex((_, c) => this.canPick(c, s) && (!this.seats.some(o => o.character === c) || this.seats.length >= this.config.characters.length));
    this.seats.push(s);
    this.changed = true;
    return s;
  }

  remove(s) {
    if (!this.seats.includes(s)) return;
    this.seats = this.seats.filter(o => o !== s);
    if (s.phone) {
      s.phone.seat = null;
      if (s.phone.send) s.phone.send({ t: "left" }); else this.phones.delete(s.phone.token);
    }
    if (this.vote) this.vote.cast.delete(s.id);
    this.changed = true;
  }

  kick(s) {
    const phone = s.phone;
    if (phone && phone.send) { phone.send({ t: "kicked" }); phone.seat = null; s.phone = null; }
    this.remove(s);
  }

  away(s) { s.here = false; s.awaySince = this.now(); s.screen = 0; this.changed = true; }
  back(s) { s.here = true; s.botTookOver = false; this.changed = true; }

  stepColor(s, by) {
    const n = COLORS.length, step = by < 0 ? -1 : 1;
    let c = s.color;
    for (let i = 0; i < n; i++) {
      c = (c + step + n) % n;
      if (!this.seats.some(o => o !== s && o.color === c)) break;
    }
    s.color = c;
    this.changed = true;
  }

  canPick(c, s) { return c >= 0 && c < this.config.characters.length && (this.config.repeatCharacters || !this.seats.some(o => o !== s && o.character === c)); }
  setCharacter(s, c) { if (!s.playing && this.canPick(c, s)) { s.character = c; this.changed = true; } }
  setReady(s, on) {
    if (s.playing) return;
    s.ready = on;
    if (on && this.phase === "playing" && this.config.dropIn) s.playing = true;
    this.changed = true;
  }

  addBot() {
    const bot = this.admit("bot", 0, "", "BOT " + (this.seats.filter(s => s.source === "bot").length + 1));
    if (bot && this.phase === "playing") bot.playing = true;
  }
  removeBot() { const bot = this.seats.findLast(s => s.source === "bot"); if (bot) this.remove(bot); }

  // ---------- The game's course ----------

  blocker() {
    if (this.phase === "playing") return "ALREADY PLAYING";
    if (!this.host) return "OPEN THE GAME ON THE BIG SCREEN";
    if (this.seats.length < this.config.minPlayers) return this.config.minPlayers === 1 ? "NOBODY'S IN YET" : `NEEDS ${this.config.minPlayers} PLAYERS`;
    const slow = this.seats.find(s => s.here && !s.ready);
    return slow ? "WAITING FOR " + slow.name : "";
  }

  start() {
    if (this.blocker()) return;
    for (const s of this.seats.filter(s => !s.here)) this.remove(s);
    for (const s of this.seats) s.playing = true;
    this.phase = "playing";
    this.paused = false;
    this.result = "";
    this.changed = true;
  }

  /** One player at the host screen, straight in. Not when phones or other PCs are in the lobby already. */
  solo(key) {
    if (this.phase === "ended") this.toLobby();
    if (this.phase !== "lobby" || this.seats.some(s => s.screen !== this.host.id)) { this.host.send({ t: "refused", why: "SOMEONE ELSE IS IN" }); return; }
    for (const s of this.seats.filter(s => s.key !== key)) this.remove(s);
    const s = this.seats[0] || this.admit("keyboard", this.host.id, key, "", this.host.token);
    s.ready = s.playing = true;
    this.phase = "playing";
    this.changed = true;
  }

  end(result) {
    if (this.phase !== "playing") return;
    this.phase = "ended";
    this.paused = false;
    this.result = String(result ?? "");
    this.changed = true;
  }

  toLobby() {
    this.changed = true;
    if (this.phase === "lobby") return;
    this.phase = "lobby";
    this.paused = false;
    this.vote = null;
    for (const s of this.seats.filter(s => !s.here)) this.remove(s);
    for (const s of this.seats) { s.playing = s.botTookOver = false; s.ready = s.source === "bot"; s.view = emptyView(); }
  }

  pause(on) { if (this.phase === "playing") { this.paused = !!on; this.changed = true; } }

  /** A choice pressed on a phone goes to the host screen if it's one that's on offer. */
  choose(seat, k, a = 0, b = 0) {
    if (this.paused || this.phase !== "playing" || !this.host) return;
    if (seat.view.choices.some(c => !c.off && c.k === k && (c.a || 0) === a && (c.b || 0) === b)) this.host.send({ t: "chose", seat: seat.id, k, a, b });
  }

  emote(seat, e) { if (e >= 0 && e < this.config.emotes.length) this.toScreens({ t: "emote", seat: seat.id, emote: e }); }

  castVote(seat, v) {
    if (!this.vote || seat.source === "bot" || !(v >= 0 && v < this.vote.options.length)) return;
    this.vote.cast.set(seat.id, v);
    this.changed = true;
  }

  tallyVote() {
    const v = this.vote, voters = this.seats.filter(s => s.source !== "bot" && s.here);
    if (!v || this.paused || (this.now() < v.endsAt && !(voters.length && voters.every(s => v.cast.has(s.id))))) return;
    const votes = v.options.map((_, i) => [...v.cast.values()].filter(c => c === i).length), most = Math.max(...votes);
    const tied = votes.flatMap((n, i) => n === most ? [i] : []);
    this.vote = null;
    this.changed = true;
    if (this.host) this.host.send({ t: "voted", winner: tied[Math.floor(Math.random() * tied.length)] });
  }

  // ---------- Ten or more times a second ----------

  tick() {
    for (const s of [...this.seats]) {
      if (s.here || s.source === "bot") continue;
      const gone = this.now() - s.awaySince;
      if (!s.playing) { if (gone > LOBBY_GRACE_MS) this.remove(s); }
      else if (!s.botTookOver && this.config.botsFillAway && gone > this.config.awaySeconds * 1000) { s.botTookOver = true; this.changed = true; }
    }
    this.tallyVote();
    if (!this.changed) return;
    this.changed = false;
    // Someone at the host's own screen or on a phone, as only they can start. Otherwise the first guest.
    const people = this.seats.filter(s => s.source !== "bot" && s.here), captain = people.find(s => !s.screen || !this.host || s.screen === this.host.id) || people[0];
    for (const s of this.seats) s.captain = s === captain;
    const vote = this.vote && { title: this.vote.title, options: this.vote.options.map((label, i) => ({ label, votes: [...this.vote.cast.values()].filter(c => c === i).length })) };
    const blocker = this.blocker();
    this.toScreens({
      t: "session", phase: this.phase, paused: this.paused, result: this.result, blocker, host: this.host ? this.host.id : 0, info: this.info,
      vote: vote && { ...vote, cast: [...this.vote.cast], left: Math.max(0, this.vote.endsAt - this.now()) / 1000 },
      seats: this.seats.map(s => ({
        id: s.id, source: s.source, screen: s.screen, key: s.key, name: s.name, color: COLORS[s.color], character: s.character,
        ready: s.ready, here: s.here, playing: s.playing, captain: s.captain, bot: s.source === "bot" || s.botTookOver, view: s.view,
      })),
    });
    const roster = this.seats.map(s => ({ id: s.id, name: s.name, color: COLORS[s.color], character: s.character, here: s.here, ready: s.ready, captain: s.captain, bot: s.source === "bot", playing: s.playing }));
    const lobby = this.phase !== "playing";
    for (const phone of this.phones.values()) {
      const s = phone.seat;
      if (!s || !phone.send) continue;
      const state = {
        t: "state", phase: this.phase, you: s.id, name: s.name, color: COLORS[s.color], character: s.character, ready: s.ready, captain: s.captain, playing: s.playing,
        paused: this.paused, roster, taken: this.config.characters.map((_, c) => !this.canPick(c, s)), banner: this.banner || "", result: this.result,
        canStart: lobby && !blocker, blocker: lobby ? blocker : "", canAddBot: this.seats.length < this.config.maxPlayers, canRemoveBot: this.seats.some(o => o.source === "bot"),
        view: s.view, ...(vote && { vote: { ...vote, mine: this.vote.cast.get(s.id) ?? -1 } }),
      };
      const text = JSON.stringify(state);
      if (text === phone.last) continue;
      phone.last = text;
      phone.send(state);
    }
  }
}
