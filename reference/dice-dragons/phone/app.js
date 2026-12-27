"use strict";

// Dice Dragons couch co-op: the phone controller. Protocol: docs/COOP_PROTOCOL.md.
// The shell (socket loop, token, clock ping, name, carousel, lobby) is ported from Slap Soccer's phone page.
// The rule carried over from there: never rebuild a button's DOM while a finger may be on it. Update text and
// classes in place; replacing a button under a finger loses the tap.
// ?debug=1 shows the last raw message and the round trip. ?mock=1 runs a fake host in this file (bottom section).

const PING = 2, PING_MS = 500;
const GIVE_UP_AFTER_TRIES = 8;
// The roll and NO DICE copy the TV tray (CombatHud.PlayRoll / PlayFarkle). Times in seconds, offsets in dice.png pixels.
const ROLL_S = 0.55, FIRST_LAND_S = 0.30, LAND_STEP_S = 0.05, TUMBLE_FRAME_S = 0.05, SETTLE_S = 0.05;
const HOP_PX = 4, SETTLE_PX = 1, RAISE_PX = 2, DROP_PX = 2, BOB_PX = 0.5; // a die is 16 px: hop a quarter, raise 4/32
const FARKLE_S = 0.5, SHAKE_S = 0.22, SHAKE_STEP_S = 0.035, DROP_RAMP_S = 0.1;
const DIE_GAP = 4;                             // screen px between dice slots (matches .die in style.css)
const IDLE_FACES = [2, 4, 6, 3, 6];            // the TV's waiting tray: nothing in it scores
const ROW = { face: 0, kept: 1, tumble: 2, dead: 3 };
const RESUME_GUARD_MS = 400;                   // a double tap on PAUSE must not land on RESUME
const KICK_ARM_MS = 2500;                      // KICK takes a second tap within this long
const GUESS_MS = 700;                          // how long a tap's guessed result shows before the host must agree
const PENDING_HERO_MS = 1500;                  // how long to wait for the host to give us the hero we tapped
const READY_HOLD_MS = 1200;
const TURN_BUZZ = [60, 40, 60, 40, 60];        // YOUR TURN: three buzzes with the three blinks
const TURN_BEEP_S = 0.4;
const TURN_IDLE_MS = 3000;                     // YOUR TURN blinks only after this long on your turn without a touch
const STALE_LINK_MS = 4000;                    // no clock reply this long: the link is dead (a phone that slept), reconnect                       // one beep per blink (the blink is 1.2 s, style.css .turnFlash)
const INK = "#0e0a1c";

const params = new URLSearchParams(location.search);
const flag = key => params.has(key) && params.get(key) !== "0";
const debugOn = flag("debug");
const mockOn = flag("mock");
const SCREENS = ["connecting", "name", "hero", "dress", "lobby", "play", "waiting", "vote", "ended", "gone"];
const $ = id => document.getElementById(id);
const at = (list, i) => (Array.isArray(list) ? list[i] : undefined);

function stored(key, make) {
  try {
    let value = localStorage.getItem(key);
    if (!value && make) { value = make(); localStorage.setItem(key, value); }
    return value;
  } catch { return make ? make() : null; }
}

function store(key, value) {
  try { localStorage.setItem(key, value); } catch { /* a private tab: it only lasts this visit */ }
}

// Nothing the browser would do with a long press, a pinch or a double tap is wanted here.
for (const type of ["contextmenu", "gesturestart", "dblclick"])
  document.addEventListener(type, event => event.preventDefault());

// Acts on the press, not the click, so dice and buttons feel instant. The click that follows a press is the same
// tap and is skipped; a keyboard click (detail 0) still works.
let sawPointer = false;
const sfx = (name, volume) => { try { if (window.PhoneSfx) window.PhoneSfx.play(name, volume); } catch { /* silent is fine */ } };

function onPress(element, action) {
  const click = () => { if (!element.classList.contains("die")) sfx("click"); };
  element.addEventListener("pointerdown", event => {
    if (event.pointerType === "mouse" && event.button !== 0) return;
    sawPointer = true;
    click();
    action(event);
  });
  element.addEventListener("click", event => {
    if (sawPointer && event.detail !== 0) return;
    click();
    action(event);
  });
}

/** Restarts a CSS animation class (a flash, a wiggle). */
function restart(element, className) {
  element.classList.remove(className);
  void element.offsetWidth;
  element.classList.add(className);
}

const nudge = element => restart(element, "nope");

// ---------- Hero sprites: tiny chibi pixel art as inline SVG, tinted by hero colour and look ----------

// k ink, c tint, d dark tint, g steel, s skin, w white, y gold, b leather. 12 x 14 pixels each.
const SPRITES = [
  [ // knight
    "......cc....", ".....cc.....", "...kkkkkk...", "..kggggggk..", ".kggggggggk.", ".kgkkkkkkgk.", ".kgkwkkwkgk.",
    ".kggggggggk.", "..kkkkkkkk..", ".kcccdcccck.", "kskcccdccksk", ".kkcccdccck.", "..kdk..kdk..", "..kkk..kkk..",
  ],
  [ // mage
    ".....kk.....", "....kcck....", "...kccck....", "...kcccck...", "..kccyccck..", ".kkkkkkkkkk.", "..kssssssk..",
    "..kswsswsk..", "..kwwwwwwk..", "..kcwwwwck..", ".kccwwwwcck.", "kskccccccksk", ".kcccccccck.", "..kkk..kkk..",
  ],
  [ // archer
    "....kkkk....", "...kcccck...", "..kcccccck..", ".kccsssscck.", ".kcssssssck.", ".kcswsswsck.", ".kcssssssck.",
    "..kcssssck..", "..kkkkkkkk..", ".kcccbcccck.", "kskccbcccksk", ".kccccbccck.", "..kdk..kdk..", "..kkk..kkk..",
  ],
];

const FALLBACK_HERO = ["#ffcc33", "#b48cff", "#8cec6c"];
// Used only when hello.heroes[i] has no lookColors: look 0 is the hero's own colour.
const FALLBACK_LOOK = [null, "#f4ecd8", "#4fbf5a", "#6a5f8a"];

function safeColor(color, fallback) {
  return typeof color === "string" && /^#[0-9a-f]{3}([0-9a-f]{3})?$/i.test(color) ? color : fallback;
}

function shade(hex, k) {
  let h = hex.slice(1);
  if (h.length === 3) h = h.replace(/./g, c => c + c);
  const n = parseInt(h, 16);
  const part = shift => Math.round(((n >> shift) & 255) * k).toString(16).padStart(2, "0");
  return `#${part(16)}${part(8)}${part(0)}`;
}

const heroInfo = i => (catalog && Array.isArray(catalog.heroes) ? catalog.heroes[i] : null) || null;
const heroName = i => (heroInfo(i) && heroInfo(i).name) || ["KNIGHT", "MAGE", "ARCHER"][i] || "HERO";
const heroColor = i => safeColor(heroInfo(i) && heroInfo(i).color, FALLBACK_HERO[i] || "#f4ecd8");

function lookTint(hero, look) {
  const info = heroInfo(hero);
  const custom = info && Array.isArray(info.lookColors) ? info.lookColors[look] : null;
  if (custom) return safeColor(custom, heroColor(hero));
  return look > 0 && FALLBACK_LOOK[look] ? FALLBACK_LOOK[look] : heroColor(hero);
}

const spriteCache = new Map();
function spriteSvg(hero, tint) {
  const key = `${hero}|${tint}`;
  if (spriteCache.has(key)) return spriteCache.get(key);
  const map = SPRITES[hero] || SPRITES[0];
  const colors = { k: INK, c: tint, d: shade(tint, 0.6), g: "#c9c6d8", s: "#f2c29a", w: "#f4ecd8", y: "#ffd84a", b: "#8a5a3a" };
  let rects = "";
  map.forEach((row, y) => {
    // One rect per run of the same colour in a row.
    for (let x = 0; x < row.length;) {
      const ch = row[x];
      let end = x + 1;
      while (end < row.length && row[end] === ch) end++;
      if (colors[ch]) rects += `<rect x="${x}" y="${y}" width="${end - x}" height="1" fill="${colors[ch]}"/>`;
      x = end;
    }
  });
  const svg = `<svg viewBox="0 0 12 14" xmlns="http://www.w3.org/2000/svg" shape-rendering="crispEdges" aria-hidden="true">${rects}</svg>`;
  spriteCache.set(key, svg);
  return svg;
}

/**
 * The game's own hero sprite (heroes/h{hero}_{look}.png: the idle clip's two frames side by side, exported from the
 * sprite sheets by tools/export_phone_heroes.py, which also writes each hero's shape to heroes/heroes.css), so the
 * phone shows exactly the hero on the TV, idling at the game's low frame rate (Juice 1).
 */
function spriteHtml(hero, look) {
  const h = Math.max(0, hero | 0), l = Math.max(0, look | 0);
  return `<span class="spr h${h}" style="background-image:url('heroes/h${h}_${l}.png')"></span>`;
}

/** Puts a hero in an element only when it changes. */
function setSprite(element, hero, look) {
  const key = hero < 0 ? "none" : `${hero}|${look}`;
  if (element.dataset.sprite === key) return;
  element.dataset.sprite = key;
  element.innerHTML = hero < 0 ? "" : spriteHtml(hero, look);
}

const SWORD_SVG = '<svg class="sword" viewBox="0 0 5 8" shape-rendering="crispEdges" aria-hidden="true">' +
  '<rect x="2" y="0" width="1" height="5" fill="#e8e4f0"/>' +
  '<rect x="0" y="5" width="5" height="1" fill="#ffd84a"/><rect x="2" y="6" width="1" height="2" fill="#8a5a3a"/>' +
  '<rect x="1" y="1" width="1" height="4" fill="#0e0a1c"/><rect x="3" y="1" width="1" height="4" fill="#0e0a1c"/></svg>';

// ---------- Connection ----------

// 32 hex characters. The host refuses tokens shorter than 16 or longer than 64, so an old short one is replaced.
function newToken() {
  const bytes = new Uint8Array(16);
  try { crypto.getRandomValues(bytes); } catch { for (let i = 0; i < 16; i++) bytes[i] = Math.floor(Math.random() * 256); }
  return Array.from(bytes, b => b.toString(16).padStart(2, "0")).join("");
}
let token = stored("dd.token", newToken);
if (typeof token !== "string" || token.length < 16 || token.length > 64) { token = newToken(); store("dd.token", token); }
let socket = null, failedTries = 0;
let catalog = null, catalogKey = "";
let greeted = false, joined = false, finished = false;
let state = null, hand = null;
let lastTurnId = null, sawNonFight = false;   // YOUR TURN: blink when hand.turnId changes to ours
let current = "connecting";
let step = null;               // a local detour the host doesn't know about: "name", "hero" or "dress". null follows the host.
let renaming = false;
let pendingHero = -1, pendingHeroAt = 0;
let readySentAt = -1e9;
let name = stored("dd.name") || "";
let look = parseInt(stored("dd.look") || "0", 10) || 0;
let lastRaw = "";

function show(screen) {
  if (current === screen) return;
  current = screen;
  for (const id of SCREENS) $(id).hidden = id !== screen;
  if (screen !== "dress") cancelDrag();
  if (screen === "play") fitDice(); // now, not only when the ResizeObserver gets round to it
}

function connect() {
  if (finished) return;
  let ws;
  try {
    ws = mockOn ? new MockSocket() : new WebSocket(`ws://${location.host}/ws`);
  } catch {
    // Opened from a file, or a bad address: there is no game to reach.
    $("connectingText").textContent = "NO GAME HERE. SCAN THE CODE ON THE TV (OR ADD ?mock=1 TO TRY THE PAGE).";
    setTimeout(connect, 2000);
    return;
  }
  socket = ws;
  ws.binaryType = "arraybuffer";
  ws.onopen = () => {
    failedTries = 0;
    openedAt = performance.now();
    greeted = false;
    lastTurnId = null;   // the first hand on this link only sets the turn count: no YOUR TURN blink for it...
    sawNonFight = false; // ...unless this link saw the fight start

    sendJson({ t: "hello", token, debug: debugOn });
  };
  ws.onmessage = event => {
    if (typeof event.data === "string") {
      lastRaw = event.data;
      let message;
      try { message = JSON.parse(event.data); } catch { return; }
      onText(message);
      queueDebug();
    } else onPong(new DataView(event.data));
  };
  ws.onclose = () => {
    if (socket !== ws) return; // an old socket
    greeted = false;
    if (finished) return;
    failedTries++;
    $("connectingText").textContent = rejoinNext
      ? "THE GAME IS BACK ON ITS MENU. YOU REJOIN WHEN THE NEXT COUCH GAME STARTS..."
      : failedTries > GIVE_UP_AFTER_TRIES
      ? "CAN'T REACH THE GAME. IS IT STILL RUNNING? SCAN THE CODE ON THE TV AGAIN."
      : "CONNECTING...";
    show("connecting");
    setTimeout(connect, 1000);
  };
}

