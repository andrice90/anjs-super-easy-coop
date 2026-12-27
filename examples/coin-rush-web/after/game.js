// Coin Rush after the retrofit. Compare with ../before/game.js: the rules are the same, "player" became players.
import { connect } from "./coop/coop.js";
import { addLobby } from "./coop/lobby.js";

const canvas = document.getElementById("game"), ctx = canvas.getContext("2d");
const W = canvas.width, H = canvas.height, SPEED = 230, DASH = 620, WAVES = 3;
const HELP_REACH = 60, REVIVE_SECONDS = 2.5;

const coop = await connect(await fetch("easycoop.json").then(r => r.json()));
const lobbyFrame = addLobby(coop);

let world = null, best = Number(localStorage.getItem("best")) || 0;

coop.on("start", () => {
  if (!coop.isHost) return;
  world = { players: {}, coins: [], slimes: [], score: 0, wave: 0 };
  nextWave();
});
// Runs for each player at the start, and again for anyone who drops in.
coop.on("join", seat => {
  if (!coop.isHost) return;
  const spot = Object.keys(world.players).length;
  world.players[seat.id] = { x: W / 2 + (spot % 2 ? 40 : -40), y: H / 2 + (spot > 1 ? 40 : -40), health: 3, safe: 1, dash: 0, cooldown: 0, down: false, revive: 0 };
});
coop.on("leave", seat => {
  if (!coop.isHost) return;
  delete world.players[seat.id];
  checkLost();
});

function nextWave() {
  world.wave++;
  if (world.wave > WAVES) return finish("YOU WIN!");
  const coins = Math.round((6 + world.wave * 2) * coop.scale("coins")), slimes = Math.round((1 + world.wave) * coop.scale("slimes"));
  world.coins = Array.from({ length: coins }, () => ({ x: 40 + Math.random() * (W - 80), y: 40 + Math.random() * (H - 80) }));
  world.slimes = Array.from({ length: slimes }, (_, i) => ({ x: i % 2 ? 30 : W - 30, y: Math.random() * H, speed: 70 + world.wave * 15 }));
  for (const p of Object.values(world.players)) { p.down = false; p.health = Math.max(1, p.health); }
}

function finish(text) {
  if (world.score > best) localStorage.setItem("best", best = world.score);
  coop.end(`${text} ${world.score} COINS`);
}

const standing = () => Object.values(world.players).filter(p => !p.down);
function checkLost() { if (coop.phase === "playing" && !standing().length) finish("GAME OVER"); }

function update(dt) {
  for (const seat of coop.playing) {
    const player = world.players[seat.id];
    if (!player) continue;
    if (player.down) { helpUp(player, dt); continue; }
    const { moveX: dx, moveY: dy } = seat.input;
    player.cooldown -= dt; player.dash -= dt; player.safe -= dt;
    if (seat.pressed("A") && player.cooldown <= 0) { player.dash = 0.15; player.cooldown = 1; }
    const speed = player.dash > 0 ? DASH : SPEED;
    player.x = Math.max(16, Math.min(W - 16, player.x + dx * speed * dt));
    player.y = Math.max(16, Math.min(H - 16, player.y - dy * speed * dt)); // up is up on a stick, down on a canvas

    world.coins = world.coins.filter(c => {
      if (Math.hypot(c.x - player.x, c.y - player.y) > 26) return true;
      world.score++;
      coop.buzz(seat, 20);
      return false;
    });
  }
  for (const s of world.slimes) {
    const target = nearest(s);
    if (!target) break;
    const d = Math.hypot(target.x - s.x, target.y - s.y) || 1;
    s.x += (target.x - s.x) / d * s.speed * dt;
    s.y += (target.y - s.y) / d * s.speed * dt;
    if (d < 30 && target.safe <= 0) hurt(target);
  }
  if (!world.coins.length) nextWave();
  else checkLost();
  for (const seat of coop.playing) {
    const p = world.players[seat.id];
    if (p) coop.view(seat, { title: p.down ? "YOU'RE DOWN! CALL FOR HELP" : "", stats: [["HEALTH", p.health], ["COINS", world.score], ["WAVE", world.wave + "/" + WAVES]] });
  }
}

