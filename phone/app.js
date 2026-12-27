"use strict";
// The phone controller. The game sends what to show and this draws it; what fingers do goes back. The messages are described in
// docs/PHONE_PROTOCOL.md. From the pages of Slap Soccer and Dice Dragons.

const INPUT = 1, PING = 2;
const UNITS_PER_PIXEL = 8, SEND_MS = 15, KEEPALIVE_MS = 100, PING_MS = 500;
const STALE_MS = 4000;          // no clock reply this long: the link is dead. iPhones keep a dead socket open after a sleep.
const REDIAL_MS = 1000, GIVE_UP_TRIES = 8, CONFIRM_MS = 3000;
const STICK_REACH = 56;         // CSS pixels from the middle to full tilt
const MIN_SPLIT_SIDE = 600;     // the short side a screen needs to seat two
const SCREENS = ["connecting", "join", "lobby", "play", "vote", "menu", "gone"];
const params = new URLSearchParams(location.search);

const stored = key => { try { return localStorage.getItem(key); } catch { return null; } };
const store = (key, value) => { try { localStorage.setItem(key, value); } catch { /* a private tab: it lasts this visit */ } };

function newToken() {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  return Array.from(bytes, b => b.toString(16).padStart(2, "0")).join("");
}

// Nothing the browser does with a long press, a pinch or a double tap is wanted here.
for (const type of ["contextmenu", "gesturestart", "dblclick"]) document.addEventListener(type, e => e.preventDefault());