/**
 * A link that went quiet (an iPhone that locked or switched apps can keep a dead socket "open"): drop it and dial
 * again. The host gives the seat back to the same token.
 */
function dropLink() {
  const old = socket;
  socket = null;
  greeted = false;
  try { if (old) old.close(); } catch { /* already gone */ }
  if (finished) return;
  $("connectingText").textContent = "CONNECTING...";
  show("connecting");
  connect();
}

function linkStale() {
  return !!socket && socket.readyState === 1 && performance.now() - Math.max(lastPongAt, openedAt) > STALE_LINK_MS;
}

document.addEventListener("visibilitychange", () => {
  // Back from the lock screen: a socket that slept is usually dead; check it at once rather than wait.
  if (document.hidden || !socket || socket.readyState !== 1) return;
  sendPing();
  setTimeout(() => { if (linkStale()) dropLink(); }, 1500);
});

function sendJson(message) {
  if (socket && socket.readyState === 1) socket.send(JSON.stringify(message));
}

function onText(message) {
  switch (message.t) {
    case "hello": onHello(message); break;
    case "state": onState(message); break;
    case "hand": onHand(message); break;
    case "buzz": buzz(message.p); break;
    case "closed":
      if (message.again) backToConnecting();
      else finish("THE GAME HAS CLOSED. THANKS FOR PLAYING!", false);
      break;
    case "kicked": finish("THE TV REMOVED YOU FROM THE GAME.", true); break;
    default: break; // anything newer than this page
  }
}

// A vibrate pattern in ms, where the browser has it (Android; iPhones have no vibrate for plain http pages).
function buzz(pattern) {
  if (!Array.isArray(pattern) || document.hidden || typeof navigator.vibrate !== "function") return;
  try { navigator.vibrate(pattern); } catch { /* not allowed before the first tap */ }
}

/**
 * The TV went back to its menu or closed (Andrew, Nov 14: phones were left on the gameplay page): back to the
 * connecting page, dialling until the next couch game is up, which this phone then rejoins by itself under its name.
 */
let rejoinNext = false;
function backToConnecting() {
  joined = false;
  state = hand = null;
  step = null;
  lobbyOpen = false;
  rejoinNext = !!name;
  $("connectingText").textContent = "THE GAME IS BACK ON ITS MENU. YOU REJOIN WHEN THE NEXT COUCH GAME STARTS...";
  show("connecting");
  drawPause();
}

// ---------- Emotes (Andrew, Nov 14; Slap Soccer's spectator emotes) ----------
// On the press rather than the click, so they can be spammed; the TV shows one at a time as a sign over your hero
// for 2 s, and the last one pressed lights up here for as long.
let emoteTimer = 0;
function markEmote(v) {
  document.querySelectorAll("[data-emote]").forEach((b, i) => b.classList.toggle("on", i === v));
  clearTimeout(emoteTimer);
  if (v >= 0) emoteTimer = setTimeout(() => markEmote(-1), 2000);
}
document.querySelectorAll("[data-emote]").forEach(button => {
  onPress(button, () => {
    if (isPaused()) return;
    const v = parseInt(button.dataset.emote, 10);
    sendJson({ t: "emote", v });
    markEmote(v);
  });
});

function finish(text, canJoinAgain) {
  joined = false;
  state = hand = null;
  step = null;
  finished = !canJoinAgain;
  $("goneText").textContent = text;
  $("rejoin").hidden = !canJoinAgain;
  show("gone");
  drawPause();
}

$("rejoin").addEventListener("click", () => openName(false));

function onHello(message) {
  greeted = true;
  catalog = message;
  const key = JSON.stringify(message.heroes || []);
  if (key !== catalogKey) { catalogKey = key; buildHeroCards(); }
  joined = !!message.known;
  if (!joined && rejoinNext && name) {
    // Back from the TV's menu: join the new game under the same name, straight to the hero pick.
    rejoinNext = false;
    sendJson({ t: "profile", name });
    joined = true;
    step = "hero";
    route();
    return;
  }
  rejoinNext = false;
  if (!joined) { openName(false); return; }
  // A known phone gets its seat back; the host's next state says where things stand.
  if (message.name) name = message.name;
  if (typeof message.look === "number") look = message.look;
  route(); // a detour (name, hero, dress) survives a reconnect
}

// ---------- Routing: which screen, from the host's state plus our own detours ----------

function route() {
  if (finished || !greeted) return;
  if (!joined || step === "name") { show("name"); return; }
  if (!state) {
    if (step === "dress") show("dress");
    else if (step === "hero") { drawHeroes(); show("hero"); }
    else { drawWaiting(); show("waiting"); }
    return;
  }
  const phase = state.phase;
  // A phone that joined during a run picks and dresses its hero like in the lobby, until the beam drops it in.
  const joining = phase !== "lobby" && phase !== "ended" && !state.inBand && !!state.running;
  if (phase !== "lobby" && !joining) step = null; // the run has started: no more dressing up
  if (lobbyOpen && state.captain && state.paused) { drawLobby(); show("lobby"); return; }
  const readyNow = state.ready || performance.now() - readySentAt < READY_HOLD_MS;
  if (joining && (step === "hero" || step === "dress" || state.hero < 0 || !readyNow)) {
    if (step === "dress" && dressHero() >= 0) { drawDressLabels(); show("dress"); }
    else { step = "hero"; drawHeroes(); show("hero"); }
    return;
  }
  // A party vote (difficulty, shop) takes the screen until it closes. PAUSED still goes over it.
  if (state.vote && typeof state.vote === "object" && !step) { drawVote(); show("vote"); return; }
  if (phase === "lobby") {
    if (step === "dress" && dressHero() >= 0) { drawDressLabels(); show("dress"); }
    else if (step === "hero" || step === "dress" || state.hero < 0) { step = "hero"; drawHeroes(); show("hero"); }
    else { drawLobby(); show("lobby"); }
  } else if (phase === "ended") { drawEnded(); show("ended"); }
  else if (phase === "fight" && hand && state.hero >= 0 && !state.waitTap) { show("play"); drawHand(); }
  else { drawWaiting(); show("waiting"); }
}

function onState(message) {
  if (!joined) return; // just left: this is the last word from before
  const before = state ? state.phase : null;
  state = message;
  if (message.phase !== "fight") {
    if (before === "fight") hand = null; // the next fight sends a fresh hand
    // Watched the fight start: its first hand is a real turn start, so it may blink YOUR TURN.
    sawNonFight = true;
    lastTurnId = null;
  }
  if (typeof message.look === "number" && step !== "dress") look = message.look;
  if (pendingHero >= 0) {
    if (message.hero === pendingHero) pendingHero = -1;
    else if (at(message.taken, pendingHero) || performance.now() - pendingHeroAt > PENDING_HERO_MS) {
      pendingHero = -1;
      if (step === "dress") { step = "hero"; heroNote("SOMEONE GOT THERE FIRST. PICK ANOTHER HERO"); }
    }
  }
  route();
  drawPause();
}

// ---------- Name ----------

function openName(isRename) {
  renaming = isRename;
  step = "name";
  $("nameInput").value = name;
  refreshName();
  show("name");
}

function refreshName() {
  $("nameNext").disabled = $("nameInput").value.trim().length === 0;
}

$("nameInput").addEventListener("input", refreshName);

$("name").addEventListener("submit", event => {
  event.preventDefault();
  const typed = $("nameInput").value.trim().toUpperCase();
  if (!typed || !greeted) return;
  name = typed;
  store("dd.name", name);
  $("nameInput").blur();
  sendJson({ t: "profile", name });
  joined = true;
  step = renaming && state && state.hero >= 0 ? null : "hero";
  renaming = false;
  route();
});

// ---------- Pick your hero ----------

let heroCards = [];

function buildHeroCards() {
  const box = $("heroCards");
  box.textContent = "";
  const heroes = catalog && Array.isArray(catalog.heroes) ? catalog.heroes : [];
  heroCards = heroes.map((info, i) => {
    const card = document.createElement("button");
    card.type = "button";
    card.className = "heroCard";
    card.style.setProperty("--hero", heroColor(i));
    card.innerHTML = '<span class="sprite"></span><span class="heroText"><span class="heroName"></span>' +
      '<span class="heroMove"></span><span class="heroTag"></span></span>';
    card.querySelector(".sprite").innerHTML = spriteHtml(i, 0);
    card.querySelector(".heroName").textContent = heroName(i);
    const moves = Array.isArray(info.moves) ? info.moves.slice(0, 3) : [];
    card.querySelector(".heroMove").textContent = moves.length ? `ULTIMATES: ${moves.join(", ")}` : "";
    card.addEventListener("click", () => pickHero(i));
    box.appendChild(card);
    return card;
  });
}

function drawHeroes() {
  heroCards.forEach((card, i) => {
    const mine = (state && state.hero === i) || pendingHero === i;
    const taken = !mine && !!(state && at(state.taken, i));
    card.classList.toggle("mine", mine);
    card.classList.toggle("taken", taken);
    card.querySelector(".heroTag").textContent = mine ? "YOURS" : taken ? "TAKEN" : "";
  });
}

let heroNoteTimer = 0;
function heroNote(text) {
  const note = $("heroNote");
  note.textContent = text;
  note.hidden = false;
  clearTimeout(heroNoteTimer);
  heroNoteTimer = setTimeout(() => { note.hidden = true; }, 3000);
}

function pickHero(i) {
  const mine = state && state.hero === i;
  if (!mine && state && at(state.taken, i)) { nudge(heroCards[i]); heroNote("TAKEN! PICK ANOTHER HERO"); return; }
  if (!mine) {
    sendJson({ t: "hero", v: i }); // the host swaps: our old hero, if any, goes back in the pool
    pendingHero = i;
    pendingHeroAt = performance.now();
  }
  openDress(i);
}

// ---------- Dress your hero: the look carousel (Slap Soccer's, one row) ----------

const SLOTS = [-2, -1, 0, 1, 2];
const SPACING = 0.6, SIDE_SHRINK = 0.45, SIDE_FADE = 0.5, SNAP_RATE = 14;
const TAP_TRAVEL_PX = 10, STEP_DRAG_SHARE = 0.2, TAP_SIDE_SHARE = 0.34;
const VELOCITY_SMOOTHING = 0.4, FLICK_REST_MS = 80, FLICK_CARRY_SECONDS = 0.22, FLICK_MAX_ITEMS = 6;

class Carousel {
  constructor(holder, count, render, onChange) {
    this.holder = holder;
    this.count = Math.max(1, count);
    this.render = render;
    this.onChange = onChange;
    this.position = this.target = 0;
    this.dragging = false;
    holder.textContent = "";
    this.slots = SLOTS.map(offset => {
      const slot = document.createElement("div");
      slot.className = "slot";
      holder.appendChild(slot);
      return { offset, slot, shown: -1 };
    });
  }

  get selected() { return this.wrap(Math.round(this.target)); }

  wrap(index) { return ((index % this.count) + this.count) % this.count; }

  select(id) {
    this.position = this.target = id;
    this.draw();
  }

  /** Move to a target (it can run past the ends: it wraps around). */
  settle(target) {
    const before = this.selected;
    this.target = target;
    if (this.selected !== before) this.onChange(this.selected);
    animateCarousel();
  }

  /** One frame of easing. True while it still has somewhere to go. */
  step(seconds) {
    if (this.dragging) return false;
    const left = this.target - this.position;
    if (Math.abs(left) < 0.001) {
      this.position = this.target;
      this.draw();
      return false;
    }
    this.position += left * (1 - Math.exp(-SNAP_RATE * seconds));
    this.draw();
    return true;
  }

  draw() {
    const width = this.holder.offsetWidth;
    const nearest = Math.round(this.position);
    for (const entry of this.slots) {
      const base = nearest + entry.offset;
      const away = base - this.position;
      const distance = Math.abs(away);
      const id = this.wrap(base);
      if (entry.shown !== id) {
        entry.shown = id;
        entry.slot.innerHTML = this.render(id);
      }
      const side = Math.min(distance, 1);
      entry.slot.style.transform = `translateX(${away * SPACING * width}px) scale(${1 - SIDE_SHRINK * side})`;
      entry.slot.style.opacity = distance <= 1 ? 1 - SIDE_FADE * distance : Math.max(0, (2 - distance) * (1 - SIDE_FADE));
    }
  }
}

let carousel = null, carouselFor = -1, carouselFrame = 0, carouselAt = 0;

