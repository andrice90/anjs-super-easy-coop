"use strict";

const INPUT = 1, PING = 2;
const FINGER = 1, KICK = 2, TAP = 4;
const UNITS_PER_PIXEL = 8;
const SEND_MS = 15, KEEPALIVE_MS = 100, PING_MS = 500;
const TAP_MS = 180, TAP_TRAVEL = 12;
const GIVE_UP_AFTER_TRIES = 8;
const CONFIRM_MS = 3000;
const MIN_SPLIT_SIDE = 600; // CSS pixels on the screen's short side: half of it is still a phone-sized seat

const params = new URLSearchParams(location.search);
const debugOn = params.has("debug");
const SCREENS = ["connecting", "nameEntry", "customize", "lobby", "settings", "howto", "nameVote", "poll", "play", "choice", "spectate", "menu", "ended", "watch", "gone"];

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

// ---------- Button sounds ----------

// The game's own two clicks, a little higher or lower each time, as in SlapUI.PlayClick. The KICK button is silent: the TV has the game's sound.
const CLICK_VOLUME = 0.5, PITCH_SPREAD = 0.08;
const AudioContextClass = window.AudioContext || window.webkitAudioContext;
let audio = null;
const clips = {};

function loadClip(key, file) {
  fetch(file)
    .then(response => response.arrayBuffer())
    .then(data => new Promise((done, failed) => audio.decodeAudioData(data, done, failed)))
    .then(buffer => { clips[key] = buffer; })
    .catch(() => { /* no sound is better than no game */ });
}

function playClick(key) {
  if (!audio || !clips[key]) return;
  const source = audio.createBufferSource();
  source.buffer = clips[key];
  source.playbackRate.value = 1 + (Math.random() * 2 - 1) * PITCH_SPREAD;
  const gain = audio.createGain();
  gain.gain.value = CLICK_VOLUME;
  source.connect(gain).connect(audio.destination);
  source.start();
}

// Browsers only allow sound once someone has touched the page.
function unlockAudio() {
  if (!AudioContextClass) return;
  if (!audio) {
    audio = new AudioContextClass();
    loadClip("button", "ui_button.wav");
    loadClip("toggle", "ui_toggle.wav");
  }
  if (audio.state === "suspended") audio.resume();
}

// On the click, not the press: a press might turn out to be the start of a scroll, and then the browser sends no click.
document.addEventListener("pointerdown", unlockAudio, true);
document.addEventListener("click", event => {
  unlockAudio();
  const button = event.target.closest("button");
  if (!button || button.disabled || button.matches("#kick, .emote")) return;
  playClick(button.matches(".tile, .check, .checks button") ? "toggle" : "button");
}, true);

// ---------- A seat: one player's whole page, with its own socket, token and screens ----------