const nearest = s => standing().sort((a, b) => Math.hypot(a.x - s.x, a.y - s.y) - Math.hypot(b.x - s.x, b.y - s.y))[0];

function hurt(p) {
  p.safe = 1.5;
  const seat = coop.playing.find(s => world.players[s.id] === p);
  if (seat) coop.buzz(seat, 60, 40, 60);
  if (--p.health <= 0) { p.down = true; p.revive = 0; }
}

function helpUp(p, dt) {
  if (standing().some(o => Math.hypot(o.x - p.x, o.y - p.y) < HELP_REACH)) p.revive += dt;
  else p.revive = Math.max(0, p.revive - dt);
  if (p.revive >= REVIVE_SECONDS) Object.assign(p, { down: false, health: 2, safe: 1.5 });
}

// Bots go for the nearest coin, and to a friend who's down.
coop.botInput = seat => {
  const me = world && world.players[seat.id];
  if (!me || me.down) return null;
  const friend = Object.values(world.players).find(p => p.down);
  const goal = friend || [...world.coins].sort((a, b) => Math.hypot(a.x - me.x, a.y - me.y) - Math.hypot(b.x - me.x, b.y - me.y))[0];
  if (!goal) return null;
  const d = Math.hypot(goal.x - me.x, goal.y - me.y) || 1;
  if (friend && d < HELP_REACH / 2) return null;
  return { moveX: (goal.x - me.x) / d, moveY: -(goal.y - me.y) / d };
};

// Every screen draws from the same picture: the host's own, or what it shared.
function draw(w) {
  ctx.fillStyle = "#1b2030"; ctx.fillRect(0, 0, W, H);
  if (!w) return;
  ctx.fillStyle = "#fac233"; for (const c of w.coins) disc(c.x, c.y, 9);
  ctx.fillStyle = "#8a93ab"; for (const s of w.slimes) disc(s.x, s.y, 16);
  ctx.textAlign = "center";
  for (const seat of coop.playing) {
    const p = w.players[seat.id];
    if (!p) continue;
    ctx.globalAlpha = p.down ? 0.45 : p.safe > 0 && performance.now() % 200 > 120 ? 0.3 : 1;
    ctx.fillStyle = seat.color; disc(p.x, p.y, 16);
    ctx.globalAlpha = 1;
    ctx.font = "bold 14px system-ui"; ctx.fillStyle = "#fff";
    ctx.fillText(p.down ? "HELP!" : seat.name, p.x, p.y - 24);
    if (p.revive > 0 && p.down) { ctx.strokeStyle = "#fff"; ctx.lineWidth = 4; ctx.beginPath(); ctx.arc(p.x, p.y, 22, -1.57, -1.57 + 6.28 * p.revive / REVIVE_SECONDS); ctx.stroke(); }
  }
  ctx.font = "bold 22px system-ui"; ctx.textAlign = "left"; ctx.fillStyle = "#fff";
  ctx.fillText(`COINS ${w.score}   WAVE ${w.wave}/${WAVES}   BEST ${best}`, 16, 30);
  let x = 16;
  ctx.font = "bold 16px system-ui";
  for (const seat of coop.playing) if (w.players[seat.id]) {
    ctx.fillStyle = seat.color;
    const text = `${seat.name} ${"♥".repeat(w.players[seat.id].health)}`;
    ctx.fillText(text, x, H - 14);
    x += ctx.measureText(text).width + 24;
  }
}
function disc(x, y, r) { ctx.beginPath(); ctx.arc(x, y, r, 0, 7); ctx.fill(); }

let last = performance.now();
requestAnimationFrame(function frame(now) {
  const dt = Math.min(0.05, (now - last) / 1000);
  last = now;
  coop.update();
  lobbyFrame();
  if (coop.isHost && coop.phase === "playing" && !coop.paused) { update(dt); coop.share(world); }
  draw(coop.isHost ? world : coop.shared);
  requestAnimationFrame(frame);
});