function animateCarousel() {
  if (carouselFrame || !carousel) return;
  carouselAt = performance.now();
  const run = now => {
    const seconds = Math.min(0.05, (now - carouselAt) / 1000);
    carouselAt = now;
    carouselFrame = carousel && carousel.step(seconds) ? requestAnimationFrame(run) : 0;
  };
  carouselFrame = requestAnimationFrame(run);
}

const dressHero = () => (pendingHero >= 0 ? pendingHero : state ? state.hero : -1);
const looksOf = hero => {
  const info = heroInfo(hero);
  return info && Array.isArray(info.looks) && info.looks.length ? info.looks : ["LOOK 1"];
};

function openDress(hero) {
  step = "dress";
  show("dress"); // first: the carousel measures the stage
  const looks = looksOf(hero);
  look = Math.min(Math.max(0, look), looks.length - 1);
  if (carouselFor !== hero || !carousel) {
    carouselFor = hero;
    carousel = new Carousel($("lookRow"), looks.length, id => spriteHtml(hero, id), chosen => {
      look = chosen;
      sendJson({ t: "look", v: look }); // live: the TV shows it as you swipe
      drawDressLabels();
    });
    const dots = $("lookDots");
    dots.textContent = "";
    looks.forEach(() => dots.appendChild(document.createElement("span")));
  }
  carousel.select(look);
  sendJson({ t: "look", v: look });
  drawDressLabels();
}

function drawDressLabels() {
  const hero = dressHero();
  if (hero < 0 || !carousel) return;
  const looks = looksOf(hero);
  const chosen = carousel.selected;
  $("dressHero").textContent = `${name} AS ${heroName(hero)}`;
  $("lookLabel").textContent = looks[chosen] || "";
  [...$("lookDots").children].forEach((dot, i) => dot.classList.toggle("on", i === chosen));
}

// A swipe turns the row; a tap on either side steps that way; a flick carries on.
let drag = null;
const stage = $("stage");

stage.addEventListener("pointerdown", event => {
  if (drag || !carousel) return;
  const box = stage.getBoundingClientRect();
  drag = { id: event.pointerId, startX: event.clientX, startPosition: carousel.position, startTarget: carousel.target,
    travel: 0, width: box.width, lastX: event.clientX, lastAt: event.timeStamp, velocity: 0 };
  carousel.dragging = true;
  stage.setPointerCapture(event.pointerId);
});

stage.addEventListener("pointermove", event => {
  if (!drag || event.pointerId !== drag.id) return;
  const dx = event.clientX - drag.startX;
  drag.travel = Math.max(drag.travel, Math.abs(dx));
  const seconds = (event.timeStamp - drag.lastAt) / 1000;
  if (seconds > 0) {
    const itemsPerSecond = -(event.clientX - drag.lastX) / (drag.width * SPACING) / seconds;
    drag.velocity += (itemsPerSecond - drag.velocity) * VELOCITY_SMOOTHING;
  }
  drag.lastX = event.clientX;
  drag.lastAt = event.timeStamp;
  carousel.position = drag.startPosition - dx / (drag.width * SPACING);
  carousel.draw();
});

function endDrag(event) {
  if (!drag || event.pointerId !== drag.id) return;
  const { startPosition, startTarget, startX, travel, width } = drag;
  const velocity = event.timeStamp - drag.lastAt > FLICK_REST_MS ? 0 : drag.velocity; // a resting finger isn't a flick
  drag = null;
  carousel.dragging = false;
  let target;
  if (travel < TAP_TRAVEL_PX) {
    const across = (startX - stage.getBoundingClientRect().left) / width;
    target = startTarget + (across < TAP_SIDE_SHARE ? -1 : across > 1 - TAP_SIDE_SHARE ? 1 : 0);
  } else {
    const carry = Math.max(-FLICK_MAX_ITEMS, Math.min(FLICK_MAX_ITEMS, velocity * FLICK_CARRY_SECONDS));
    target = Math.round(carousel.position + carry);
    if (target === Math.round(startPosition) && Math.abs(event.clientX - startX) > width * SPACING * STEP_DRAG_SHARE)
      target += event.clientX < startX ? 1 : -1; // a short flick still counts
  }
  carousel.settle(target);
}

function cancelDrag() {
  if (!drag || !carousel) return;
  drag = null;
  carousel.dragging = false;
  carousel.settle(Math.round(carousel.position));
}

stage.addEventListener("pointerup", endDrag);
stage.addEventListener("pointercancel", endDrag);
stage.addEventListener("touchmove", event => event.preventDefault(), { passive: false });

onPress($("lookPrev"), () => carousel && carousel.settle(Math.round(carousel.target) - 1));
onPress($("lookNext"), () => carousel && carousel.settle(Math.round(carousel.target) + 1));

$("dress").addEventListener("submit", event => {
  event.preventDefault();
  if (!carousel) return;
  look = carousel.selected;
  store("dd.look", String(look));
  sendJson({ t: "look", v: look });
  sendJson({ t: "ready", on: true });
  readySentAt = performance.now();
  step = null;
  route();
});

$("dressBack").addEventListener("click", () => {
  step = "hero";
  route();
});

// ---------- The lobby ----------

// Rows are kept by seat id and updated in place: each has a KICK button (captain only), so a row is never
// rebuilt under a finger.
const rosterRows = new Map();
const kickArmed = new Map();   // seat id -> when its KICK? was armed

function makeRosterRow(id) {
  const row = document.createElement("li");
  row.innerHTML = '<span class="sprite"></span><span class="who"><span class="pname"></span><span class="phero"></span></span>' +
    '<span class="tag"></span><button class="kick" type="button" aria-label="Remove from the party">X</button>';
  const kick = row.querySelector(".kick");
  onPress(kick, () => pressKick(id, kick));
  return row;
}

function pressKick(id, button) {
  if (!state || !state.captain || (state.phase !== "lobby" && !isPaused())) return;
  const armedAt = kickArmed.get(id);
  if (armedAt === undefined || performance.now() - armedAt > KICK_ARM_MS) {
    // First tap arms it: a stray thumb shouldn't throw a friend out.
    kickArmed.set(id, performance.now());
    drawKick(id, button);
    setTimeout(() => { if (rosterRows.get(id)) drawKick(id, button); }, KICK_ARM_MS + 50);
    return;
  }
  kickArmed.delete(id);
  sendJson({ t: "cap", cmd: "kick", v: id });
  markSent(button);
  drawKick(id, button);
}

function drawKick(id, button) {
  const armedAt = kickArmed.get(id);
  const armed = armedAt !== undefined && performance.now() - armedAt <= KICK_ARM_MS;
  if (!armed) kickArmed.delete(id);
  button.classList.toggle("armed", armed);
  const text = armed ? "KICK?" : "X";
  if (button.textContent !== text) button.textContent = text;
}

function setText(element, text) {
  if (element.textContent !== text) element.textContent = text;
}

function drawLobby() {
  const list = $("roster");
  const players = Array.isArray(state.roster) ? state.roster : [];
  const seen = new Set();
  players.forEach((player, index) => {
    const id = player.id !== undefined ? player.id : `n${index}|${player.name}`;
    seen.add(id);
    let row = rosterRows.get(id);
    if (!row) { row = makeRosterRow(id); rosterRows.set(id, row); }
    if (list.children[index] !== row) list.insertBefore(row, list.children[index] || null); // only moves on a change
    const isMe = player.id !== undefined ? player.id === state.you : player.name === state.name && player.hero === state.hero;
    const hero = typeof player.hero === "number" ? player.hero : -1;
    row.classList.toggle("me", isMe);
    row.classList.toggle("away", player.here === false);
    row.classList.toggle("bot", !!player.bot);
    setSprite(row.querySelector(".sprite"), hero, typeof player.look === "number" ? player.look : isMe ? state.look : 0);
    setText(row.querySelector(".pname"), `${player.captain ? "* " : ""}${player.name || "?"}`);
    const phero = row.querySelector(".phero");
    setText(phero, hero >= 0 ? heroName(hero) : "PICKING A HERO...");
    phero.style.color = hero >= 0 ? heroColor(hero) : "";
    const tag = row.querySelector(".tag");
    tag.className = player.bot ? "tag bot" : player.ready ? "tag ready" : "tag";
    setText(tag, player.bot ? "BOT" : player.here === false ? "AWAY" : player.ready ? "READY" : "CUSTOMIZING");
    if (player.joining) setText(tag, "DROPS IN");
    const kick = row.querySelector(".kick");
    kick.hidden = !state.captain || isMe || player.id === undefined;
    drawKick(id, kick);
  });
  for (const [id, row] of rosterRows) {
    if (seen.has(id)) continue;
    row.remove();
    rosterRows.delete(id);
    kickArmed.delete(id);
  }
  const ready = state.ready || performance.now() - readySentAt < READY_HOLD_MS;
  const midRun = state.phase !== "lobby";
  $("readyUp").hidden = ready || midRun;
  $("start").hidden = !state.captain || midRun;
  $("lobbyBack").hidden = !midRun;
  $("lobbySelf").hidden = midRun;
  setText($("lobbyTitle"), midRun ? "LOBBY: ADD OR REMOVE" : "THE PARTY");
  $("start").classList.toggle("off", !state.canStart);
  $("botRow").hidden = !state.captain;
  $("addBot").classList.toggle("off", !state.canAddBot);
  $("removeBot").classList.toggle("off", !state.canRemoveBot);
  $("lobbyNote").textContent = midRun ? "NEW PLAYERS DROP IN AFTER RESUME. X SENDS SOMEONE OFF"
    : !state.captain ? "WAITING FOR THE CAPTAIN TO START"
    : state.canStart ? "YOU'RE THE CAPTAIN" : "EVERYONE NEEDS A HERO FIRST";
  drawTapButtons();
}

onPress($("addBot"), () => {
  if (!state || !state.captain) return;
  if (!state.canAddBot) { nudge($("addBot")); return; }
  sendJson({ t: "cap", cmd: "addBot" });
  markSent($("addBot"));
});

onPress($("removeBot"), () => {
  if (!state || !state.captain) return;
  if (!state.canRemoveBot) { nudge($("removeBot")); return; }
  sendJson({ t: "cap", cmd: "removeBot" });
  markSent($("removeBot"));
});

onPress($("start"), () => {
  if (!state || !state.captain) return;
  if (!state.canStart) { nudge($("start")); return; }
  sendJson({ t: "cap", cmd: "start" });
});

onPress($("readyUp"), () => {
  sendJson({ t: "ready", on: true });
  readySentAt = performance.now();
  $("readyUp").hidden = true;
});

$("changeHero").addEventListener("click", () => {
  sendJson({ t: "ready", on: false });
  step = "hero";
  route();
});

$("changeLook").addEventListener("click", () => {
  if (!state || state.hero < 0) return;
  sendJson({ t: "ready", on: false });
  openDress(state.hero);
});

$("rename").addEventListener("click", () => openName(true));

$("leave").addEventListener("click", () => {
  sendJson({ t: "leave" });
  joined = false;
  state = hand = null;
  openName(false);
  drawPause();
});

// ---------- Waiting, ended, and the TV's "click to continue" ----------

// waitTap is only ever true for the captain: only the captain's tap moves the TV on.
function drawTapButtons() {
  const on = !!(state && state.waitTap);
  document.querySelectorAll(".tapBtn").forEach(button => { button.hidden = !on; });
}

/** The waiting line: the captain has TAP TO CONTINUE; everyone else sees who the TV waits for. */
function waitLine() {
  if (state && state.waitTap) return "THE TV WAITS FOR YOU";
  const who = state && typeof state.waitWho === "string" ? state.waitWho.trim() : "";
  return who ? `WAITING FOR ${who.toUpperCase()}` : "WATCH THE TV";
}

// A short cooldown: the next "click to continue" screen can put the button right back under the same thumb.
const TAP_COOLDOWN_MS = 500;
let lastTapAt = -1e9;

document.querySelectorAll(".tapBtn").forEach(button => onPress(button, () => {
  if (!state || !state.waitTap || performance.now() - lastTapAt < TAP_COOLDOWN_MS) return;
  lastTapAt = performance.now();
  sendJson({ t: "tap" });
  restart(button, "pressed");
  setTimeout(() => button.classList.remove("pressed"), 160);
}));

function drawWaiting() {
  $("banner").textContent = (state && state.banner) || "GET READY!";
  const hero = state ? state.hero : -1;
  setSprite($("waitSprite"), hero, state ? state.look : 0);
  const dropping = state && state.phase !== "lobby" && state.running && !state.inBand && hero >= 0;
  setText($("waitNote"), dropping ? "YOU DROP IN AT THE NEXT TURN BREAK!" : state && state.phase !== "lobby" && hero < 0 ? "PICK A HERO TO JOIN IN" : waitLine());
  drawTapButtons();
}