// Everything is in one document, not an iframe each: browsers tie a multi-touch sequence to the document its first finger landed in,
// so a second player in an iframe wouldn't get touches while the first has a finger down.
// Each seat is a copy of the same markup, so ids repeat between seats: always look them up through element().
function startSeat(number) {
  const root = document.createElement("div");
  root.className = "seat";
  root.dataset.tag = `P${number}`;
  root.appendChild(document.getElementById("seatScreens").content.cloneNode(true));
  document.getElementById("seats").appendChild(root);

  const element = id => root.querySelector(`#${id}`);
  const seatKey = key => number === 1 ? key : `${key}.${number}`;
  const pad = element("play");
  const kickButton = element("kick");
  const debugText = element("debug");
  let closed = false;

  // Coming back with the same token reclaims the same player after a reload or a lock screen.
  const token = stored(seatKey("slap.token"), () => Math.random().toString(36).slice(2) + Date.now().toString(36));

  let socket = null, failedTries = 0;
  let catalog = null, greeted = false, joined = false, finished = false;
  let editing = false, inSettings = false, inMenu = false;
  let state = null;
  let name = stored(seatKey("slap.name")) || "";
  let hat = parseInt(stored(seatKey("slap.hat")) || "0", 10) || 0;
  let face = parseInt(stored(seatKey("slap.face")) || "0", 10) || 0;

  function show(screen) {
    for (const id of SCREENS) element(id).hidden = id !== screen;
    debugText.hidden = !debugOn || screen !== "play";
    if (screen !== "play") releaseControls();
  }

  // ---------- Connection ----------

  function connect() {
    if (finished) return;
    socket = new WebSocket(`ws://${location.host}/ws`);
    socket.binaryType = "arraybuffer";
    socket.onopen = () => {
      failedTries = 0;
      greeted = false;
      sendJson({ t: "hello", token, debug: debugOn });
    };
    socket.onmessage = event => {
      if (typeof event.data === "string") onText(JSON.parse(event.data));
      else onPong(new DataView(event.data));
    };
    socket.onclose = () => {
      greeted = false;
      if (finished) return;
      failedTries++;
      element("connectingText").textContent = failedTries > GIVE_UP_AFTER_TRIES
        ? "Can't reach the game. Is it still running? Scan the code on the TV again."
        : "Connecting...";
      show("connecting");
      setTimeout(connect, 1000);
    };
  }

  function sendJson(message) {
    if (socket && socket.readyState === WebSocket.OPEN) socket.send(JSON.stringify(message));
  }

  function captainSays(cmd, extra) {
    sendJson({ t: "cap", cmd, ...extra });
  }

  function onText(message) {
    if (message.t === "hello") onHello(message);
    else if (message.t === "state") onState(message);
    else if (message.t === "dbg") onDebug(message);
    else if (message.t === "buzz") buzz(message.p);
    else if (message.t === "closed") finish("The game has closed. Thanks for playing!", false);
    else if (message.t === "kicked") finish("You were removed from the game.", true);
  }

  // The host's haptics (HAPTICS on the F7 HANDLE tab): a vibrate pattern in ms. Only while playing, and only where the
  // browser has it (Android Chrome and Firefox; Safari on iPhone has no vibrate for web pages).
  function buzz(pattern) {
    if (!Array.isArray(pattern) || element("play").hidden || typeof navigator.vibrate !== "function") return;
    try { navigator.vibrate(pattern); } catch (_) { /* blocked before the first tap, or not allowed */ }
  }

  function finish(text, canJoinAgain) {
    joined = false;
    state = null;
    finished = !canJoinAgain;
    element("goneText").textContent = text;
    element("rejoin").hidden = !canJoinAgain;
    show("gone");
  }

  element("rejoin").addEventListener("click", openNameEntry);

  function onHello(message) {
    greeted = true;
    catalog = message;
    joined = !!message.known;
    if (joined) {
      name = message.name;
      hat = message.hat;
      face = message.face;
    }
    buildCustomize();
    buildSettings();
    // A known phone hears where things stand with its next state message.
    if (!joined) openNameEntry();
  }

  // ---------- Name and look ----------

  function myTeam() {
    return state && state.team === 1 ? 1 : 0;
  }

  function openNameEntry() {
    editing = true;
    element("nameInput").value = name;
    refreshNameEntry();
    show("nameEntry");
  }

  function refreshNameEntry() {
    element("nameNext").disabled = element("nameInput").value.trim().length === 0;
  }

  element("nameInput").addEventListener("input", refreshNameEntry);

  element("nameEntry").addEventListener("submit", event => {
    event.preventDefault();
    const typed = element("nameInput").value.trim();
    if (!typed) return;
    name = typed;
    element("nameInput").blur();
    openCustomize();
  });

  // Every look image shares one framing, so an item in the middle sits exactly where it's worn, and its neighbors to either
  // side line up with it. Each row turns around its own height in that frame.
  const SLOTS = [-2, -1, 0, 1, 2];
  const SPACING = 0.39, SIDE_SHRINK = 0.3, SIDE_FADE = 0.2, SNAP_RATE = 14;
  const HAT_ROW_Y = 38, FACE_ROW_Y = 62, ROW_DRIFT = 5, ROW_SPLIT = 50; // percent of the frame's height
  const TAP_TRAVEL_PX = 10, STEP_DRAG_SHARE = 0.2, TAP_SIDE_SHARE = 0.34;
  const VELOCITY_SMOOTHING = 0.4, FLICK_REST_MS = 80, FLICK_CARRY_SECONDS = 0.22, FLICK_MAX_ITEMS = 6;

  class Carousel {
    constructor(holder, names, prefix, rowY, drift, onChange) {
      this.names = names;
      this.onChange = onChange;
      this.position = this.target = 0;
      holder.textContent = "";
      holder.style.setProperty("--row-y", `${rowY}%`);
      this.drift = drift;
      this.prefix = prefix;
      this.slots = SLOTS.map(offset => {
        const slot = document.createElement("div");
        slot.className = "slot";
        const image = new Image();
        image.alt = "";
        image.draggable = false;
        const none = document.createElement("span");
        none.className = "none";
        none.textContent = "NONE";
        slot.append(image, none);
        holder.appendChild(slot);
        return { offset, slot, image, none, shown: -1 };
      });
      // Fetched up front: a swipe shouldn't wait for a picture.
      for (let id = 1; id < names.length; id++) new Image().src = `looks/${prefix}_${id}.png`;
    }

    get selected() {
      return this.wrap(this.target);
    }

    wrap(index) {
      return ((index % this.names.length) + this.names.length) % this.names.length;
    }

    select(id) {
      this.position = this.target = id;
      this.draw();
    }

    /** Move to a target (which can run past the ends: it wraps around), with the click when the choice changes. */
    settle(target) {
      const before = this.selected;
      this.target = target;
      if (this.selected !== before) {
        playClick("toggle");
        this.onChange();
      }
      animateCarousels();
    }

    /** One frame of easing. True while it still has somewhere to go. */
    step(seconds) {
      if (this.dragging) return false; // the finger has it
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
      const frameWidth = element("stageFrame").offsetWidth;
      const nearest = Math.round(this.position);
      for (const entry of this.slots) {
        const base = nearest + entry.offset;
        const away = base - this.position;
        const distance = Math.abs(away);
        const id = this.wrap(base);
        if (entry.shown !== id) {
          entry.shown = id;
          if (id > 0) entry.image.src = `looks/${this.prefix}_${id}.png`;
          entry.image.hidden = id === 0;
        }
        const side = Math.min(distance, 1);
        const scale = 1 - SIDE_SHRINK * side;
        entry.slot.style.transform = `translate(${away * SPACING * frameWidth}px, ${this.drift * side}%) scale(${scale})`;
        entry.slot.style.opacity = distance <= 1 ? 1 - SIDE_FADE * distance : Math.max(0, (2 - distance) * (1 - SIDE_FADE));
        entry.none.hidden = id !== 0 || distance < 0.35;
      }
    }
  }

  let hatCarousel = null, faceCarousel = null, carouselFrame = 0, carouselAt = 0;

  function animateCarousels() {
    if (carouselFrame) return;
    carouselAt = performance.now();
    const run = now => {
      const seconds = Math.min(0.05, (now - carouselAt) / 1000);
      carouselAt = now;
      const hatMoving = hatCarousel.step(seconds), faceMoving = faceCarousel.step(seconds);
      carouselFrame = hatMoving || faceMoving ? requestAnimationFrame(run) : 0;
    };
    carouselFrame = requestAnimationFrame(run);
  }

  function buildCustomize() {
    hatCarousel = new Carousel(element("hatRow"), catalog.hats, "hat", HAT_ROW_Y, -ROW_DRIFT, refreshCustomize);
    faceCarousel = new Carousel(element("faceRow"), catalog.faces, "face", FACE_ROW_Y, ROW_DRIFT, refreshCustomize);
    hat = Math.min(hat, catalog.hats.length - 1);
    face = Math.min(face, catalog.faces.length - 1);
  }

  function refreshCustomize() {
    element("hatLabel").textContent = catalog.hats[hatCarousel.selected];
    element("faceLabel").textContent = catalog.faces[faceCarousel.selected];
  }

  function openCustomize() {
    editing = true;
    show("customize"); // first: the carousels measure the frame
    element("stageBody").src = `looks/body_${myTeam()}.png`; // your team's color, and you may have switched
    hatCarousel.select(hat);
    faceCarousel.select(face);
    refreshCustomize();
    element("joinGame").textContent = joined ? "DONE" : "JOIN GAME";
  }

  // A swipe across the top half turns the hats, across the bottom half the faces. A tap on either side steps that way.
  let drag = null;

  element("stage").addEventListener("pointerdown", event => {
    if (drag) return;
    const frame = element("stageFrame").getBoundingClientRect();
    const heightShare = (event.clientY - frame.top) / frame.height * 100;
    const carousel = heightShare < ROW_SPLIT ? hatCarousel : faceCarousel;
    // Takes hold wherever the row is, even mid-glide, so quick swipes add up instead of cutting each other off.
    drag = { id: event.pointerId, carousel, startX: event.clientX, startPosition: carousel.position, startTarget: carousel.target, travel: 0, width: frame.width, lastX: event.clientX, lastAt: event.timeStamp, velocity: 0 };
    carousel.dragging = true;
    element("stage").setPointerCapture(event.pointerId);
  });

  element("stage").addEventListener("pointermove", event => {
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
    drag.carousel.position = drag.startPosition - dx / (drag.width * SPACING);
    drag.carousel.draw();
  });

  function endDrag(event) {
    if (!drag || event.pointerId !== drag.id) return;
    const { carousel, startPosition, startTarget, startX, travel, width } = drag;
    // A finger resting before it lifts isn't a flick.
    const velocity = event.timeStamp - drag.lastAt > FLICK_REST_MS ? 0 : drag.velocity;
    drag = null;
    carousel.dragging = false;
    let target;
    if (travel < TAP_TRAVEL_PX) {
      const stage = element("stage").getBoundingClientRect();
      const across = (startX - stage.left) / stage.width;
      target = startTarget + (across < TAP_SIDE_SHARE ? -1 : across > 1 - TAP_SIDE_SHARE ? 1 : 0);
    } else {
      // A flick carries on past where the finger stopped, so the row keeps going in either direction, as far as you like.
      const carry = Math.max(-FLICK_MAX_ITEMS, Math.min(FLICK_MAX_ITEMS, velocity * FLICK_CARRY_SECONDS));
      target = Math.round(carousel.position + carry);
      if (target === Math.round(startPosition) && Math.abs(event.clientX - startX) > width * SPACING * STEP_DRAG_SHARE)
        target += event.clientX < startX ? 1 : -1; // a short flick still counts
    }
    carousel.settle(target);
  }
  element("stage").addEventListener("pointerup", endDrag);
  element("stage").addEventListener("pointercancel", endDrag);

  element("customize").addEventListener("submit", event => {
    event.preventDefault();
    hat = hatCarousel.selected;
    face = faceCarousel.selected;
    store(seatKey("slap.name"), name);
    store(seatKey("slap.hat"), String(hat));
    store(seatKey("slap.face"), String(face));
    sendJson({ t: "profile", name, hat, face });
    joined = true;
    editing = false;
    if (state) showState();
    else show("watch");
  });

  element("edit").addEventListener("click", openCustomize);

  element("leave").addEventListener("click", () => {
    if (number > 1) { removeSecondSeat(); return; } // the screen goes back to one player
    sendJson({ t: "leave" });
    joined = false;
    state = null;
    openNameEntry();
  });

  // ---------- Following the game ----------

  function onState(message) {
    if (!joined) return; // just left: this is the last word from before
    state = message;
    showState();
  }

  function showState() {
    if (!state) { show("watch"); return; }
    if (!state.captain) inSettings = inMenu = false;
    element("menuButton").hidden = !state.captain;
    root.querySelectorAll(".skipVote").forEach(button => { button.hidden = !state.captain; });
    drawSettings();

    root.querySelectorAll(".captainMenu").forEach(button => { button.hidden = !state.captain || state.phase !== "Showdown"; });
    padMode = "kick";

    if (state.phase !== "Lobby" && state.phase !== "Ended") inSettings = false;
    if (state.phase !== "Playing" && state.phase !== "Showdown") inMenu = false;
    if (state.phase !== "Lobby") editing = false;
    if (state.phase !== "HowTo") howtoPressed = false;

    if (inSettings) show("settings");
    else if (state.phase === "Lobby") {
      if (editing) return;
      drawLobby();
      show("lobby");
    } else if (state.phase === "TeamVote") drawVote();
    else if (state.phase === "HowTo") drawHowTo();
    else if (state.phase === "Ended") {
      element("captainEnded").hidden = !state.captain;
      show("ended");
    } else if (inMenu) show("menu");
    else if (state.phase === "Showdown") showShowdown();
    else if (state.phase === "Playing" && state.playing) {
      drawPad(null);
      show("play");
    } else show("watch");
  }

  /** The same page for the match and the minigames: with no hint it's the match's, with KICK. */
  function drawPad(hint) {
    element("who").textContent = state.name;
    element("kick").hidden = hint !== null;
    element("fightHint").hidden = hint === null;
    element("fightHint").textContent = hint || "";
  }

  const SHOWDOWN_HINTS = { Swing: "SWIPE LEFT AND RIGHT!", Draw: "TAP WHEN IT SAYS DRAW!", Brace: "BRACE YOUR FACE!" };

  function showShowdown() {
    const showdown = state.showdown;
    const screen = showdown ? showdown.screen : "Watch";
    if (screen === "Choice") {
      drawChoice(showdown);
      show("choice");
    } else if (SPECTATOR_TITLES[screen]) {
      drawSpectate(screen, showdown);
      show("spectate");
    } else if (SHOWDOWN_HINTS[screen]) {
      padMode = screen === "Draw" ? "draw" : "swing";
      drawPad(SHOWDOWN_HINTS[screen]);
      show("play");
    } else show("watch");
  }

  const SPECTATOR_TITLES = { Emotes: "SEND EMOTES!", Tumbleweed: "ROLL A TUMBLEWEED!", Toss: "THROW STUFF!", Peasants: "STORM THE TOWERS!" };

  function drawSpectate(screen, showdown) {
    element("spectateTitle").textContent = SPECTATOR_TITLES[screen];
    element("emoteBar").hidden = screen !== "Emotes";
    element("weed").hidden = screen !== "Tumbleweed";
    element("peasants").hidden = screen !== "Peasants";
    peasantCooldownMs = (showdown.peasantCooldown || 0.2) * 1000;
    element("tossPanel").hidden = screen !== "Toss";
    weedCooldownMs = showdown.weedCooldown * 1000;
    if (screen !== "Toss") return;
    const cooldown = Math.max(0.1, showdown.cooldown || 3);
    element("tossPanel").querySelectorAll("[data-toss]").forEach((button, slot) => {
      const card = showdown.cards[slot];
      // The card's rodeo poster, the same picture as on the big screen. Only swapped when the card changes, so it doesn't flicker on every update.
      if (button.dataset.poster !== card.poster) {
        button.dataset.poster = card.poster;
        button.textContent = "";
        const img = document.createElement("img");
        img.src = card.poster;
        img.alt = card.name;
        img.draggable = false;
        // No poster baked for it: the old text button.
        img.onerror = () => { button.textContent = card.name; button.className = `action ${card.tier === 2 ? "" : card.tier === 1 ? "quiet" : "go"}`; };
        button.appendChild(img);
        // The shade over the part still charging: the poster itself as its mask, so it keeps the torn edge, and a bright edge where it wipes away.
        const shade = document.createElement("span");
        shade.className = "shade";
        shade.style.webkitMaskImage = shade.style.maskImage = `url("${card.poster}")`;
        const edge = document.createElement("span");
        edge.className = "edge";
        button.append(shade, edge);
        button.className = "poster tossPoster dealt";
        button.chargeEnd = 0;
        setTimeout(() => button.classList.remove("dealt"), 20);
      }
      chargeCard(button, card.wait || 0, cooldown);
    });
  }

  /** A card charging up: its shade wipes away from the bottom over the seconds left, and it can't be pressed until it's done. */
  function chargeCard(button, wait, cooldown) {
    const shade = button.querySelector(".shade"), edge = button.querySelector(".edge");
    const now = performance.now();
    if (!shade || !edge) { button.disabled = wait > 0; return; }
    if (wait <= 0) {
      if (button.chargeEnd > now + 150) return; // our own countdown's nearly done; the server's rounding
      button.chargeEnd = 0;
      shade.hidden = edge.hidden = true;
      button.disabled = false;
      return;
    }
    // Updates arrive often: only restart the wipe when it's a new countdown, or ours has drifted from the server's.
    const end = now + wait * 1000;
    if (button.chargeEnd && Math.abs(button.chargeEnd - end) < 300) return;
    button.chargeEnd = end;
    shade.hidden = edge.hidden = false;
    button.disabled = true;
    const from = Math.min(1, wait / cooldown) * 100;
    const timing = { duration: wait * 1000, easing: "linear", fill: "forwards" };
    shade.getAnimations().forEach(a => a.cancel());
    edge.getAnimations().forEach(a => a.cancel());
    shade.animate([{ clipPath: `inset(0 0 ${100 - from}% 0)` }, { clipPath: "inset(0 0 100% 0)" }], timing);
    edge.animate([{ top: `${from}%` }, { top: "0%" }], timing);
    clearTimeout(button.chargeTimer);
    button.chargeTimer = setTimeout(() => {
      button.chargeEnd = 0;
      shade.hidden = edge.hidden = true;
      button.disabled = false;
      button.classList.add("charged");
      setTimeout(() => button.classList.remove("charged"), 220);
    }, wait * 1000);
  }

  let weedCooldownMs = 2000;
  let peasantCooldownMs = 200;

  // SIEGE OF SLAPS: every press sends one more peasant up a tower. Mash it: on the press, like the emotes, since a click
  // waits on double-tap zoom and drops fast taps.
  element("peasants").addEventListener("pointerdown", () => {
    sendJson({ t: "peasants" });
    const button = element("peasants");
    button.disabled = true;
    button.classList.remove("pop");
    void button.offsetWidth;
    button.classList.add("pop");
    setTimeout(() => { button.disabled = false; }, peasantCooldownMs);
  });

  // On the press rather than the click, so they can be spammed.
  root.querySelectorAll("[data-emote]").forEach(button => {
    button.addEventListener("pointerdown", () => {
      sendJson({ t: "emote", v: parseInt(button.dataset.emote, 10) });
      playClick("button");
    });
  });

  element("weed").addEventListener("click", () => {
    sendJson({ t: "weed" });
    element("weed").disabled = true;
    setTimeout(() => { element("weed").disabled = false; }, weedCooldownMs);
  });

  element("tossPanel").querySelectorAll("[data-toss]").forEach(button => {
    button.addEventListener("click", () => sendJson({ t: "toss", v: parseInt(button.dataset.toss, 10) }));
  });

  // The minigames come from the game (showdown.modes), so a new one needs no change here. Only rebuilt when the list changes:
  // the state arrives several times a second, and replacing a button under a finger loses the tap.
  let modesKey = null;

  function drawChoice(showdown) {
    const modes = showdown.modes || [];
    const list = element("modeOptions");
    const key = modes.map(mode => `${mode.v}:${mode.name}:${mode.style}`).join("|");
    if (key !== modesKey) {
      modesKey = key;
      list.textContent = "";
      for (const mode of modes) {
        const button = document.createElement("button");
        button.type = "button";
        button.className = `action ${mode.style || ""}`.trim();
        button.dataset.mode = mode.v;
        button.textContent = mode.name;
        const count = document.createElement("span");
        count.className = "votes";
        count.hidden = true;
        button.appendChild(count);
        button.addEventListener("click", () => sendJson({ t: "pickMode", v: mode.v }));
        list.appendChild(button);
      }
    }
    [...list.children].forEach((button, index) => {
      const mode = modes[index];
      button.classList.toggle("picked", showdown.mine === mode.v);
      const count = button.lastChild;
      count.textContent = mode.votes;
      count.hidden = mode.votes === 0;
    });
  }

  function openMenu() {
    inMenu = true;
    armEnd(false);
    showState();
  }

  root.querySelectorAll(".captainMenu").forEach(button => button.addEventListener("click", openMenu));

  function fillTeam(list, team) {
    list.textContent = "";
    for (const player of state.roster) {
      if (player.team !== team) continue;
      const row = document.createElement("li");
      row.textContent = player.captain ? `★ ${player.name}` : player.name;
      if (player.id === state.you) row.className = "me";
      else if (player.bot) row.className = "bot";
      list.appendChild(row);
    }
  }

  function drawLobby() {
    element("blueName").textContent = state.teamNames[0];
    element("redName").textContent = state.teamNames[1];
    fillTeam(element("blueList"), 0);
    fillTeam(element("redList"), 1);
    const benched = state.team !== 0 && state.team !== 1;
    element("bench").hidden = !benched || state.canJoin[0] || state.canJoin[1];
    const target = benched ? (state.canJoin[0] ? 0 : 1) : 1 - state.team;
    const swap = element("swap");
    swap.textContent = (benched ? "JOIN " : "SWITCH TO ") + state.teamNames[target];
    swap.className = `action ${target === 0 ? "blue" : "red"}`;
    swap.disabled = !state.canJoin[target];
    swap.dataset.team = target;
    element("captainLobby").hidden = !state.captain;
    element("waiting").hidden = state.captain;
  }

  element("swap").addEventListener("click", () => {
    sendJson({ t: "team", team: parseInt(element("swap").dataset.team, 10) });
  });

  // ---------- The team name vote ----------

  let pollKey = null;

  function drawVote() {
    const vote = state.vote;
    const onTeam = state.team === 0 || state.team === 1;
    if (!vote || !onTeam || (vote.stage !== "Submit" && vote.stage !== "Poll")) { show("watch"); return; }
    if (vote.stage === "Submit") {
      element("nameTeam").textContent = `You're on ${state.teamNames[state.team]}. Suggest a name for your team:`;
      element("teamNameInput").maxLength = vote.max;
      element("teamNameInput").hidden = element("sendName").hidden = vote.sent;
      element("nameSent").hidden = !vote.sent;
      element("nameTimer").textContent = vote.left;
      show("nameVote");
      return;
    }
    if (vote.options.length === 0) { show("watch"); return; }
    drawPollOptions(vote);
    element("pollTimer").textContent = vote.left;
    show("poll");
  }

  function drawPollOptions(vote) {
    const list = element("pollOptions");
    // Only rebuilt when the choices change: the timer ticks every second, and replacing a button under a finger loses the tap.
    const key = vote.options.map(option => `${option.i}:${option.name}`).join("|");
    if (key !== pollKey) {
      pollKey = key;
      list.textContent = "";
      for (const option of vote.options) {
        const button = document.createElement("button");
        button.type = "button";
        button.dataset.option = option.i;
        button.textContent = option.name;
        const count = document.createElement("span");
        count.className = "votes";
        button.appendChild(count);
        button.addEventListener("click", () => sendJson({ t: "vote", v: option.i }));
        list.appendChild(button);
      }
    }
    [...list.children].forEach((button, index) => {
      const option = vote.options[index];
      button.className = `action ${option.i === vote.chosen ? "on" : state.team === 0 ? "blue" : "red"}`;
      const count = button.lastChild;
      count.textContent = option.votes;
      count.hidden = option.votes === 0;
    });
  }

  element("teamNameInput").addEventListener("input", () => {
    element("sendName").disabled = element("teamNameInput").value.trim().length === 0;
  });

  element("nameVote").addEventListener("submit", event => {
    event.preventDefault();
    const typed = element("teamNameInput");
    if (!typed.value.trim()) return;
    sendJson({ t: "teamName", name: typed.value });
    typed.blur();
    typed.value = "";
    element("sendName").disabled = true;
  });

  root.querySelectorAll(".skipVote").forEach(button => button.addEventListener("click", () => captainSays("skipVote")));

  // ---------- SLAP SCHOOL (before a lobby's first match): everyone presses GOT IT ----------

  // Pressed here, but the state saying so may not be back yet.
  let howtoPressed = false;

  // Only shown and hidden, never rebuilt: a button rebuilt under a finger loses the tap.
  function drawHowTo() {
    const howto = state.howto || { ready: false, waiting: 0, canForce: false };
    const ready = howto.ready || howtoPressed;
    element("howtoAck").hidden = ready;
    const wait = element("howtoWait");
    wait.hidden = !ready;
    wait.textContent = howto.waiting === 0 ? "READY!"
      : howto.waiting === 1 ? "READY! Waiting on 1 slowpoke..."
      : `READY! Waiting on ${howto.waiting} slowpokes...`;
    element("startAnyway").hidden = !state.captain || !howto.canForce;
    show("howto");
  }

  element("howtoAck").addEventListener("click", () => {
    sendJson({ t: "howto" });
    howtoPressed = true;
    // Straight away, not on the next state: it was pressed.
    element("howtoAck").hidden = true;
    element("howtoWait").hidden = false;
    element("howtoWait").textContent = "READY!";
  });

  element("startAnyway").addEventListener("click", () => captainSays("startAnyway"));

  // ---------- The captain ----------

  function buildSettings() {
    const maps = element("maps");
    maps.textContent = "";
    const addMap = (label, index) => {
      const tile = document.createElement("button");
      tile.type = "button";
      tile.className = "tile";
      if (index < catalog.maps.length) {
        const image = new Image();
        image.className = "map";
        image.alt = "";
        image.src = `looks/map_${index}.jpg`;
        // No picture baked for it yet (Slap Soccer/Bake Phone Looks): a plain dark panel rather than a broken image.
        image.addEventListener("error", () => {
          const blank = document.createElement("div");
          blank.className = "question";
          image.replaceWith(blank);
        });
        tile.appendChild(image);
      } else {
        const question = document.createElement("div");
        question.className = "question";
        question.textContent = "?";
        tile.appendChild(question);
      }
      const text = document.createElement("span");
      text.textContent = label;
      tile.appendChild(text);
      tile.addEventListener("click", () => captainSays("map", { v: index }));
      maps.appendChild(tile);
    };
    catalog.maps.forEach(addMap);
    addMap("RANDOM", catalog.maps.length);

    const frequencies = element("frequencies");
    frequencies.textContent = "";
    catalog.frequencies.forEach((label, index) => {
      const button = document.createElement("button");
      button.type = "button";
      button.className = "action quiet";
      button.textContent = label;
      button.addEventListener("click", () => captainSays("frequency", { v: index }));
      frequencies.appendChild(button);
    });

    const events = element("eventList");
    events.textContent = "";
    catalog.events.forEach((label, index) => {
      const button = document.createElement("button");
      button.type = "button";
      button.textContent = label;
      button.addEventListener("click", () => captainSays("event", { v: index, on: !button.classList.contains("on") }));
      events.appendChild(button);
    });
  }

  function drawSettings() {
    const settings = state.settings;
    if (!settings || !catalog) return;
    [...element("maps").children].forEach((tile, index) => tile.classList.toggle("on", index === settings.map));
    element("goalValue").textContent = settings.goal === 0 ? "ENDLESS" : String(settings.goal);
    element("botCount").textContent = settings.bots;
    element("friendlyFire").classList.toggle("on", settings.friendlyFire);
    element("voteNames").classList.toggle("on", settings.voteNames);
    element("slapBattle").classList.toggle("on", settings.slapBattle);
    [...element("frequencies").children].forEach((button, index) => button.classList.toggle("on", index === settings.frequency));
    if (settings.eventsOn)
      [...element("eventList").children].forEach((button, index) => button.classList.toggle("on", settings.eventsOn[index]));
  }

  function openSettings() {
    inSettings = true;
    showState();
  }

  element("openSettings").addEventListener("click", openSettings);
  element("openSettingsEnded").addEventListener("click", openSettings);
  element("closeSettings").addEventListener("click", () => {
    inSettings = false;
    showState();
  });
  element("start").addEventListener("click", () => captainSays("start"));
  element("rematch").addEventListener("click", () => captainSays("rematch"));
  element("backToLobby").addEventListener("click", () => captainSays("lobby"));
  element("goalDown").addEventListener("click", () => captainSays("goal", { v: -1 }));
  element("goalUp").addEventListener("click", () => captainSays("goal", { v: 1 }));
  element("addBot").addEventListener("click", () => captainSays("addBot"));
  element("clearBots").addEventListener("click", () => captainSays("clearBots"));
  element("friendlyFire").addEventListener("click", () => captainSays("friendlyFire"));
  element("voteNames").addEventListener("click", () => captainSays("voteNames"));
  element("slapBattle").addEventListener("click", () => captainSays("slapBattle"));
  element("eventsAll").addEventListener("click", () => captainSays("allEvents", { on: true }));
  element("eventsNone").addEventListener("click", () => captainSays("allEvents", { on: false }));

  element("menuButton").addEventListener("pointerdown", event => event.stopPropagation());
  element("menuButton").addEventListener("click", openMenu);
  element("closeMenu").addEventListener("click", () => {
    inMenu = false;
    showState();
  });

  // A second tap, as with the host's button: ending the match for everyone shouldn't be one slip of the thumb.
  let endArmed = false, endTimer = 0;

  function armEnd(on) {
    endArmed = on;
    clearTimeout(endTimer);
    const inShowdown = state && state.phase === "Showdown";
    element("endMatch").textContent = on ? "SURE?" : inShowdown ? "SKIP TO RESULTS" : "END MATCH";
    if (on) endTimer = setTimeout(() => armEnd(false), CONFIRM_MS);
  }

  element("endMatch").addEventListener("click", () => {
    if (!endArmed) { armEnd(true); return; }
    const inShowdown = state && state.phase === "Showdown";
    armEnd(false);
    inMenu = false;
    captainSays(inShowdown ? "skipShowdown" : "end");
  });

  // ---------- The touchpad ----------

  const CLOCK_TRUST = 1.2, FLASH_MS = 150;
  let padMode = "kick"; // what the pad is for: "kick" in the match, "swing" or "draw" in the minigames
  let clockOffset = null;
  let pendingX = 0, pendingY = 0;
  // Sideways strokes not sent yet, each ended by the finger turning round. Kept apart rather than added into pendingX: while the
  // socket's backed up, left and right would cancel out and the game would see the swiping stop.
  const pendingStrokes = [];
  let fingerId = null, lastX = 0, lastY = 0, downAt = 0, travel = 0;
  let kickId = null;
  let kickPressed = false; // a press shorter than a send still gets sent
  let tapped = false, dirty = false;
  let lastSend = 0, lastPing = 0;
  let sentThisSecond = 0, sendRate = 0, rateAt = 0;
  const rtts = [];
  let serverDebug = null;

  const inputBuffer = new ArrayBuffer(8), inputView = new DataView(inputBuffer);
  const pingBuffer = new ArrayBuffer(9), pingView = new DataView(pingBuffer);
  let seq = 0;

  function releaseControls() {
    if (fingerId === null && kickId === null) return;
    fingerId = kickId = null;
    kickButton.classList.remove("held");
    dirty = true;
  }

  function onDebug(message) {
    serverDebug = message;
  }

  function onPong(view) {
    if (view.byteLength !== 17 || view.getUint8(0) !== PING) return;
    const sentAt = view.getFloat64(1, true), receivedAt = performance.now();
    const roundTrip = receivedAt - sentAt;
    rtts.push(roundTrip);
    if (rtts.length > 20) rtts.shift();
    // The quickest round trips say the most about the game's clock: the reply was stamped close to halfway through them.
    if (clockOffset === null || roundTrip <= Math.min(...rtts) * CLOCK_TRUST) {
      clockOffset = view.getFloat64(9, true) - (sentAt + receivedAt) / 2000;
    }
  }

  /** This phone's event time as seconds on the game's clock. 0 until they've synced: the game then goes by when it arrives. */
  function onGameClock(eventTime) {
    return clockOffset === null ? 0 : eventTime / 1000 + clockOffset;
  }

  function send(now) {
    if (!socket || socket.readyState !== WebSocket.OPEN || !greeted) return;
    // A backed-up socket: keep adding up the movement rather than queueing stale messages.
    if (socket.bufferedAmount > 1024) return;
    // The finished strokes first, one message each, in order.
    while (pendingStrokes.length) {
      const stroke = Math.max(-32767, Math.min(32767, Math.round(pendingStrokes.shift() * UNITS_PER_PIXEL)));
      sendInput(stroke, 0);
    }
    const sendX = Math.max(-32767, Math.min(32767, Math.round(pendingX * UNITS_PER_PIXEL)));
    const sendY = Math.max(-32767, Math.min(32767, Math.round(pendingY * UNITS_PER_PIXEL)));
    pendingX -= sendX / UNITS_PER_PIXEL;
    pendingY -= sendY / UNITS_PER_PIXEL;
    sendInput(sendX, sendY);
    tapped = kickPressed = false;
    dirty = false;
    lastSend = now;
  }

  function sendInput(sendX, sendY) {
    seq = (seq + 1) & 0xffff;
    inputView.setUint8(0, INPUT);
    inputView.setUint16(1, seq, true);
    inputView.setInt16(3, sendX, true);
    inputView.setInt16(5, sendY, true);
    inputView.setUint8(7, (fingerId !== null ? FINGER : 0) | (kickId !== null || kickPressed ? KICK : 0) | (tapped ? TAP : 0));
    socket.send(inputBuffer);
    sentThisSecond++;
  }

  // Tied to animation frames on purpose: a hidden page stops sending, and the game lets go of its character.
  function frame(now) {
    if (closed) return;
    if ((dirty && now - lastSend >= SEND_MS) || now - lastSend >= KEEPALIVE_MS) send(now);
    if (now - lastPing >= PING_MS && socket && socket.readyState === WebSocket.OPEN) {
      lastPing = now;
      pingView.setUint8(0, PING);
      pingView.setFloat64(1, performance.now(), true);
      socket.send(pingBuffer);
    }
    if (debugOn && now - rateAt >= 1000) {
      sendRate = sentThisSecond;
      sentThisSecond = 0;
      rateAt = now;
      showDebug();
    }
    requestAnimationFrame(frame);
  }

  function showDebug() {
    const lines = [];
    if (rtts.length) {
      const sorted = [...rtts].sort((a, b) => a - b);
      lines.push(`round trip ${sorted[0].toFixed(0)} / ${sorted[sorted.length >> 1].toFixed(0)} / ${sorted[sorted.length - 1].toFixed(0)} ms (best / typical / worst)`);
    }
    lines.push(`sending ${sendRate}/s`);
    const box = root.getBoundingClientRect(), view = window.visualViewport;
    lines.push(`window ${innerWidth}, seat ${box.left.toFixed(0)}-${box.right.toFixed(0)}, zoom ${view ? view.scale.toFixed(2) : "?"}, offset ${view ? view.offsetLeft.toFixed(0) : "?"}`);
    if (serverDebug) {
      lines.push(`host gets ${serverDebug.rate.toFixed(0)}/s, worst gap ${serverDebug.gap.toFixed(0)} ms`);
      if (serverDebug.playing) lines.push(`swing peak ${serverDebug.peak.toFixed(0)} m/s, slap needs ${serverDebug.need.toFixed(0)}`);
      debugText.classList.toggle("ready", !!serverDebug.playing && serverDebug.peak >= serverDebug.need);
    }
    debugText.textContent = lines.join("\n");
  }

  pad.addEventListener("pointerdown", event => {
    if (fingerId !== null || event.target === kickButton) return;
    if (padMode === "draw") {
      sendJson({ t: "draw", at: onGameClock(event.timeStamp) });
      const area = element("touchArea");
      area.classList.add("flash");
      setTimeout(() => area.classList.remove("flash"), FLASH_MS);
    }
    fingerId = event.pointerId;
    pad.setPointerCapture(fingerId);
    lastX = event.clientX;
    lastY = event.clientY;
    downAt = event.timeStamp;
    travel = 0;
    dirty = true;
  });

  pad.addEventListener("pointermove", event => {
    if (event.pointerId !== fingerId) return;
    const dx = event.clientX - lastX, dy = event.clientY - lastY;
    lastX = event.clientX;
    lastY = event.clientY;
    // Turning round: the stroke so far goes in the queue whole (a few at most; past that they're merged into the last).
    if (dx !== 0 && pendingX !== 0 && (dx > 0) !== (pendingX > 0)) {
      if (pendingStrokes.length < 32) pendingStrokes.push(pendingX);
      else pendingStrokes[pendingStrokes.length - 1] += pendingX;
      pendingX = 0;
    }
    pendingX += dx;
    pendingY += dy;
    travel += Math.hypot(dx, dy);
    dirty = true;
  });

  function fingerUp(event) {
    if (event.pointerId !== fingerId) return;
    fingerId = null;
    if (event.type === "pointerup" && event.timeStamp - downAt < TAP_MS && travel < TAP_TRAVEL) tapped = true;
    dirty = true;
  }
  pad.addEventListener("pointerup", fingerUp);
  pad.addEventListener("pointercancel", fingerUp);

  kickButton.addEventListener("pointerdown", event => {
    event.stopPropagation();
    kickId = event.pointerId;
    kickPressed = true;
    kickButton.setPointerCapture(kickId);
    kickButton.classList.add("held");
    dirty = true;
  });

  function kickUp(event) {
    if (event.pointerId !== kickId) return;
    event.stopPropagation();
    kickId = null;
    kickButton.classList.remove("held");
    dirty = true;
  }
  kickButton.addEventListener("pointerup", kickUp);
  kickButton.addEventListener("pointercancel", kickUp);

  pad.addEventListener("touchmove", event => event.preventDefault(), { passive: false });

  // ---------- Second player ----------

  root.querySelectorAll(".addSeat").forEach(button => button.addEventListener("click", addSecondSeat));
  root.querySelectorAll(".closeSeat").forEach(button => {
    button.hidden = number === 1;
    button.addEventListener("click", removeSecondSeat);
  });
  if (number > 1) element("nameLabel").textContent = `PLAYER ${number}'S NAME`;

  function close() {
    closed = finished = true;
    if (joined) sendJson({ t: "leave" });
    if (socket) socket.close();
    root.remove();
  }

  connect();
  requestAnimationFrame(frame);

  return { close };
}

// ---------- Two players on one big screen ----------

const seats = [startSeat(1)];

function canSplit() {
  if (params.has("split")) return true;
  return navigator.maxTouchPoints > 1 && Math.min(innerWidth, innerHeight) >= MIN_SPLIT_SIDE && CSS.supports("width", "1cqw");
}

function refreshSeats() {
  document.getElementById("seats").classList.toggle("split", seats.length > 1);
  document.querySelectorAll(".addSeat").forEach(button => { button.hidden = seats.length > 1 || !canSplit(); });
}

function addSecondSeat() {
  if (seats.length > 1) return;
  seats.push(startSeat(2));
  store("slap.seats", "2");
  refreshSeats();
}

function removeSecondSeat() {
  if (seats.length < 2) return;
  seats.pop().close();
  store("slap.seats", "1");
  refreshSeats();
}

addEventListener("resize", refreshSeats);
if (stored("slap.seats") === "2" && canSplit()) addSecondSeat();
refreshSeats();
