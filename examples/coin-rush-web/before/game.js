// Coin Rush, the finished single-player game: grab the coins, dodge the slimes, last three waves.
const canvas = document.getElementById("game"), ctx = canvas.getContext("2d");
const W = canvas.width, H = canvas.height, SPEED = 230, DASH = 620, WAVES = 3;

const keys = {};
addEventListener("keydown", e => { keys[e.code] = true; if (e.code === "Enter" && !running) newGame(); });
addEventListener("keyup", e => { keys[e.code] = false; });

let running = false, message = "COIN RUSH - PRESS ENTER";
let player, coins, slimes, score, wave, best = Number(localStorage.getItem("best")) || 0;

function newGame() {
  player = { x: W / 2, y: H / 2, health: 3, safe: 0, dash: 0, cooldown: 0 };
  score = 0;
  wave = 0;
  running = true;
  nextWave();
}

function nextWave() {
  wave++;
  if (wave > WAVES) return finish("YOU WIN!");
  coins = Array.from({ length: 6 + wave * 2 }, () => ({ x: 40 + Math.random() * (W - 80), y: 40 + Math.random() * (H - 80) }));
  slimes = Array.from({ length: 1 + wave }, (_, i) => ({ x: i % 2 ? 30 : W - 30, y: Math.random() * H, speed: 70 + wave * 15 }));
}

function finish(text) {
  running = false;
  message = text + " - PRESS ENTER";
  if (score > best) localStorage.setItem("best", best = score);
}

function update(dt) {
  if (!running) return;
  let dx = (keys.KeyD ? 1 : 0) - (keys.KeyA ? 1 : 0), dy = (keys.KeyS ? 1 : 0) - (keys.KeyW ? 1 : 0);
  const length = Math.hypot(dx, dy) || 1;
  player.cooldown -= dt; player.dash -= dt; player.safe -= dt;
  if (keys.Space && player.cooldown <= 0) { player.dash = 0.15; player.cooldown = 1; }
  const speed = player.dash > 0 ? DASH : SPEED;
  player.x = Math.max(16, Math.min(W - 16, player.x + dx / length * speed * dt));
  player.y = Math.max(16, Math.min(H - 16, player.y + dy / length * speed * dt));

  coins = coins.filter(c => {
    if (Math.hypot(c.x - player.x, c.y - player.y) > 26) return true;
    score++;
    return false;
  });
  for (const s of slimes) {
    const d = Math.hypot(player.x - s.x, player.y - s.y) || 1;
    s.x += (player.x - s.x) / d * s.speed * dt;
    s.y += (player.y - s.y) / d * s.speed * dt;
    if (d < 30 && player.safe <= 0) {
      player.safe = 1.5;
      if (--player.health <= 0) return finish("GAME OVER");
    }
  }
  if (!coins.length) nextWave();
}

function draw() {
  ctx.fillStyle = "#1b2030"; ctx.fillRect(0, 0, W, H);
  ctx.font = "bold 22px system-ui"; ctx.textAlign = "center"; ctx.fillStyle = "#fff";
  if (!running) { ctx.fillText(message, W / 2, H / 2); ctx.fillText("BEST " + best, W / 2, H / 2 + 34); return; }
  ctx.fillStyle = "#fac233"; for (const c of coins) disc(c.x, c.y, 9);
  ctx.fillStyle = "#61c245"; for (const s of slimes) disc(s.x, s.y, 16);
  if (player.safe <= 0 || performance.now() % 200 < 120) { ctx.fillStyle = "#3b80ff"; disc(player.x, player.y, 16); }
  ctx.fillStyle = "#fff"; ctx.textAlign = "left";
  ctx.fillText(`HEALTH ${player.health}   COINS ${score}   WAVE ${wave}/${WAVES}`, 16, 30);
}
function disc(x, y, r) { ctx.beginPath(); ctx.arc(x, y, r, 0, 7); ctx.fill(); }

let last = performance.now();
requestAnimationFrame(function frame(now) {
  update(Math.min(0.05, (now - last) / 1000));
  last = now;
  draw();
  requestAnimationFrame(frame);
});