function drawEnded() {
  const result = $("result");
  const won = state.result === "won", lost = state.result === "lost";
  result.textContent = won ? "YOU WON!" : lost ? "THE PARTY FELL" : "THE END";
  result.className = `result ${won ? "won" : lost ? "lost" : ""}`;
  setSprite($("endSprite"), state.hero, state.look);
  setText($("endNote"), waitLine());
  drawTapButtons();
}

// ---------- Votes: the difficulty and each shop (Juice 1: menu buttons) ----------

// One button per option, made once and kept: a new vote reuses them, so nothing is rebuilt under a finger.
const voteButtons = [];        // {button, name, blurb, tag, pips}
let voteGuess = null;          // {v, until}: the option just tapped, until the host agrees
let voteKey = "";
const MAX_PIPS = 6;            // more voters than this: the count is a number

function makeVoteButton(i) {
  const button = document.createElement("button");
  button.type = "button";
  button.className = "voteOpt";
  button.innerHTML = '<span class="vText"><span class="vName"></span><span class="vBlurb"></span></span>' +
    '<span class="vSide"><span class="vTag"></span><span class="vPips"></span></span>';
  onPress(button, () => pressVote(i));
  const q = sel => button.querySelector(sel);
  return { button, name: q(".vName"), blurb: q(".vBlurb"), tag: q(".vTag"), pips: q(".vPips") };
}

/** The live count: a pip per voter, filled for each vote (a number when the party is big). */
function drawPips(entry, votes, voters) {
  const box = entry.pips;
  if (voters > MAX_PIPS) {
    if (box.children.length) box.textContent = "";
    setText(box, String(votes));
    return;
  }
  if (box.children.length !== voters) {
    box.textContent = "";
    for (let i = 0; i < voters; i++) box.appendChild(document.createElement("i"));
  }
  [...box.children].forEach((pip, i) => pip.classList.toggle("on", i < votes));
}

function drawVote() {
  const vote = state && state.vote;
  if (!vote) return;
  const options = Array.isArray(vote.options) ? vote.options : [];
  const box = $("voteOptions");
  while (voteButtons.length < options.length) {
    const entry = makeVoteButton(voteButtons.length);
    voteButtons.push(entry);
    box.appendChild(entry.button);
  }
  const key = `${vote.kind}|${options.map(o => o && o.name).join(",")}`;
  if (key !== voteKey) { voteKey = key; voteGuess = null; } // a new vote: last vote's tap means nothing here
  const now = performance.now();
  const real = typeof vote.mine === "number" ? vote.mine : -1;
  if (voteGuess && (voteGuess.v === real || now > voteGuess.until)) voteGuess = null;
  const mine = voteGuess ? voteGuess.v : real;
  const voters = Math.max(0, vote.voters | 0);
  setText($("voteTitle"), vote.title || "VOTE");
  voteButtons.forEach((entry, i) => {
    const option = options[i];
    entry.button.hidden = !option;
    if (!option) return;
    const off = !!option.off;
    const votes = Math.max(0, option.votes | 0);
    entry.button.style.setProperty("--opt", safeColor(option.color, "#ffd84a"));
    entry.button.classList.toggle("mine", i === mine && !off);
    entry.button.classList.toggle("off", off);
    setText(entry.name, option.name || "?");
    setText(entry.blurb, option.blurb || "");
    setText(entry.tag, off ? "SOLD OUT" : i === mine ? "YOUR VOTE" : "");
    drawPips(entry, votes, Math.max(voters, votes));
  });
  setText($("voteCount"), `VOTED ${Math.max(0, vote.voted | 0)} / ${voters}`);
}

function pressVote(i) {
  const vote = state && state.vote;
  const entry = voteButtons[i];
  if (!vote || !entry || isPaused()) return;
  const option = at(vote.options, i);
  if (!option || option.off) { nudge(entry.button); return; }
  voteGuess = { v: i, until: performance.now() + GUESS_MS };
  sendJson({ t: "vote", v: i });
  restart(entry.button, "pressed");
  setTimeout(() => entry.button.classList.remove("pressed"), 160);
  drawVote();
  // If the host never agrees, the guess runs out: show what the host says.
  setTimeout(() => { if (current === "vote") drawVote(); }, GUESS_MS + 30);
}

// ---------- Pause: the captain's corner button, and the PAUSED overlay on every phone ----------

const isPaused = () => !!(joined && state && state.paused);
let pausedSince = 0;

let lobbyOpen = false, settingsOpen = false, confirmAction = null;

function drawPause() {
  const running = !!(joined && state && (state.phase === "run" || state.phase === "fight"));
  const captain = !!(state && state.captain);
  // Only the captain pauses (Andrew, Nov 14); everyone else gets LEAVE GAME instead.
  document.querySelectorAll(".pauseBtn").forEach(button => { button.hidden = !running || !captain || isPaused(); });
  document.querySelectorAll(".leaveBtn").forEach(button => { button.hidden = !running || captain || isPaused(); });
  const overlay = $("paused");
  const on = isPaused() && !(lobbyOpen && captain);
  if (on && overlay.hidden) pausedSince = performance.now();
  overlay.hidden = !on;
  if (!isPaused()) { lobbyOpen = false; settingsOpen = false; }
  if (!on) { $("settings").hidden = !settingsOpen || !isPaused(); return; }
  $("pauseMenu").hidden = !captain || settingsOpen;
  $("settings").hidden = !settingsOpen;
  $("pauseQuit").hidden = !state.canQuit;
  const boss = (Array.isArray(state.roster) ? state.roster : []).find(p => p.captain);
  setText($("pausedBy"), captain ? "EVERYONE WAITS FOR YOU" : `PAUSED BY ${(boss && boss.name) || "THE CAPTAIN"}`);
  if (settingsOpen) drawSettings();
}

// ---------- The captain's pause menu: RESUME, SETTINGS, LOBBY, MAIN MENU, QUIT GAME (the TV's list) ----------

onPress($("pauseSettings"), () => { if (!isPaused()) return; settingsOpen = true; drawPause(); });
onPress($("pauseLobby"), () => {
  if (!isPaused() || !state || !state.captain) return;
  lobbyOpen = true;
  drawPause();
  route();
});
onPress($("pauseMainMenu"), () => askConfirm("BACK TO THE MAIN MENU? THE RUN ENDS FOR EVERYONE.", "MAIN MENU", () => sendJson({ t: "cap", cmd: "mainMenu" })));
onPress($("pauseQuit"), () => askConfirm("QUIT THE GAME ON THE TV?", "QUIT GAME", () => sendJson({ t: "cap", cmd: "quit" })));
onPress($("lobbyBack"), () => { lobbyOpen = false; drawPause(); route(); });

// SETTINGS: the TV's music and sound (the captain's), and this phone's own sound.
function drawSettings() {
  const captain = !!(state && state.captain);
  $("musicRow").hidden = !captain;
  $("tvSfxRow").hidden = !captain;
  if (!sliderHeld.music) $("musicVol").value = String(state && typeof state.music === "number" ? state.music : 100);
  if (!sliderHeld.sfx) $("tvSfxVol").value = String(state && typeof state.sfx === "number" ? state.sfx : 100);
  if (!sliderHeld.phone) $("phoneVol").value = String(Math.round((window.PhoneSfx ? window.PhoneSfx.volume : 1) * 100));
}

const sliderHeld = {};
function bindSlider(id, key, send) {
  const el = $(id);
  el.addEventListener("pointerdown", () => { sliderHeld[key] = true; });
  ["pointerup", "pointercancel", "change"].forEach(type => el.addEventListener(type, () => {
    sliderHeld[key] = false;
    send(parseInt(el.value, 10) || 0, true);
  }));
  el.addEventListener("input", () => send(parseInt(el.value, 10) || 0, false));
}
bindSlider("musicVol", "music", v => sendJson({ t: "cap", cmd: "music", v }));
bindSlider("tvSfxVol", "sfx", (v, done) => { if (done) sendJson({ t: "cap", cmd: "sfx", v }); });
bindSlider("phoneVol", "phone", (v, done) => {
  if (window.PhoneSfx) window.PhoneSfx.setVolume(v / 100);
  if (done) sfx("click");
});
onPress($("settingsBack"), () => { settingsOpen = false; drawPause(); });
// Everyone can set their phone's own sound, paused or not, from the corner menu while waiting.

// ---------- Leave the game (not the captain): a confirm, then the hero ascends out on the TV ----------

document.querySelectorAll(".leaveBtn").forEach(button => onPress(button, () => {
  if (!state || state.captain) return;
  askConfirm("LEAVE THE GAME? YOUR HERO FLIES OFF THE TV. YOU CAN SCAN IN AGAIN LATER.", "LEAVE", leaveGame);
}));

function leaveGame() {
  sendJson({ t: "leave" });
  joined = false;
  state = hand = null;
  step = null;
  $("goneText").textContent = "YOU LEFT THE GAME. THANKS FOR PLAYING!";
  $("rejoin").hidden = false;
  show("gone");
  drawPause();
}

function askConfirm(text, yes, action) {
  confirmAction = action;
  setText($("confirmText"), text);
  setText($("confirmYes"), yes);
  $("confirm").hidden = false;
}
onPress($("confirmYes"), () => {
  const action = confirmAction;
  confirmAction = null;
  $("confirm").hidden = true;
  if (action) action();
});
onPress($("confirmNo"), () => { confirmAction = null; $("confirm").hidden = true; });

document.querySelectorAll(".pauseBtn").forEach(button => onPress(button, () => {
  if (!state || !state.captain || isPaused()) return;
  sendJson({ t: "cap", cmd: "pause" });
  markSent(button);
}));

onPress($("resume"), () => {
  if (!state || !state.captain || !isPaused() || performance.now() - pausedSince < RESUME_GUARD_MS) return;
  sendJson({ t: "cap", cmd: "resume" });
  markSent($("resume"));
});

// ---------- The dice tray ----------

// Each die is a button (it never moves, so a tap always lands) holding a span drawn from dice.png at a whole-number
// scale. The span is what hops, shakes and drops. One requestAnimationFrame loop runs while something moves.
const dice = [];               // {button, art, col, row, pos}
const tumbling = [false, false, false, false, false];
const selGuess = [null, null, null, null, null];    // {v, until}: a tapped die's guessed state
let targetGuess = null;
let lastRoll = null, lastEventId = null;
let rollAnim = null;           // {start, landAt[] (s, -1 = not rolled), landed[]}
let farkleAnim = null;         // {start, dice[]}
let queuedEvent = null;
let enemyKey = "";
let dieScale = 0, diceFrame = 0;

function buildDice() {
  const tray = $("tray");
  for (let i = 0; i < 5; i++) {
    const button = document.createElement("button");
    button.type = "button";
    button.className = "die";
    button.setAttribute("aria-label", `Die ${i + 1}`);
    const art = document.createElement("span");
    art.className = "art";
    art.insertAdjacentHTML("beforeend", SWORD_SVG);
    button.appendChild(art);
    onPress(button, () => toggleDie(i));
    tray.appendChild(button);
    dice.push({ button, art, col: -1, row: -1, pos: "" });
  }
  if (typeof ResizeObserver === "function") new ResizeObserver(fitDice).observe(tray);
  window.addEventListener("resize", fitDice);
}

// The biggest whole-number scale of the 16 px dice that fits the tray. Each die's slot is the die plus a 4 px
// (screen) gap, and 24 sheet px high: 6 above for the hop and the raise, 2 below for the drop.
function fitDice() {
  const tray = $("tray");
  const w = tray.clientWidth, h = tray.clientHeight;
  if (!w || !h) return;
  const scale = Math.max(2, Math.min(10, Math.floor(Math.min((w - 5 * DIE_GAP) / (5 * 16), h / 24))));
  if (scale === dieScale) return;
  dieScale = scale;
  tray.style.setProperty("--s", String(scale));
  for (const d of dice) d.pos = "";
  if (hand) renderDice(performance.now());
}

const faceOf = i => {
  const f = at(hand && hand.faces, i);
  return f >= 1 && f <= 6 ? f : 0;
};

const live = i => !!hand && !at(hand.kept, i) && !at(hand.pinned, i);

/** Turn-based combat: only the seat whose turn it is rolls, picks and banks. A host without turns: always yours. */
const myTurn = () => !!hand && hand.turn !== false;

function canPick(i) {
  return myTurn() && !!at(hand.pick, i) && !at(hand.kept, i) && !at(hand.pinned, i) && !tumbling[i] && !isPaused();
}

/** A tap while it's someone else's turn: wiggle what was tapped and the banner that says whose turn it is. */
function notYourTurn(element) {
  nudge(element);
  if (!$("turnTag").hidden) nudge($("turnTag"));
}