// Two seats are in one document, not an iframe each: a browser ties a whole multi-touch gesture to the document its first finger
// landed in, so a second player in an iframe would get nothing while the first is holding on.
function startSeat(number) {
  const root = document.createElement("div");
  root.className = "seat";
  root.appendChild(document.getElementById("seat").content.cloneNode(true));
  document.getElementById("seats").appendChild(root);
  const el = id => root.querySelector("#" + id);
  const key = name => "coop." + name + (number > 1 ? "." + number : "");

  let token = stored(key("token"));
  if (!token) store(key("token"), token = newToken()); // the same token after a reload or a sleep is the same player
  let name = stored(key("name")) || "";
  let socket = null, tries = 0, over = false;
  let config = null, joined = false, state = null, menuOpen = false, renaming = false;
  let openedAt = 0, pongAt = 0;

  const say = message => { if (socket && socket.readyState === 1) socket.send(JSON.stringify(message)); };
  const captainSays = (cmd, extra) => say({ t: "cap", cmd, ...extra });

  function show(screen) {
    for (const id of SCREENS) el(id).hidden = id !== screen;
    if (screen !== "play") letGo();
  }

  // ---------- The link ----------

  function connect() {
    if (over) return;
    const mine = socket = new WebSocket((location.protocol === "https:" ? "wss://" : "ws://") + location.host + "/ws" + location.search);
    mine.binaryType = "arraybuffer";
    openedAt = performance.now();
    let done = false;
    mine.onopen = () => { tries = 0; openedAt = performance.now(); say({ t: "hello", token }); };
    mine.onmessage = e => {
      if (mine !== socket) return;
      if (typeof e.data !== "string") { pongAt = performance.now(); return; }
      hear(JSON.parse(e.data));
    };
    mine.onclose = mine.redial = () => {
      if (done) return;
      done = true;
      if (mine !== socket || over) return;
      state = null;
      tries++;
      el("connectingText").textContent = tries > GIVE_UP_TRIES ? "Can't reach the game. Is it still running? Scan the code on the screen again." : "Connecting...";
      show("connecting");
      setTimeout(connect, REDIAL_MS);
    };
  }

  function checkLink(now) {
    if (over || !socket || now - Math.max(pongAt, openedAt) < STALE_MS) return;
    const dead = socket;
    openedAt = now;
    dead.close();
    dead.redial(); // a dead socket can take a minute to say it's closed
  }

  function hear(m) {
    switch (m.t) {
      case "hello": onHello(m); break;
      case "state": state = m; draw(); break;
      case "buzz": if (navigator.vibrate) try { navigator.vibrate(m.p); } catch { /* not allowed before a tap */ } break;
      case "refused": joined = false; askName(m.why); break;
      case "left": joined = false; state = null; menuOpen = false; askName(); break;
      case "kicked": bye("You were removed from the game.", true); break;
      case "closed":
        if (m.again) { joined = false; state = null; } // the game's still there: keep dialling
        else { over = true; bye("The game has closed. Thanks for playing!", false); }
        break;
    }
  }

  function onHello(m) {
    config = m;
    joined = m.known;
    document.title = m.title;
    root.querySelectorAll(".title").forEach(t => { t.textContent = m.title; });
    el("nameInput").maxLength = m.maxName;
    const play = el("play");
    play.className = "screen layout-" + m.layout + (m.buttons.length ? "" : " no-buttons");
    buildButtons(m.buttons);
    buildEmotes(m.emotes);
    buildCharacters(m.characters);
    if (!joined) askName(); // someone it knows hears where things stand next
  }

  function bye(text, canRejoin) {
    joined = false;
    state = null;
    el("goneText").textContent = text;
    el("rejoin").hidden = !canRejoin;
    show("gone");
  }

  // ---------- Joining ----------

  function askName(problem) {
    el("nameInput").value = name;
    el("joinError").textContent = problem || "";
    el("joinError").hidden = !problem;
    el("joinButton").textContent = joined ? "OK" : "JOIN";
    show("join");
  }

  el("join").addEventListener("submit", e => {
    e.preventDefault();
    name = el("nameInput").value.trim();
    if (!name) { el("nameInput").focus(); return; }
    el("nameInput").blur();
    store(key("name"), name);
    renaming = false;
    joined = true;
    say({ t: "join", name });
    draw();
  });
  el("rejoin").addEventListener("click", () => askName());
  el("me").addEventListener("click", () => { renaming = true; askName(); });

  // ---------- What the game says ----------

  function draw() {
    if (!state || !joined) return;
    root.style.setProperty("--me", state.color);
    if (state.phase !== "playing") menuOpen = false;
    if (renaming) return;
    if (state.vote) { drawVote(); show("vote"); }
    else if (menuOpen || state.paused) { drawMenu(); show("menu"); }
    else if (state.phase === "playing" && state.playing) { drawPlay(); show("play"); }
    else { drawLobby(); show("lobby"); }
  }

  /**
   * Make a holder's children match a list without rebuilding what's already there: a button replaced under a finger loses its
   * tap, and the game's state arrives ten times a second.
   */
  function fill(holder, items, tag, update) {
    while (holder.children.length > items.length) holder.lastElementChild.remove();
    items.forEach((item, i) => {
      let node = holder.children[i];
      if (!node) { node = document.createElement(tag); holder.appendChild(node); }
      node.item = item;
      update(node, item, i);
    });
  }
  const text = (node, value) => { if (node.textContent !== value) node.textContent = value; };

  function drawLobby() {
    const s = state;
    text(el("me"), s.name);
    const waiting = s.phase === "playing";
    text(el("lobbyText"), s.phase === "ended" ? s.result : waiting ? "THE GAME IS ON. PRESS READY TO JOIN IN." : "");
    el("lobbyText").hidden = !el("lobbyText").textContent;
    el("characters").hidden = !config.characters.length;
    Array.from(el("characters").children).forEach((b, i) => {
      b.classList.toggle("on", s.character === i);
      b.disabled = s.taken[i];
    });
    fill(el("roster"), s.roster, "li", (li, p) => {
      if (!li.firstChild) li.innerHTML = '<span class="dot"></span><span class="who"></span><span class="note"></span>';
      li.children[0].style.background = p.color;
      text(li.children[1], p.name + (p.captain ? " ★" : ""));
      text(li.children[2], !p.here ? "AWAY" : p.bot ? "BOT" : p.ready ? "READY" : "");
      li.classList.toggle("away", !p.here);
    });
    const ended = s.phase === "ended";
    el("ready").hidden = ended;
    text(el("ready"), s.ready ? "NOT READY" : "READY");
    el("ready").classList.toggle("go", !s.ready);
    el("start").hidden = !s.captain || !s.canStart || ended;
    el("captainLobby").hidden = !s.captain || ended;
    el("addBot").disabled = !s.canAddBot;
    el("removeBot").disabled = !s.canRemoveBot;
    el("toLobby").hidden = !ended || !s.captain;
    text(el("lobbyHint"), ended ? (s.captain ? "" : "WAITING FOR THE ★ TO GO ON") : waiting ? "" : s.canStart ? (s.captain ? "" : "WAITING FOR THE ★ TO START") : s.blocker);
  }

  function drawPlay() {
    const v = state.view;
    text(el("playName"), state.name);
    text(el("viewTitle"), v.title);
    text(el("viewLine"), v.text || state.banner);
    fill(el("stats"), v.stats, "span", (n, [label, value]) => {
      if (!n.firstChild) { n.append(document.createTextNode(""), document.createElement("b")); }
      n.firstChild.data = label + " ";
      text(n.lastChild, value);
    });
    el("play").classList.toggle("turn", v.yourTurn);
    fill(el("choices"), v.choices, "button", (b, c) => {
      text(b, c.label);
      b.className = c.style + (c.on ? " on" : "");
      b.disabled = c.off;
    });
  }

  el("choices").addEventListener("click", e => {
    const b = e.target.closest("button");
    if (b && !b.disabled) say({ t: "do", k: b.item.k, a: b.item.a, b: b.item.b });
  });

  function drawVote() {
    text(el("voteTitle"), state.vote.title);
    fill(el("voteOptions"), state.vote.options, "button", (b, o, i) => {
      if (!b.firstChild) { b.append(document.createElement("span"), document.createElement("span")); b.addEventListener("click", () => say({ t: "vote", v: i })); }
      text(b.firstChild, o.label);
      text(b.lastChild, o.votes ? String(o.votes) : "");
      b.classList.toggle("on", state.vote.mine === i);
    });
  }

  function drawMenu() {
    const s = state;
    text(el("menuTitle"), s.paused ? "PAUSED" : "MENU");
    root.querySelectorAll(".captain").forEach(c => { c.hidden = !s.captain; });
    el("pause").hidden = !s.captain || s.paused;
    text(el("resume"), s.paused ? "RESUME" : "BACK TO THE GAME");
    el("resume").hidden = s.paused && !s.captain && !menuOpen;
    fill(el("kickList"), s.captain ? s.roster.filter(p => p.id !== s.you) : [], "button", (b, p) => {
      if (!b.wired) { b.wired = true; twice(b, () => captainSays("kick", { v: b.item.id })); }
      if (!b.armed) text(b, "REMOVE " + p.name);
    });
  }

  /** Ask for a second tap before doing something that can't be undone. */
  function twice(button, run) {
    let label = "", timer = 0;
    const disarm = () => { clearTimeout(timer); button.armed = false; button.textContent = label; };
    button.addEventListener("click", () => {
      if (button.armed) { disarm(); run(); return; }
      label = button.textContent;
      button.armed = true;
      button.textContent = "SURE?";
      timer = setTimeout(disarm, CONFIRM_MS);
    });
  }

  el("ready").addEventListener("click", () => say({ t: "ready", on: !state.ready }));
  el("start").addEventListener("click", () => captainSays("start"));
  el("addBot").addEventListener("click", () => captainSays("addBot"));
  el("removeBot").addEventListener("click", () => captainSays("removeBot"));
  el("toLobby").addEventListener("click", () => captainSays("lobby"));
  el("colorDown").addEventListener("click", () => say({ t: "color", v: -1 }));
  el("colorUp").addEventListener("click", () => say({ t: "color", v: 1 }));
  el("menuButton").addEventListener("click", () => { menuOpen = true; draw(); });
  el("resume").addEventListener("click", () => { if (state.paused && state.captain) captainSays("resume"); menuOpen = false; draw(); });
  el("pause").addEventListener("click", () => captainSays("pause"));
  twice(el("endGame"), () => captainSays("lobby"));
  twice(el("menuLeave"), () => say({ t: "leave" }));
  twice(el("lobbyLeave"), () => say({ t: "leave" }));

  function buildCharacters(names) {
    fill(el("characters"), names, "button", (b, n, i) => {
      b.type = "button";
      b.textContent = n;
      b.onclick = () => say({ t: "character", v: i });
    });
  }

  function buildEmotes(names) {
    el("emoteButton").hidden = !names.length;
    fill(el("emotes"), names, "button", (b, n, i) => {
      b.textContent = n;
      b.onclick = () => { say({ t: "emote", v: i }); el("emotes").hidden = true; };
    });
  }
  el("emoteButton").addEventListener("click", () => { el("emotes").hidden = !el("emotes").hidden; });

  // ---------- Fingers ----------

  let held = 0, pressed = 0, dirty = false;
  const sticks = {};
  const buttonFingers = new Map(); // pointer id to { bit, node }

  function buildButtons(list) {
    const holder = el("buttons");
    holder.textContent = "";
    for (const b of list) {
      const node = document.createElement("button");
      node.type = "button";
      node.textContent = b.label;
      const bit = 1 << b.id;
      node.addEventListener("pointerdown", e => {
        e.preventDefault();
        node.setPointerCapture(e.pointerId);
        buttonFingers.set(e.pointerId, { bit, node });
        pressed |= bit; // a tap shorter than a send still arrives
        reckonHeld();
      });
      const up = e => { if (buttonFingers.delete(e.pointerId)) reckonHeld(); };
      node.addEventListener("pointerup", up);
      node.addEventListener("pointercancel", up);
      node.addEventListener("lostpointercapture", up);
      holder.appendChild(node);
    }
  }

  function reckonHeld() {
    held = 0;
    for (const f of buttonFingers.values()) held |= f.bit;
    for (const node of el("buttons").children) node.classList.toggle("held", [...buttonFingers.values()].some(f => f.node === node));
    dirty = true;
  }

  // A floating stick: its middle is wherever the thumb comes down, so nobody has to look for it.
  function stick(id) {
    const zone = el(id), ring = zone.querySelector(".stick"), knob = zone.querySelector(".knob");
    const s = sticks[id] = { x: 0, y: 0, finger: null, letGo() { s.finger = null; s.x = s.y = 0; ring.style.left = ring.style.top = ""; knob.style.transform = ""; dirty = true; } };
    let cx = 0, cy = 0;
    zone.addEventListener("pointerdown", e => {
      if (s.finger !== null) return;
      s.finger = e.pointerId;
      zone.setPointerCapture(e.pointerId);
      const box = zone.getBoundingClientRect();
      cx = e.clientX; cy = e.clientY;
      ring.style.left = cx - box.left + "px";
      ring.style.top = cy - box.top + "px";
    });
    zone.addEventListener("pointermove", e => {
      if (e.pointerId !== s.finger) return;
      let x = (e.clientX - cx) / STICK_REACH, y = (e.clientY - cy) / STICK_REACH;
      const length = Math.hypot(x, y);
      if (length > 1) { x /= length; y /= length; }
      knob.style.transform = `translate(${x * STICK_REACH}px, ${y * STICK_REACH}px)`;
      s.x = x; s.y = -y; // up is up
      dirty = true;
    });
    const up = e => { if (e.pointerId === s.finger) s.letGo(); };
    zone.addEventListener("pointerup", up);
    zone.addEventListener("pointercancel", up);
  }
  stick("left");
  stick("right");

  // The touchpad sends movement, not place. Strokes that turned round are sent one by one: added together, a quick left and right
  // would cancel out and the game would see nothing.
  const pad = el("touchpad"), strokes = [];
  let padFinger = null, lastX = 0, lastY = 0, movedX = 0, movedY = 0;
  pad.addEventListener("pointerdown", e => {
    if (padFinger !== null) return;
    padFinger = e.pointerId;
    pad.setPointerCapture(e.pointerId);
    pad.classList.add("held");
    lastX = e.clientX; lastY = e.clientY;
  });
  pad.addEventListener("pointermove", e => {
    if (e.pointerId !== padFinger) return;
    const dx = e.clientX - lastX, dy = e.clientY - lastY;
    lastX = e.clientX; lastY = e.clientY;
    if (dx && movedX && dx > 0 !== movedX > 0) {
      if (strokes.length < 32) strokes.push(movedX); else strokes[31] += movedX;
      movedX = 0;
    }
    movedX += dx;
    movedY += dy;
    dirty = true;
  });
  const padUp = e => { if (e.pointerId === padFinger) { padFinger = null; pad.classList.remove("held"); } };
  pad.addEventListener("pointerup", padUp);
  pad.addEventListener("pointercancel", padUp);
  el("play").addEventListener("touchmove", e => { if (!e.target.closest("#choices")) e.preventDefault(); }, { passive: false });

  function letGo() {
    if (!held && !dirty && sticks.left.finger === null && sticks.right.finger === null && padFinger === null) return;
    sticks.left.letGo();
    sticks.right.letGo();
    padFinger = null;
    pad.classList.remove("held");
    strokes.length = 0;
    movedX = movedY = 0;
    buttonFingers.clear();
    reckonHeld();
    pressed = 0;
  }

  const input = new DataView(new ArrayBuffer(15)), ping = new DataView(new ArrayBuffer(9));
  let seq = 0, sentAt = 0, pingedAt = 0;
  const clamp16 = v => Math.max(-32767, Math.min(32767, v));

  function sendInput(x, y) {
    seq = seq + 1 & 0xffff;
    input.setUint8(0, INPUT);
    input.setUint16(1, seq, true);
    input.setInt8(3, Math.round(sticks.left.x * 127));
    input.setInt8(4, Math.round(sticks.left.y * 127));
    input.setInt8(5, Math.round(sticks.right.x * 127));
    input.setInt8(6, Math.round(sticks.right.y * 127));
    input.setInt16(7, x, true);
    input.setInt16(9, y, true);
    input.setUint16(11, held, true);
    input.setUint16(13, pressed, true);
    socket.send(input.buffer);
    pressed = 0;
  }

  function send(now) {
    if (socket.bufferedAmount > 1024) return; // backed up: keep adding rather than queueing old news
    while (strokes.length) sendInput(clamp16(Math.round(strokes.shift() * UNITS_PER_PIXEL)), 0);
    const x = clamp16(Math.round(movedX * UNITS_PER_PIXEL)), y = clamp16(Math.round(-movedY * UNITS_PER_PIXEL));
    movedX -= x / UNITS_PER_PIXEL;
    movedY += y / UNITS_PER_PIXEL;
    sendInput(x, y);
    dirty = false;
    sentAt = now;
  }

  // Tied to frames on purpose: a page in the background stops sending, and the game lets go of the controls.
  function frame(now) {
    if (over) return;
    if (socket && socket.readyState === 1) {
      if (state && state.playing && (dirty && now - sentAt >= SEND_MS || now - sentAt >= KEEPALIVE_MS)) send(now);
      if (now - pingedAt >= PING_MS) {
        pingedAt = now;
        ping.setUint8(0, PING);
        ping.setFloat64(1, now, true);
        socket.send(ping.buffer);
      }
    }
    checkLink(now);
    requestAnimationFrame(frame);
  }

  root.querySelectorAll(".addSeat").forEach(b => b.addEventListener("click", addSecond));
  root.querySelectorAll(".closeSeat").forEach(b => { b.hidden = number === 1; b.addEventListener("click", removeSecond); });

  connect();
  requestAnimationFrame(frame);
  // Keep the screen on while playing, where the browser lets a plain http page do that (most don't: tell players to turn it off).
  if (navigator.wakeLock) navigator.wakeLock.request("screen").catch(() => {});

  return { close() { say({ t: "leave" }); over = true; socket.close(); root.remove(); } };
}

// ---------- Two players on one tablet ----------

const seats = [startSeat(1)];
const canSplit = () => params.has("split") || (navigator.maxTouchPoints > 1 && Math.min(innerWidth, innerHeight) >= MIN_SPLIT_SIDE);

function refreshSeats() {
  document.getElementById("seats").classList.toggle("split", seats.length > 1);
  document.querySelectorAll(".addSeat").forEach(b => { b.hidden = seats.length > 1 || !canSplit(); });
}
function addSecond() { if (seats.length === 1) { seats.push(startSeat(2)); store("coop.seats", "2"); refreshSeats(); } }
function removeSecond() { if (seats.length > 1) { seats.pop().close(); store("coop.seats", "1"); refreshSeats(); } }

addEventListener("resize", refreshSeats);
if (stored("coop.seats") === "2" && canSplit()) addSecond();
refreshSeats();