function selShown(i, now) {
  const real = !!at(hand.sel, i);
  const guess = selGuess[i];
  if (!guess) return real;
  if (guess.v === real || now > guess.until) { selGuess[i] = null; return real; }
  return guess.v;
}

function toggleDie(i) {
  if (!hand || isPaused()) return;
  if (!myTurn()) { notYourTurn(dice[i].button); return; }
  if (!canPick(i)) { if (!tumbling[i]) nudge(dice[i].button); return; }
  const now = performance.now();
  selGuess[i] = { v: !selShown(i, now), until: now + GUESS_MS };
  sendJson({ t: "toggle", v: i });
  sfx("toggle");
  drawDice();
}

const dieCell = (col, row, y, cls, x = 0) => ({ col, row, x, y, cls });

/** What die i shows at time now (ms): its dice.png cell, its offset in sheet pixels (y up) and a class. */
function dieLook(i, now) {
  const phase = hand.phase || "ready";
  const face = faceOf(i) || IDLE_FACES[i];
  if (rollAnim && rollAnim.landAt[i] >= 0) {
    // CombatHud.PlayRoll: tumble frames from 2 x slot on a sine hop, land on the face, a 1 px settle dip.
    const t = (now - rollAnim.start) / 1000, landAt = rollAnim.landAt[i];
    if (t < landAt)
      return dieCell((2 * i + Math.floor(t / TUMBLE_FRAME_S)) % 6, ROW.tumble, Math.sin((t / landAt) * Math.PI) * HOP_PX, "roll");
    return dieCell(face - 1, ROW.face, t - landAt < SETTLE_S ? -SETTLE_PX : 0, "roll");
  }
  if (at(hand.pinned, i)) return dieCell(face - 1, ROW.dead, -DROP_PX, "pinned");
  if (farkleAnim && farkleAnim.dice[i]) {
    // CombatHud.PlayFarkle: dead, a 1 px shake left and right, then a 2 px drop.
    const t = (now - farkleAnim.start) / 1000;
    if (t < SHAKE_S) return dieCell(face - 1, ROW.dead, 0, "dead", Math.floor(t / SHAKE_STEP_S) % 2 === 0 ? 1 : -1);
    return dieCell(face - 1, ROW.dead, -DROP_PX * Math.min(1, (t - SHAKE_S) / DROP_RAMP_S), "dead");
  }
  if (phase === "ready") return dieCell(IDLE_FACES[i] - 1, ROW.face, 0, "idle");
  if (at(hand.kept, i)) return dieCell(face - 1, ROW.kept, 0, "kept");
  if (phase === "lucky") return dieCell(face - 1, ROW.face, 1, "lucky");
  if (phase === "farkled") return dieCell(face - 1, ROW.dead, -DROP_PX, "dead");
  if (selShown(i, now)) return dieCell(face - 1, ROW.kept, RAISE_PX, "sel");
  if (canPick(i)) {
    // The TV's slow ripple across the pickable dice: up a little for a bit under half of each cycle.
    const wave = Math.sin(((now / 1000) * 1.4 - i * 0.18) * Math.PI * 2);
    return dieCell(face - 1, ROW.face, wave > 0.25 ? BOB_PX : 0, "pick");
  }
  return dieCell(face - 1, ROW.face, 0, phase === "choosing" ? "free" : "");
}

function renderDice(now) {
  if (!hand) return;
  // wait: your dice sit dimmed; stolen: the Baron knocked them out of every tray, until they come back.
  const trayClass = `tray ${hand.phase || ""}${myTurn() ? "" : " wait"}${hand.stolen ? " stolen" : ""}`;
  if ($("tray").className !== trayClass) $("tray").className = trayClass;
  if (rollAnim) {
    const t = (now - rollAnim.start) / 1000;
    rollAnim.landAt.forEach((landAt, i) => {
      if (landAt < 0 || rollAnim.landed[i] || t < landAt) return;
      rollAnim.landed[i] = true;
      landClick();
    });
  }
  const scale = dieScale || 4;
  dice.forEach((d, i) => {
    const l = dieLook(i, now);
    const cls = `die ${l.cls}`;
    if (d.button.className !== cls) d.button.className = cls;
    if (d.col !== l.col) { d.col = l.col; d.art.style.setProperty("--col", String(l.col)); }
    if (d.row !== l.row) { d.row = l.row; d.art.style.setProperty("--row", String(l.row)); }
    const x = Math.round(l.x * scale), y = -Math.round(l.y * scale);
    const pos = `${x},${y}`;
    if (d.pos !== pos) { d.pos = pos; d.art.style.transform = `translate(${x}px, ${y}px)`; }
  });
}

const diceMoving = () => !!hand && (!!rollAnim || !!farkleAnim || (hand.phase === "choosing" && [0, 1, 2, 3, 4].some(canPick)));

/** Ends animations whose time is up (the loop stops while the tray is hidden). True if the roll ended: endRoll redrew. */
function expireDice(now) {
  if (farkleAnim && now - farkleAnim.start >= FARKLE_S * 1000) farkleAnim = null;
  if (rollAnim && now - rollAnim.start >= ROLL_S * 1000) { endRoll(); return true; }
  return false;
}

function animateDice() {
  if (diceFrame || current !== "play" || !diceMoving()) return;
  const run = () => {
    diceFrame = 0;
    const now = performance.now();
    if (!expireDice(now)) renderDice(now); // endRoll redraws the hand, which may start the next frame itself
    if (!diceFrame && current === "play" && diceMoving()) diceFrame = requestAnimationFrame(run);
  };
  diceFrame = requestAnimationFrame(run);
}

function drawDice() {
  const now = performance.now();
  if (!expireDice(now)) renderDice(now);
  animateDice();
}

// The dice in "rolled" tumble and land one after another on the faces the host's RNG chose (0.55 s in all).
function startRoll(rolled, pinned) {
  const landAt = [-1, -1, -1, -1, -1];
  let order = 0;
  for (let i = 0; i < 5; i++) {
    tumbling[i] = !!at(rolled, i) && !at(pinned, i);
    if (tumbling[i]) landAt[i] = FIRST_LAND_S + LAND_STEP_S * order++;
  }
  if (!order) return;
  farkleAnim = null;
  rollAnim = { start: performance.now(), landAt, landed: [false, false, false, false, false] };
  sfx("roll");
  animateDice();
}

function endRoll() {
  rollAnim = null;
  tumbling.fill(false);
  if (queuedEvent) { const event = queuedEvent; queuedEvent = null; fireEvent(event); }
  if (current === "play") drawHand();
  else renderDice(performance.now());
}

// A tiny synth click as each die lands (Juice 1). Browsers keep audio muted until the first tap.
let audio = null;
function unlockAudio() {
  try {
    if (!audio) {
      const Context = window.AudioContext || window.webkitAudioContext;
      if (!Context) return;
      audio = new Context();
    }
    if (audio.state === "suspended") audio.resume();
  } catch { audio = null; }
}
for (const type of ["pointerdown", "touchend", "click"])
  document.addEventListener(type, unlockAudio, { capture: true, passive: true });

function landClick() {
  if (window.PhoneSfx) { sfx("land"); return; }
  if (!audio || audio.state !== "running" || document.hidden) return;
  try {
    const t = audio.currentTime;
    const osc = audio.createOscillator(), gain = audio.createGain();
    osc.type = "square";
    osc.frequency.setValueAtTime(700 + Math.random() * 250, t);
    osc.frequency.exponentialRampToValueAtTime(220, t + 0.03);
    gain.gain.setValueAtTime(0.04, t);
    gain.gain.exponentialRampToValueAtTime(0.0001, t + 0.045);
    osc.connect(gain);
    gain.connect(audio.destination);
    osc.start(t);
    osc.stop(t + 0.05);
  } catch { /* no sound is fine */ }
}

// YOUR TURN (Juice 3): the whole screen blinks three times over 1.2 s, the phone buzzes three times and beeps
// three rising notes, one per blink. Loud on purpose: it has to reach a phone lying on the sofa. It only happens
// once a turn, which keeps it from wearing out.
// ---------- YOUR TURN: a nudge for a player who hasn't noticed ----------

let lastTouchAt = -1e9, openedAt = -1e9;
let nudgeTurnId = null, nudgeFrom = 0, nudged = false;
["pointerdown", "touchstart", "keydown"].forEach(kind =>
  document.addEventListener(kind, () => { lastTouchAt = performance.now(); }, { capture: true, passive: true }));

function armTurnNudge(turnId) {
  nudgeTurnId = turnId;
  nudgeFrom = performance.now();
  nudged = false;
}

function checkTurnNudge() {
  if (nudged || nudgeTurnId === null || !hand || hand.turn !== true || hand.turnId !== nudgeTurnId) return;
  if (current !== "play" || isPaused() || document.hidden) return;
  if (performance.now() - Math.max(nudgeFrom, lastTouchAt) < TURN_IDLE_MS) return;
  nudged = true;
  blinkYourTurn();
}

setInterval(checkTurnNudge, 200);

function blinkYourTurn() {
  restart($("turnFlash"), "show");
  buzz(TURN_BUZZ);
  if (window.PhoneSfx) { sfx("turn"); return; }
  if (!audio || audio.state !== "running" || document.hidden) return;
  try {
    [660, 880, 1175].forEach((freq, k) => {
      const t = audio.currentTime + k * TURN_BEEP_S;
      const osc = audio.createOscillator(), gain = audio.createGain();
      osc.type = "square";
      osc.frequency.setValueAtTime(freq, t);
      gain.gain.setValueAtTime(0.06, t);
      gain.gain.exponentialRampToValueAtTime(0.0001, t + 0.16);
      osc.connect(gain);
      gain.connect(audio.destination);
      osc.start(t);
      osc.stop(t + 0.17);
    });
  } catch { /* no sound is fine */ }
}

function onHand(message) {
  if (!joined) return;
  expireDice(performance.now());
  // A new roll tumbles; a lower number means the host started counting again, so nothing tumbles.
  const rolledNow = lastRoll !== null && typeof message.roll === "number" && message.roll > lastRoll;
  if (typeof message.roll === "number") lastRoll = message.roll;
  // One-shot events fire once, when eventId goes up. The first hand we see only sets the count.
  const fresh = lastEventId !== null && typeof message.eventId === "number" && message.eventId > lastEventId && message.event;
  if (typeof message.eventId === "number") lastEventId = message.eventId;

  // A hand from just after the fight ended still carries its event (TOO LATE!), but its dice are stale.
  // (The host only sends hands during a fight; one that beats the "fight" state here is the fight's first hand.)
  const inFight = !state || state.phase === "fight" || state.phase === "run";
  // YOUR TURN when turnId changes and the turn is ours. The first hand on a link only sets the count, unless this
  // link watched the fight start (then that first hand is the fight's first turn).
  // YOUR TURN (Andrew, Nov 13): only once the turn has been yours for TURN_IDLE_MS with no touch on the screen.
  if (inFight && typeof message.turnId === "number") {
    lastTurnId = message.turnId;
    sawNonFight = false;
    if (message.turn === true && nudgeTurnId !== message.turnId) armTurnNudge(message.turnId);
  }
  if (inFight) {
    if (rolledNow) { selGuess.fill(null); startRoll(message.rolled, message.pinned); }
    hand = message;
  }
  if (fresh) {
    // NO DICE and HOT DICE wait for the dice to land.
    if (rollAnim && (message.event === "farkle" || message.event === "hot")) queuedEvent = message.event;
    else fireEvent(message.event);
  }
  if (!inFight) return;
  if (current === "play") drawHand();
  else route();
}

const EVENT_TEXT = {
  farkle: "NO DICE!", hot: "HOT DICE!", huge: "ULTIMATE!", toolate: "TOO LATE!",
  // The Baron's dice moves (playtest, Nov 25): his sword through a die, and the fourth-wall blow.
  pinned: "A DIE IS PINNED!", stolen: "THE DICE ARE MINE!", back: "THE DICE ARE BACK!",
};

function fireEvent(event) {
  if (event === "hit") { restart($("edge"), "show"); return; }
  if (event === "farkle") sfx("bust");
  if (event === "hot") sfx("hot");
  if (event === "farkle" && hand) {
    farkleAnim = { start: performance.now(), dice: [0, 1, 2, 3, 4].map(live) };
    animateDice();
  }
  const text = EVENT_TEXT[event];
  if (!text) return;
  const flash = $("flash");
  flash.textContent = text;
  flash.className = `flash ${event}`;
  restart(flash, "show");
}

const ROLL_LABEL = { ready: "ROLL", choosing: "ROLL AGAIN", farkled: "NO DICE", lucky: "LUCKY!", locked: "WAIT..." };
// A Lucky Strike waits for its player's press (Andrew, Nov 14); a bust passes the turn by itself.
const COMBO_HINT = { ready: "ROLL THE DICE!", choosing: "PICK SCORING DICE", farkled: "NO DICE! NEXT PLAYER...", lucky: "TAP LUCKY STRIKE!", locked: "" };

function setBar(fill, value, max) {
  const share = max > 0 ? Math.max(0, Math.min(1, value / max)) : 0;
  fill.style.width = `${(share * 100).toFixed(1)}%`;
  return share;
}

function drawHand() {
  if (!hand || !state) return;
  const h = hand;
  const phase = h.phase || "ready";

  // Top: you, the party's health, the connection.
  $("meName").textContent = state.name || name;
  setSprite($("meSprite"), state.hero, state.look);
  const pool = setBar($("poolFill"), h.pool, h.poolMax);
  $("poolText").textContent = `PARTY ${Math.max(0, Math.round(h.pool || 0))}/${Math.round(h.poolMax || 0)}`;
  $("poolFill").parentElement.classList.toggle("low", pool < 0.3);

  drawEnemies(h);
  $("busy").textContent = h.busy || "";

  // Whose turn: nothing extra on yours (the YOUR TURN blink said it); someone else's name over the tray otherwise.
  const mine = myTurn();
  drawTurnTag(h, mine);
  $("play").classList.toggle("theirTurn", !mine); // the emotes take ROLL and BANK's place
  if (!mine) $("turnFlash").classList.remove("show"); // the turn already moved on: stop shouting YOUR TURN

  // Points and the combo, with its tier glow.
  $("points").textContent = String(Math.max(0, Math.round(h.points || 0)));
  $("combo").textContent = mine ? h.combo || COMBO_HINT[phase] || "" : "WAITING FOR YOUR TURN";
  const tier = h.combo && mine ? h.tier | 0 : 0;
  $("points").parentElement.className = `score t${tier}`;

  drawDice();

  // ULTIMATE: the banner when banking would cast it, and the meter.
  const move = h.hugeName || "ULTIMATE";
  $("ultReady").hidden = !h.huge;
  $("ultReady").textContent = `ULTIMATE READY: ${move}!`;
  const meter = $("meterFill").parentElement;
  const full = h.meterMax > 0 && h.meter >= h.meterMax;
  setBar($("meterFill"), h.meter, h.meterMax);
  meter.classList.toggle("full", full);
  $("meterText").textContent = full ? "ULTIMATE FULL!" : "ULTIMATE";

  // ROLL, with the NO DICE odds.
  const roll = $("roll");
  roll.classList.toggle("off", !mine || !h.canRoll || !!rollAnim || isPaused());
  $("rollLabel").textContent = mine ? ROLL_LABEL[phase] || "ROLL" : "WAIT...";
  const odds = $("odds");
  const showOdds = mine && typeof h.odds === "number" && h.odds >= 0 && phase !== "locked";
  odds.hidden = !showOdds;
  if (showOdds) {
    odds.textContent = `NO DICE ${Math.round(h.odds)}%`;
    odds.className = `odds ${h.odds >= 50 ? "high" : h.odds >= 25 ? "mid" : "low"}`;
  }

  // BANK: an attack, or your ULTIMATE in gold.
  const bank = $("bank");
  const lucky = mine && phase === "lucky" && !!h.canBank;
  bank.classList.toggle("off", !mine || !h.canBank || isPaused());
  bank.classList.toggle("ult", mine && !!h.huge && !lucky);
  bank.classList.toggle("lucky", lucky);
  $("play").classList.toggle("luckyWait", lucky);
  bank.textContent = lucky ? "LUCKY STRIKE!" : mine && h.huge ? `ULTIMATE: ${move}!` : mine && h.attack > 0 ? `ATTACK ${Math.round(h.attack)}` : "ATTACK";

  // The Lucky Die is the party's: anyone may use it, on their own turn.
  const item = $("item");
  const items = h.items | 0;
  item.hidden = items <= 0;
  item.textContent = `LUCKY DIE X${items}`;
  item.classList.toggle("off", !mine || phase === "locked" || isPaused());
}

const possessive = who => (/S$/.test(who) ? `${who}'` : `${who}'S`);

/** Over the tray while it's someone else's turn: "ANNA'S TURN" in her hero's colour, or the enemies' turn in red. */
function drawTurnTag(h, mine) {
  const tag = $("turnTag");
  tag.hidden = mine;
  if (mine) return;
  const who = typeof h.turnName === "string" ? h.turnName.trim().toUpperCase() : "";
  const hero = typeof h.turnHero === "number" ? h.turnHero : -1;
  setText(tag, who ? `${possessive(who)} TURN` : "ENEMY TURN");
  tag.style.setProperty("--who", !who ? "#ff6050" : hero >= 0 ? heroColor(hero) : "#f4ecd8");
}

function drawEnemies(h) {
  const list = Array.isArray(h.enemies) ? h.enemies : [];
  const box = $("enemies");
  // Chips are only rebuilt when the line-up changes, never for a health change.
  const key = list.map(e => `${e.name}|${e.big ? 1 : 0}`).join(",");
  if (key !== enemyKey) {
    enemyKey = key;
    box.textContent = "";
    list.forEach((_, i) => box.appendChild(makeEnemyChip(i)));
  }
  const now = performance.now();
  if (targetGuess && (targetGuess.v === h.target || now > targetGuess.until)) targetGuess = null;
  const target = targetGuess ? targetGuess.v : h.target;
  [...box.children].forEach((chip, i) => {
    const e = list[i];
    if (!e) return;
    const alive = e.alive !== false && e.hp > 0;
    chip.querySelector(".ename").textContent = e.name || "?";
    setBar(chip.querySelector(".hp i"), e.hp, e.max);
    chip.classList.toggle("big", !!e.big);
    chip.classList.toggle("dead", !alive);
    chip.classList.toggle("target", alive && i === target);
  });
}

function makeEnemyChip(i) {
  const chip = document.createElement("button");
  chip.type = "button";
  chip.className = "enemy";
  chip.innerHTML = '<span class="ename"></span><span class="ebar hp"><i></i></span>';
  onPress(chip, () => aim(i));
  return chip;
}

function aim(i) {
  const e = hand && at(hand.enemies, i);
  if (!e || e.alive === false || e.hp <= 0 || isPaused()) return;
  targetGuess = { v: i, until: performance.now() + GUESS_MS };
  sendJson({ t: "target", v: i });
  drawEnemies(hand);
}

/** A short grey-out after a press, so a double tap doesn't look like it did nothing twice. */
function markSent(button) {
  button.classList.add("sent");
  setTimeout(() => button.classList.remove("sent"), 250);
}

onPress($("roll"), () => {
  if (isPaused()) return;
  if (hand && !myTurn()) { notYourTurn($("roll")); return; }
  if (!hand || !hand.canRoll || rollAnim) { nudge($("roll")); return; }
  sendJson({ t: "roll" });
  markSent($("roll"));
});

onPress($("bank"), () => {
  if (isPaused()) return;
  if (hand && !myTurn()) { notYourTurn($("bank")); return; }
  if (!hand || !hand.canBank) { nudge($("bank")); return; }
  sendJson({ t: "bank" });
  markSent($("bank"));
  if (hand.phase === "lucky") luckyBurst();
});

/**
 * LUCKY STRIKE! pressed (Juice 9 on the phone, as the TV's activation): the screen flashes gold, rays spin out from the
 * button, the dice jump and glow, LUCKY STRIKE! slams in, the phone shakes, buzzes and rings. About 1.4 s, then gone.
 */
function luckyBurst() {
  const burst = $("luckyBurst");
  const box = $("bank").getBoundingClientRect();
  burst.style.setProperty("--x", `${Math.round(box.left + box.width / 2)}px`);
  burst.style.setProperty("--y", `${Math.round(box.top + box.height / 2)}px`);
  restart(burst, "show");
  restart($("app"), "luckyShake");
  restart($("tray"), "luckyDice");
  buzz([90, 40, 60, 40, 160]);
  sfx("lucky");
  setTimeout(() => { burst.classList.remove("show"); $("app").classList.remove("luckyShake"); $("tray").classList.remove("luckyDice"); }, 1500);
}

onPress($("item"), () => {
  if (isPaused()) return;
  if (hand && !myTurn()) { notYourTurn($("item")); return; }
  if (!hand || (hand.items | 0) <= 0 || hand.phase === "locked") { nudge($("item")); return; }
  sendJson({ t: "item" });
  markSent($("item"));
});

// ---------- Clock ping (Slap Soccer's bytes: 9 out [0x02 + float64 ms], 17 back with the host's clock) ----------

const pingBuffer = new ArrayBuffer(9), pingView = new DataView(pingBuffer);
const rtts = [];
let lastPongAt = -1e9;

function sendPing() {
  if (!socket || socket.readyState !== 1) return;
  pingView.setUint8(0, PING);
  pingView.setFloat64(1, performance.now(), true);
  socket.send(pingBuffer);
}

function onPong(view) {
  if (view.byteLength !== 17 || view.getUint8(0) !== PING) return;
  const roundTrip = performance.now() - view.getFloat64(1, true);
  if (!(roundTrip >= 0)) return;
  rtts.push(roundTrip);
  if (rtts.length > 20) rtts.shift();
  lastPongAt = performance.now();
  queueDebug();
}

const medianRtt = () => (rtts.length ? [...rtts].sort((a, b) => a - b)[rtts.length >> 1] : 0);

function drawDots() {
  const open = socket && socket.readyState === 1;
  const fresh = performance.now() - lastPongAt < 2000;
  const kind = !open || !fresh ? "" : medianRtt() > 150 ? "slow" : "good";
  document.querySelectorAll(".dot").forEach(dot => { dot.className = kind ? `dot ${kind}` : "dot"; });
}

setInterval(() => {
  if (linkStale()) { dropLink(); return; }
  sendPing();
  drawDots();
}, PING_MS);

// ---------- ?debug=1: the last raw message and the round trip, in a corner ----------

let debugQueued = false;
function queueDebug() {
  if (!debugOn || debugQueued) return;
  debugQueued = true;
  requestAnimationFrame(() => {
    debugQueued = false;
    const lines = [];
    if (rtts.length) {
      const sorted = [...rtts].sort((a, b) => a - b);
      lines.push(`rtt ${sorted[0].toFixed(0)} / ${sorted[sorted.length >> 1].toFixed(0)} / ${sorted[sorted.length - 1].toFixed(0)} ms (best/typ/worst)`);
    } else lines.push("rtt -");
    lines.push(`screen ${current}${step ? ` (${step})` : ""}${mockOn ? " MOCK" : ""}`);
    lines.push(lastRaw.length > 400 ? `${lastRaw.slice(0, 400)}...` : lastRaw);
    $("debug").textContent = lines.join("\n");
  });
}

// =====================================================================================================
// MOCK HOST (?mock=1): a fake game so every screen can be clicked through in a desktop browser.
// Nothing above depends on it beyond `new MockSocket()` in connect(). Keys: D drops the link, K kicks,
// C toggles whether you are the captain (the first bot is then, and it clicks through the TV's waits by itself),
// P pauses / resumes as that other captain.
// The run: START, a difficulty vote (the bots vote too), TAP TO CONTINUE, then three turn-based fights: your turn,
// each bot's turn (it plays by itself after 1.5 s), the enemies' beat, your turn again. A shop vote follows each
// won fight but the last. The scoring is rough Farkle: 1s and 5s, triples (more of a kind doubles), every picked
// die must score. NO DICE or a bank ends your turn.
// =====================================================================================================

let mockHost = null;

class MockSocket {
  constructor() {
    this.readyState = 0;
    this.binaryType = "arraybuffer";
    if (!mockHost) mockHost = new MockHost();
    mockHost.emit = message => this.deliver(JSON.stringify(message));
    setTimeout(() => { this.readyState = 1; if (this.onopen) this.onopen(); }, 200);
  }

  // A random lag, but in order, like a real WebSocket (an older state must never land after a newer one).
  deliver(data) {
    const now = performance.now();
    this.nextAt = Math.max(now, this.nextAt || 0) + 2 + Math.random() * 20;
    setTimeout(() => { if (this.readyState === 1 && this.onmessage) this.onmessage({ data }); }, this.nextAt - now);
  }

  send(data) {
    if (this.readyState !== 1) return;
    if (data instanceof ArrayBuffer) { // the clock ping: echo the 9 bytes plus our clock in seconds
      const echo = new ArrayBuffer(17);
      new Uint8Array(echo).set(new Uint8Array(data), 0);
      new DataView(echo).setFloat64(9, performance.now() / 1000, true);
      setTimeout(() => { if (this.readyState === 1 && this.onmessage) this.onmessage({ data: echo }); }, 8 + Math.random() * 25);
      return;
    }
    mockHost.receive(JSON.parse(data));
  }

  close() {
    if (this.readyState === 3) return;
    this.readyState = 3;
    mockHost.emit = () => {};
    setTimeout(() => { if (this.onclose) this.onclose(); }, 0);
  }
}

const MOCK_ODDS = [0, 67, 44, 28, 16, 8];      // % chance n dice show nothing that scores
const MOCK_WORDS = ["", "ONE", "TWO", "THREE", "FOUR", "FIVE"];
const MOCK_METER_MAX = 600;
const MOCK_BOT_NAMES = ["PIP", "BOLT", "MOSS"];
const MOCK_BOT_TURN_S = 1.5, MOCK_ENEMY_TURN_S = 1.2, MOCK_BOT_TAP_S = 2.5, MOCK_BOT_VOTE_S = 1.2, MOCK_VOTE_CLOSE_S = 0.8;
const MOCK_DIFFICULTY = [
  { name: "EASY", blurb: "EXPERIENCE THE STORY", color: "#5ad05a", hurt: 0.5 },
  { name: "HARD", blurb: "EVERY ROLL COUNTS", color: "#ffd84a", hurt: 1 },
  { name: "INSANE", blurb: "YOU WILL DIE", color: "#ff6050", hurt: 1.6 },
];
// The game's shop (Data/Item_*.asset: displayName, blurb, cardColor), and LEAVE.
const MOCK_SHOP = [
  { name: "HEALTH POTION", blurb: "FULL HEALTH NOW", color: "#e8405a" },
  { name: "POISON", blurb: "+12 PER HIT ALL RUN", color: "#5adc5a" },
  { name: "LUCKY DIE", blurb: "ONE LUCKY STRIKE", color: "#ffd84a" },
  { name: "LEAVE", blurb: "GO ON WITHOUT ONE", color: "#8a8698" },
];

class MockHost {
  constructor() {
    this.emit = () => {};
    this.heroes = [
      // The game's own heroes, as the real host sends them (GameContent: displayName, cardColor, schemes, big moves).
      { name: "SIR ROLLAND", color: "#D83A3A", looks: ["ROYAL", "PALADIN", "VERDANT", "OBSIDIAN"], moves: ["SWORD QUAKE", "BOOMERANG SHIELD", "THE GREAT HELM"] },
      { name: "MAXIMA", color: "#6C5AD0", looks: ["EMBER", "FROST", "MOSS", "ASH"], moves: ["ICE STORM", "LIGHTNING STORM", "SPECTRAL MAGES"] },
      { name: "QUIVER", color: "#48B048", looks: ["FOREST", "DUSK", "DESERT", "RAVEN"], moves: ["GIANT ARROW", "A HUNDRED BOWS", "BOW STORM"] },
    ];
    this.me = { name: "", hero: -1, look: 0, ready: false, joined: false };
    this.bots = [{ id: 10, name: "PIP", hero: 1, look: 2 }];
    this.nextBotId = 11;
    this.captain = true;      // C flips it: then the first bot is the captain
    this.paused = false;
    this.phase = "lobby";
    this.waitTap = false;     // the TV waits for the captain's click
    this.botTapIn = MOCK_BOT_TAP_S;
    this.banner = "";
    this.result = "";
    this.vote = null;         // {kind, title, options, picks: Map seat id -> option, botsIn, closeIn}
    this.hurt = 1;            // the difficulty: how hard the enemies hit
    this.poisoned = false;
    this.fightNo = 0;
    this.roll = 0;
    this.eventId = 0;
    this.event = "";
    this.enemies = [];
    this.pinned = [false, false, false, false, false];
    this.turnIdx = 0;         // 0 you, 1..n the bots, n+1 the enemies
    this.turnId = 0;
    this.turnOver = false;    // you banked or busted: the turn passes after a beat
    this.locked = false;      // an ULTIMATE has the TV
    this.ending = false;      // the last enemy fell: the fight ends after a beat
    this.pending = null;      // {t, fn}: the fight's next beat
    this.busy = "";
    this.resetHand();
    setInterval(() => this.tick(0.2), 200);
  }

  receive(m) {
    const me = this.me;
    switch (m.t) {
      case "hello":
        this.emit({ t: "hello", known: me.joined, name: me.name, hero: me.hero, look: me.look, heroes: this.heroes });
        if (me.joined) { this.sendState(); this.sendHand(); }
        return;
      case "profile": me.name = String(m.name || "").toUpperCase().slice(0, 12) || "HERO"; me.joined = true; break;
      case "hero":
        if (m.v === -1) me.hero = -1;
        else if (m.v >= 0 && m.v < 3 && !this.botHas(m.v)) { me.hero = m.v; me.ready = false; }
        break;
      case "look": me.look = Math.max(0, Math.min(3, m.v | 0)); break;
      case "ready": me.ready = !!m.on; break;
      case "cap": if (this.captain) this.command(m); break;
      case "tap": if (this.waitTap && this.captain) this.advance(); break; // only the captain's tap counts
      case "vote": this.castVote(1, m.v); break;
      case "leave": me.joined = false; me.hero = -1; me.ready = false; return;
      case "toggle": if (this.pickable(m.v)) this.sel[m.v] = !this.sel[m.v]; this.sendHand(); return;
      case "roll": this.doRoll(); this.sendHand(); return;
      case "bank": this.bank(); this.sendHand(); return;
      case "target": if (this.enemies[m.v] && this.enemies[m.v].hp > 0) this.target = m.v; this.sendHand(); return;
      case "item": this.useItem(); this.sendHand(); return;
      default: return;
    }
    this.sendState();
  }

  canStart() { return this.me.hero >= 0 && this.bots.every(b => b.hero >= 0); }
  botHas(hero) { return this.bots.some(b => b.hero === hero); }
  freeHero() { return [0, 1, 2].find(h => h !== this.me.hero && !this.botHas(h)); }
  canAddBot() { return this.phase === "lobby" && this.bots.length < 2 && this.freeHero() !== undefined; }
  canRemoveBot() { return this.phase === "lobby" && this.bots.length > 0; }
  captainName() { return this.captain ? this.me.name : this.bots.length ? this.bots[0].name : ""; }
  later(seconds, fn) { this.pending = { t: seconds, fn }; }

  command(m) {
    const running = this.phase === "run" || this.phase === "fight";
    switch (m.cmd) {
      case "start": if (this.phase === "lobby" && this.canStart()) this.startRun(); break;
      case "addBot":
        if (!this.canAddBot()) break;
        this.bots.push({ id: this.nextBotId++, name: MOCK_BOT_NAMES.find(n => !this.bots.some(b => b.name === n)) || "BOT",
          hero: this.freeHero(), look: Math.floor(Math.random() * 4) });
        break;
      case "removeBot": if (this.canRemoveBot()) this.bots.pop(); break;
      case "kick": if (this.phase === "lobby") this.bots = this.bots.filter(b => b.id !== m.v); break;
      case "pause": if (running) this.paused = true; break;
      case "resume": this.paused = false; break;
      default: break;
    }
  }

  sendState() {
    const me = this.me;
    if (!me.joined) return;
    const waiting = this.waitTap && !this.paused;
    this.emit({
      t: "state", phase: this.phase, you: 1, name: me.name, hero: me.hero, look: me.look, ready: me.ready, captain: this.captain,
      taken: [0, 1, 2].map(i => this.botHas(i)),
      roster: [
        { id: 1, name: me.name, hero: me.hero, look: me.look, here: true, ready: me.ready, captain: this.captain, bot: false },
        ...this.bots.map((b, i) => ({ id: b.id, name: b.name, hero: b.hero, look: b.look, here: true, ready: true,
          captain: !this.captain && i === 0, bot: true })),
      ],
      canStart: this.captain && this.phase === "lobby" && this.canStart(),
      canAddBot: this.captain && this.canAddBot(), canRemoveBot: this.captain && this.canRemoveBot(),
      paused: this.paused,
      waitTap: waiting && this.captain,             // only ever true for the captain
      waitWho: waiting ? this.captainName() : "",
      vote: this.voteState(),
      banner: this.banner, result: this.result,
    });
  }

  startRun() {
    this.phase = "run";
    this.banner = "THE DARK FOREST";
    this.result = "";
    this.fightNo = 0;
    this.pool = this.poolMax = 120;
    this.items = 1;
    this.meter = 0;
    this.hurt = 1;
    this.poisoned = false;
    this.openVote("difficulty");
  }

  waitForTap() { this.waitTap = true; this.botTapIn = MOCK_BOT_TAP_S; }

  advance() {
    if (this.paused || !this.waitTap) return;
    if (this.phase === "run") this.startFight();
    else if (this.phase === "ended") { this.phase = "lobby"; this.waitTap = false; this.banner = ""; this.paused = false; }
  }

  // ---- Votes: the difficulty after START, a shop after each won fight but the last ----

  voters() { return 1 + this.bots.length; }

  openVote(kind) {
    const shop = kind === "shop";
    this.vote = {
      kind, title: shop ? "THE SHOP: TAKE ONE" : "CHOOSE THE DIFFICULTY",
      // The poison is bought once: in a later shop it can't be picked.
      options: (shop ? MOCK_SHOP : MOCK_DIFFICULTY).map(o => ({ ...o, off: shop && o.name === "POISON" && this.poisoned })),
      picks: new Map(), botsIn: MOCK_BOT_VOTE_S + Math.random(), closeIn: -1,
    };
    this.waitTap = false;
  }

  voteState() {
    const v = this.vote;
    if (!v) return null;
    const counts = v.options.map(() => 0);
    for (const pick of v.picks.values()) counts[pick]++;
    return {
      kind: v.kind, title: v.title,
      options: v.options.map((o, i) => ({ name: o.name, blurb: o.blurb, color: o.color, votes: counts[i], off: !!o.off })),
      mine: v.picks.has(1) ? v.picks.get(1) : -1, voted: v.picks.size, voters: this.voters(),
    };
  }

  castVote(id, i) {
    const v = this.vote;
    if (!v || this.paused || !v.options[i] || v.options[i].off) return;
    v.picks.set(id, i);
    this.checkVoteDone();
  }

  // Everyone has voted: close after a beat, so the last count shows (a late change of mind still counts).
  checkVoteDone() {
    const v = this.vote;
    if (v && v.closeIn < 0 && v.picks.size >= this.voters()) v.closeIn = MOCK_VOTE_CLOSE_S;
  }

  tickVote(dt) {
    const v = this.vote;
    if (v.botsIn > 0) {
      v.botsIn -= dt;
      if (v.botsIn <= 0) {
        const open = v.options.map((o, i) => i).filter(i => !v.options[i].off);
        this.bots.forEach(b => { if (!v.picks.has(b.id)) v.picks.set(b.id, open[Math.floor(Math.random() * open.length)]); });
        this.checkVoteDone();
      }
    }
    if (v.closeIn > 0) { v.closeIn -= dt; if (v.closeIn <= 0) this.resolveVote(); }
  }

  resolveVote() {
    const v = this.vote;
    const counts = v.options.map(() => 0);
    for (const pick of v.picks.values()) counts[pick]++;
    const top = Math.max(...counts);
    const best = counts.map((n, i) => i).filter(i => counts[i] === top); // a tie is random
    const won = v.options[best[Math.floor(Math.random() * best.length)]];
    this.vote = null;
    if (v.kind === "difficulty") {
      this.hurt = won.hurt || 1;
      this.banner = `${won.name}: THE DARK FOREST`;
    } else {
      if (won.name === "HEALTH POTION") this.pool = this.poolMax;
      if (won.name === "POISON") this.poisoned = true;
      if (won.name === "LUCKY DIE") this.items++;
      this.banner = `${won.name === "LEAVE" ? "NOTHING TAKEN" : `TOOK ${won.name}`}. NEXT: FIGHT ${this.fightNo + 1}`;
    }
    this.waitForTap();
  }

  // ---- Fights: turn-based ----

  startFight() {
    this.fightNo++;
    const sets = [
      [["SLIME", 30], ["DICE RAT", 24]],
      [["SKELETON", 40], ["SLIME", 30], ["DICE RAT", 24]],
      [["BARON 4 SWORDS", 160, true]],
    ];
    this.enemies = sets[Math.min(this.fightNo, 3) - 1].map(([name, max, big]) => ({ name, hp: max, max, big: !!big }));
    this.target = 0;
    this.phase = "fight";
    this.waitTap = false;
    this.banner = `FIGHT ${this.fightNo} OF 3`;
    this.pinned = [false, false, false, false, this.fightNo === 2]; // fight 2 shows a stabbed die
    this.busy = "";
    this.locked = this.ending = false;
    this.pending = null;
    this.turnIdx = 0;
    this.startTurn(0, false); // the state saying "fight" goes out first (receive / tick), then this hand
  }

  myTurn() {
    return this.phase === "fight" && this.turnIdx === 0 && !this.turnOver && !this.locked && !this.ending && !this.paused;
  }

  startTurn(idx, send = true) {
    if (this.phase !== "fight" || this.ending) return;
    this.turnIdx = idx;
    this.turnOver = false;
    this.resetHand();
    this.turnId++;
    const bot = this.bots[idx - 1];
    if (idx === 0) { this.busy = ""; this.setEvent("turn"); }
    else if (bot) { this.busy = `${bot.name} IS ROLLING...`; this.later(MOCK_BOT_TURN_S, () => this.botPlays(bot)); }
    else { this.busy = "THE ENEMIES ATTACK!"; this.later(MOCK_ENEMY_TURN_S, () => this.enemiesAct()); }
    if (send) this.sendHand();
  }

  nextTurn() {
    const idx = this.turnIdx + 1;
    this.startTurn(idx > this.bots.length + 1 ? 0 : idx);
  }

  /** After an attack: the fight ends if that was the last enemy, else the turn passes after a beat. */
  afterAttack(delay) {
    if (!this.checkWin()) this.later(delay, () => this.nextTurn());
  }

  aimed() {
    const e = this.enemies[this.target];
    return e && e.hp > 0 ? e : this.enemies.find(x => x.hp > 0);
  }

  hit(e, amount) {
    if (e && e.hp > 0) e.hp = Math.max(0, e.hp - amount - (this.poisoned ? 3 : 0));
  }

  botPlays(bot) {
    const r = Math.random();
    if (r < 0.2) { this.busy = `${bot.name}: NO DICE!`; this.later(0.9, () => this.nextTurn()); return; }
    if (r < 0.35) {
      this.busy = `ULTIMATE: ${bot.name}'S ${this.heroes[bot.hero].moves[1]}!`;
      this.locked = true;
      this.later(1.4, () => {
        this.locked = false;
        this.enemies.forEach(e => this.hit(e, 10));
        this.afterAttack(0.5);
      });
      return;
    }
    const e = this.aimed();
    const amount = 4 + Math.floor(Math.random() * 8);
    this.hit(e, amount);
    this.busy = `${bot.name} HITS ${e ? e.name : "NOTHING"} FOR ${amount}`;
    this.afterAttack(0.9);
  }

  enemiesAct() {
    let hurt = 0;
    for (const e of this.enemies) if (e.hp > 0) hurt += Math.round((e.big ? 14 : 6) * this.hurt);
    this.pool = Math.max(0, this.pool - hurt);
    this.busy = `THE PARTY TAKES ${hurt}!`;
    this.setEvent("hit");
    this.emit({ t: "buzz", p: [40, 30, 45] });
    if (this.pool <= 0) {
      this.phase = "ended";
      this.result = "lost";
      this.banner = "";
      this.waitForTap();
      this.sendState();
      return;
    }
    this.later(0.7, () => this.nextTurn());
  }

  resetHand() {
    this.faces = [1, 2, 3, 4, 5].map(() => 1 + Math.floor(Math.random() * 6));
    this.kept = [false, false, false, false, false];
    this.sel = [false, false, false, false, false];
    this.rolled = [false, false, false, false, false];
    this.handPhase = "ready";
    this.banked = 0;
    this.hot = false;
    this.advanced = false;
    this.lucky = false;
  }

  free(i) { return !this.kept[i] && !this.pinned[i]; }
  freeIndices() { return [0, 1, 2, 3, 4].filter(i => this.free(i)); }
  setEvent(name) { this.event = name; this.eventId++; }

  scoreOf(values) {
    const counts = [0, 0, 0, 0, 0, 0, 0];
    values.forEach(v => counts[v]++);
    let points = 0, valid = values.length > 0, tier = 0;
    const parts = [];
    for (let v = 1; v <= 6; v++) {
      const n = counts[v];
      if (!n) continue;
      if (n >= 3) { points += (v === 1 ? 1000 : v * 100) * 2 ** (n - 3); tier = Math.max(tier, n >= 4 ? 2 : 1); }
      else if (v === 1) points += 100 * n;
      else if (v === 5) points += 50 * n;
      else valid = false;
      parts.push(`${MOCK_WORDS[n]} ${v}${n > 1 ? "S" : ""}`);
    }
    return { points: valid ? points : 0, valid, combo: parts.join(" + "), tier: valid ? tier : 0 };
  }

  selected() { return [0, 1, 2, 3, 4].filter(i => this.sel[i]); }
  selScore() { return this.scoreOf(this.selected().map(i => this.faces[i])); }

  pickable(i) {
    if (!this.myTurn() || this.handPhase !== "choosing" || !(i >= 0 && i < 5) || !this.free(i)) return false;
    const face = this.faces[i];
    return face === 1 || face === 5 || this.freeIndices().filter(j => this.faces[j] === face).length >= 3;
  }

  isHuge(s) { return this.hot || this.advanced || s.tier >= 2 || this.meter >= MOCK_METER_MAX; }

  doRoll() {
    if (!this.myTurn()) return;
    if (this.handPhase === "choosing") {
      const s = this.selScore();
      if (!s.valid) return;
      if (s.tier >= 2) this.advanced = true;
      this.banked += s.points;
      this.selected().forEach(i => { this.kept[i] = true; });
      if (this.freeIndices().length === 0) { this.hot = true; this.kept.fill(false); this.setEvent("hot"); }
    } else {
      const lucky = this.lucky;
      this.resetHand();
      this.lucky = lucky;
    }
    this.sel.fill(false);
    const luckyFaces = [1, 1, 1, 5, 5];
    let k = 0;
    for (let i = 0; i < 5; i++) {
      this.rolled[i] = this.free(i);
      if (this.rolled[i]) this.faces[i] = this.lucky ? luckyFaces[k++] : 1 + Math.floor(Math.random() * 6);
    }
    this.lucky = false;
    this.roll++;
    const values = this.freeIndices().map(i => this.faces[i]);
    const counts = [0, 0, 0, 0, 0, 0, 0];
    values.forEach(v => counts[v]++);
    const scores = counts[1] > 0 || counts[5] > 0 || counts.some(n => n >= 3);
    if (scores) this.handPhase = "choosing";
    else {
      // NO DICE: the hand is lost and so is the turn. The dead dice show for a beat, then the next player.
      this.handPhase = "farkled";
      this.banked = 0;
      this.hot = false;
      this.setEvent("farkle");
      this.turnOver = true;
      this.later(1.4, () => this.nextTurn());
    }
  }

  bank() {
    if (!this.myTurn() || this.handPhase !== "choosing") return;
    const s = this.selScore();
    if (!s.valid) return;
    if (this.enemies.every(e => e.hp <= 0)) { this.setEvent("toolate"); return; }
    const total = this.banked + s.points;
    this.turnOver = true;
    if (this.isHuge(s)) {
      this.setEvent("huge");
      this.meter = 0;
      this.busy = `ULTIMATE: ${this.heroes[this.me.hero].moves[0]}!`;
      this.locked = true;
      const blast = 20 + Math.round(total / 25);
      this.later(1.6, () => {
        this.locked = false;
        this.busy = "";
        this.enemies.forEach(e => this.hit(e, blast));
        this.afterAttack(0.4);
      });
    } else {
      this.hit(this.aimed(), Math.round(total / 20));
      this.meter = Math.min(MOCK_METER_MAX, this.meter + Math.round(total / 2));
      this.afterAttack(0.7);
    }
    this.resetHand();
  }

  useItem() {
    if (!this.myTurn() || this.items <= 0) return;
    this.items--;
    this.resetHand();
    this.handPhase = "lucky";
    // As in the game: the Lucky Strike fires by itself a moment later.
    this.turnOver = true;
    this.later(0.6, () => {
      this.setEvent("huge");
      this.busy = "LUCKY STRIKE!";
      this.locked = true;
      this.later(1.6, () => {
        this.locked = false;
        this.busy = "";
        this.enemies.forEach(e => this.hit(e, 40));
        this.resetHand();
        this.afterAttack(0.4);
      });
    });
  }

  /** Retargets off a dead enemy. True once the last one is down: the fight ends after a beat. */
  checkWin() {
    const aimed = this.enemies[this.target];
    if (!aimed || aimed.hp <= 0) { const next = this.enemies.findIndex(e => e.hp > 0); if (next >= 0) this.target = next; }
    if (this.ending || !this.enemies.length || this.enemies.some(e => e.hp > 0)) return this.ending;
    this.ending = true;
    this.busy = "VICTORY!";
    this.later(1.2, () => this.finishFight());
    return true;
  }

  finishFight() {
    this.ending = false;
    if (this.fightNo < 3) {
      this.phase = "run";
      this.banner = `VICTORY! NEXT: FIGHT ${this.fightNo + 1}`;
      this.openVote("shop");
    } else {
      this.phase = "ended";
      this.result = "won";
      this.banner = "";
      this.waitForTap();
    }
    this.sendState();
  }

  tick(dt) {
    if (this.paused) return; // paused: the TV and every timer stand still
    if (this.vote) { this.tickVote(dt); this.sendState(); return; }
    if (this.waitTap && !this.captain) { // the bot captain clicks through the TV's waits
      this.botTapIn -= dt;
      if (this.botTapIn <= 0) { this.advance(); this.sendState(); }
      return;
    }
    if (this.phase !== "fight") return;
    if (this.pending) {
      this.pending.t -= dt;
      if (this.pending.t <= 0) { const fn = this.pending.fn; this.pending = null; fn(); }
    }
    this.sendHand();
  }

  sendHand() {
    if (this.phase !== "fight" || !this.me.joined) return;
    const s = this.selScore();
    const any = this.selected().length > 0;
    const good = any && s.valid;
    const can = this.myTurn();
    const locked = this.locked || this.ending;
    const phase = locked ? "locked" : this.handPhase;
    const total = this.banked + (good ? s.points : 0);
    const inPlay = [0, 1, 2, 3, 4].filter(i => !this.pinned[i]).length;
    let odds = -1;
    if (can && phase === "ready") odds = MOCK_ODDS[inPlay];
    else if (can && phase === "lucky") odds = 0;
    else if (can && phase === "choosing" && good) {
      const left = this.freeIndices().length - this.selected().length;
      odds = MOCK_ODDS[left === 0 ? inPlay : left];
    }
    const mine = this.turnIdx === 0;
    const bot = this.bots[this.turnIdx - 1];
    this.emit({
      t: "hand",
      faces: [...this.faces], kept: [...this.kept], sel: [...this.sel], pick: [0, 1, 2, 3, 4].map(i => this.pickable(i)),
      pinned: [...this.pinned], phase,
      points: total, combo: any ? s.combo : "", tier: any ? s.tier : 0,
      canRoll: can && phase !== "farkled" && (phase !== "choosing" || good), canBank: can && phase === "choosing" && good, odds,
      huge: can && phase === "choosing" && good && this.isHuge(s), hugeName: this.heroes[Math.max(0, this.me.hero)].moves[0],
      attack: Math.round(total / 20),
      meter: this.meter, meterMax: MOCK_METER_MAX, pool: this.pool, poolMax: this.poolMax, target: this.target,
      enemies: this.enemies.map(e => ({ name: e.name, hp: e.hp, max: e.max, alive: e.hp > 0, big: e.big })),
      turn: mine, turnName: mine ? this.me.name : bot ? bot.name : "", turnHero: mine ? this.me.hero : bot ? bot.hero : -1,
      turnId: this.turnId,
      items: this.items, roll: this.roll, rolled: [...this.rolled], busy: this.busy, event: this.event, eventId: this.eventId,
    });
  }
}

if (mockOn) {
  document.addEventListener("keydown", event => {
    if (event.target instanceof HTMLInputElement) return;
    const key = event.key.toLowerCase();
    if (key === "d" && socket) socket.close();                     // the phone loses the link and reconnects
    if (key === "k" && mockHost) mockHost.emit({ t: "kicked" });   // the TV removes this phone
    if (key === "c" && mockHost) {                                 // captain or not (the first bot is the other one)
      mockHost.captain = !mockHost.captain;
      mockHost.botTapIn = MOCK_BOT_TAP_S;
      mockHost.sendState();
    }
    if (key === "p" && mockHost && (mockHost.phase === "run" || mockHost.phase === "fight")) {
      mockHost.paused = !mockHost.paused;                            // as the other captain
      mockHost.sendState();
    }
  });
}

// ---------- Start ----------

buildDice();
$("debug").hidden = !debugOn;
$("mockTag").hidden = !mockOn;
queueDebug();
connect();
