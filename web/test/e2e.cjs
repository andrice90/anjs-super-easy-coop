// The whole thing in a real browser: node web/test/e2e.cjs [screenshot folder]
// Needs Playwright with Chromium. Runs the web example with phones, a guest PC and a controller, then the same phone page
// against the C# host (needs the .NET 8 SDK; --web-only leaves that out).
const { chromium, devices } = require("playwright");
const { spawn } = require("node:child_process");
const { mkdirSync, mkdtempSync, writeFileSync, rmSync } = require("node:fs");
const { tmpdir } = require("node:os");
const { join } = require("node:path");
const kit = join(__dirname, "..", ".."), shots = process.argv.slice(2).find(a => !a.startsWith("--"));
if (shots) mkdirSync(shots, { recursive: true });
const wait = ms => new Promise(r => setTimeout(r, ms));
const check = (ok, what) => { if (!ok) throw new Error("FAILED: " + what); console.log("  ok  " + what); };
const shot = (page, name) => shots ? page.screenshot({ path: join(shots, name + ".png") }) : null;
const problems = [];

async function until(what, ms, test) {
  for (const end = Date.now() + ms; Date.now() < end; await wait(50)) if (await test()) { console.log("  ok  " + what); return; }
  throw new Error("FAILED: " + what);
}

function run(command, args, ready, cwd) {
  return new Promise((done, failed) => {
    const p = spawn(command, args, { cwd, stdio: ["ignore", "pipe", "pipe"] });
    p.log = "";
    const hear = d => { p.log += d; const m = p.log.match(ready); if (m) done(Object.assign(p, { found: m[1] })); };
    p.stdout.on("data", hear); p.stderr.on("data", hear);
    p.on("exit", () => failed(new Error("ended early:\n" + p.log)));
  });
}

async function newPage(browser, options, name) {
  const context = await browser.newContext(options), page = await context.newPage();
  page.on("pageerror", e => problems.push(name + ": " + e.message));
  page.on("console", m => { if (m.type() === "error" && !/WebSocket connection/.test(m.text())) problems.push(name + ": " + m.text()); });
  return page;
}

async function phone(browser, url, name, options = devices["iPhone 13"]) {
  const page = await newPage(browser, options, "phone " + name);
  await page.goto(url);
  if (name) { await page.fill("#nameInput", name); await page.tap("#joinButton"); await page.waitForSelector("#lobby:not([hidden])"); }
  return page;
}

/** Two fingers at once, which Playwright's own touch can't do. */
async function fingers(page) {
  const cdp = await page.context().newCDPSession(page);
  return (type, points) => cdp.send("Input.dispatchTouchEvent", { type, touchPoints: points.map(([x, y], id) => ({ x, y, id })) });
}
const middle = async (page, selector) => { const b = await page.locator(selector).boundingBox(); return [b.x + b.width / 2, b.y + b.height / 2]; };

async function webGame(browser) {
  console.log("Coin Rush, the web example");
  const server = await run(process.execPath, [join(kit, "web/server.mjs"), "--game", join(kit, "examples/coin-rush-web/after"), "--port", "8190", "--local"], /localhost:(\d+)/);
  try {
    const url = "http://127.0.0.1:" + server.found;
    const tv = await newPage(browser, { viewport: { width: 1280, height: 720 } }, "tv");
    await tv.addInitScript(() => { window.pads = []; navigator.getGamepads = () => window.pads; });
    await tv.goto(url);
    await tv.waitForSelector(".coop-qr svg");
    const anna = await phone(browser, url + "/phone", "Anna"), ben = await phone(browser, url + "/phone", "Ben", devices["Pixel 7"]);
    check(await anna.isVisible("#captainLobby") && !(await ben.isVisible("#captainLobby")), "the first phone is captain");
    const pad = a => tv.evaluate(a => { window.pads = [{ index: 0, connected: true, axes: [a.x || 0, 0, 0, 0], buttons: Array.from({ length: 16 }, (_, i) => ({ pressed: i === 0 && !!a.a })) }]; }, a);
    await pad({}); await wait(80); await pad({ a: 1 }); await wait(80); await pad({});
    await until("a controller joins with A", 2000, async () => (await tv.textContent(".seats")).includes("PLAYER 3"));
    const pc = await newPage(browser, { viewport: { width: 1000, height: 600 } }, "guest PC");
    await pc.goto(url); await pc.waitForSelector(".coop-lobby"); await pc.keyboard.press("Space");
    await until("a keyboard on another PC joins", 2000, async () => (await tv.textContent(".seats")).includes("PLAYER 4"));
    const late = await phone(browser, url + "/phone", null); await late.fill("#nameInput", "Late"); await late.tap("#joinButton");
    await until("a fifth player hears it's full", 2000, async () => (await late.textContent("#joinError")).includes("FULL"));
    await shot(tv, "web-lobby"); await shot(anna, "phone-lobby");
    check(!(await anna.isVisible("#start")), "no start until everyone's ready");
    await anna.tap("#ready"); await ben.tap("#ready"); await pc.keyboard.press("Space"); await pad({ a: 1 }); await wait(80); await pad({});
    await anna.waitForSelector("#start:not([hidden])"); await anna.tap("#start");
    await ben.waitForSelector("#play:not([hidden])"); check(!(await tv.isVisible(".coop-lobby")), "the captain's phone starts the game");

    // What the TV and the other PC draw, read back from the shared state the guest gets.
    const spot = async name => {
      const state = await pc.evaluate(() => new Promise(done => { const s = new WebSocket(location.origin.replace("http", "ws") + "/screen"); let seats; s.onmessage = e => { const m = JSON.parse(e.data); if (m.t === "session") seats = m.seats; if (m.t === "shared") { s.close(); done({ seats, world: m.data }); } }; }));
      return state.world.players[state.seats.find(s => s.name === name).id];
    };
    const [sx, sy] = await middle(anna, "#left"), [bx, by] = await middle(anna, "#buttons button"), touch = await fingers(anna);
    const from = await spot("Anna");
    await touch("touchStart", [[sx, sy]]); await touch("touchMove", [[sx - 60, sy - 60]]); await touch("touchStart", [[sx - 60, sy - 60], [bx, by]]);
    await wait(500); await shot(anna, "phone-play"); await shot(tv, "web-play");
    const to = await spot("Anna");
    check(to.x < from.x - 40 && to.y < from.y - 40, `the stick moves the player up and left (${Math.round(from.x)},${Math.round(from.y)} to ${Math.round(to.x)},${Math.round(to.y)})`);
    check(to.cooldown > 0, "DASH works with the other thumb at the same time");
    await touch("touchEnd", []);
    await wait(300); const still = await spot("Anna"); await wait(200); check(Math.abs((await spot("Anna")).x - still.x) < 1, "and lets go");
    const g1 = await spot("PLAYER 4"); await pc.keyboard.down("KeyD"); await wait(400); await pc.keyboard.up("KeyD"); check((await spot("PLAYER 4")).x > g1.x + 20, "the other PC's keyboard moves its player");
    const p1 = await spot("PLAYER 3"); await pad({ x: 1 }); await wait(300); await pad({}); check((await spot("PLAYER 3")).x > p1.x + 20, "the controller moves its player");

    await anna.tap("#menuButton"); await anna.tap("#pause"); await until("the captain pauses for everyone", 1500, () => ben.isVisible("#menu"));
    check(await tv.isVisible(".coop-lobby"), "and the TV shows it"); await anna.tap("#resume"); await until("and goes on", 1500, () => ben.isVisible("#play"));
    await ben.reload(); await ben.waitForSelector("#play:not([hidden])", { timeout: 4000 }); check((await ben.textContent("#playName")) === "Ben", "a reloaded phone is the same player");
    await pc.reload(); await wait(500); const g2 = await spot("PLAYER 4"); await pc.keyboard.down("KeyA"); await wait(300); await pc.keyboard.up("KeyA"); check(!g2 || (await spot("PLAYER 4")).x !== g2.x, "a reloaded guest PC has its player back");
    await anna.tap("#menuButton"); await anna.tap("#endGame"); check((await anna.textContent("#endGame")) === "SURE?", "ending asks first"); await anna.tap("#endGame");
    await until("everyone's back in the lobby", 2000, async () => (await ben.isVisible("#lobby")) && (await tv.isVisible(".coop-lobby")));
    await tv.reload(); await tv.waitForSelector(".coop-qr svg"); await wait(200); check((await tv.textContent(".seats")).includes("Anna"), "phones stay when the TV's tab reloads");
    server.kill(); await until("phones notice the game's gone", 6000, () => anna.isVisible("#connecting"));
  } finally { server.kill(); }

  console.log("The same game as a plain page, no server");
  const files = await run("python3", ["-u", "-m", "http.server", "8191", "--bind", "127.0.0.1", "-d", kit], /port (\d+)/);
  try {
    const page = await newPage(browser, { viewport: { width: 1000, height: 600 } }, "static");
    await page.route("**/after/coop/*", r => r.continue({ url: r.request().url().replace("/examples/coin-rush-web/after/coop/", "/web/") }));
    await page.goto("http://127.0.0.1:8191/examples/coin-rush-web/after/"); await page.waitForSelector(".coop-lobby");
    await page.keyboard.press("Space"); await wait(100); await page.keyboard.press("Slash"); await wait(100);
    check((await page.locator(".coop-seat").count()) === 2, "two players on one keyboard");
    await page.click(".more"); await page.keyboard.press("Slash"); await wait(60); await page.keyboard.press("Space"); await wait(100); await page.keyboard.press("Space");
    await until("play starts from the keyboard", 1500, async () => !(await page.isVisible(".coop-lobby")));
  } finally { files.kill(); }
}

/** The parts the example doesn't use, with a page that only shows each player's controls. */
async function smallGame(browser) {
  const folder = mkdtempSync(join(tmpdir(), "easycoop-"));
  writeFileSync(join(folder, "index.html"), `<!doctype html><title>Test</title><body style="margin:0;height:100vh"><script type="module">
    import { connect } from "./coop/coop.js"; import { addLobby } from "./coop/lobby.js";
    const coop = window.coop = await connect(await fetch("easycoop.json").then(r => r.json())), frame = addLobby(coop);
    window.sum = { presses: 0, look: [0, 0] }; coop.aimFrom = () => [400, 300];
    (function loop() { coop.update(); frame(); for (const s of coop.playing) { if (s.pressed("A")) sum.presses++; sum.look[0] += s.input.lookX; sum.look[1] += s.input.lookY; } requestAnimationFrame(loop); })();
  </script>`);
  const start = modes => {
    writeFileSync(join(folder, "easycoop.json"), JSON.stringify({ title: "Test", maxPlayers: 4, modes, phone: { layout: "pad", buttons: [{ id: "A", label: "JUMP" }] } }));
    return run(process.execPath, [join(kit, "web/server.mjs"), "--game", folder, "--port", modes.lan ? "8200" : "8220", "--local"], /localhost:(\d+)/);
  };
  const first = page => page.evaluate(() => { const s = coop.playing[0]; return s && { ...s.input, x: Math.sign(s.input.moveX) }; });
  const open = async (url, name) => {
    const page = await newPage(browser, { viewport: { width: 800, height: 600 } }, name);
    await page.addInitScript(() => { window.pads = []; navigator.getGamepads = () => window.pads; });
    await page.goto(url); await page.waitForSelector(".coop-lobby", { state: "attached" });
    return page;
  };
  const pad = (page, button, x = 0) => page.evaluate(([b, x]) => { window.pads = [{ index: 0, connected: true, axes: [x, 0, 0, 0], buttons: Array.from({ length: 16 }, (_, i) => ({ pressed: i === b })) }]; }, [button, x]);
  let server = await start({ lan: true, phones: true, controllers: true });
  try {
    const url = "http://127.0.0.1:" + server.found, tv = await open(url, "small tv");
    check((await tv.textContent(".guests")).includes(url), "the lobby has the address for other PCs");
    await tv.keyboard.press("Enter"); await until("Enter alone goes straight in", 1500, async () => (await tv.evaluate(() => coop.phase)) === "playing");
    await tv.keyboard.down("ArrowRight"); await until("alone, the arrows are the same player's", 1500, async () => (await first(tv)).x === 1); await tv.keyboard.up("ArrowRight");
    await pad(tv, -1, -1); await until("and so is a pad", 1500, async () => (await first(tv)).x === -1); await pad(tv, 0); await wait(100); await pad(tv, -1);
    check((await tv.evaluate(() => coop.seats.length)) === 1, "whose A brings in nobody else");
    await tv.mouse.move(400, 100); await until("the mouse aims from where the player is", 1500, async () => (await first(tv)).aimY > 0.99);
    await tv.mouse.down(); await until("and its button is X", 1500, () => tv.evaluate(() => coop.playing[0].held("X"))); await tv.mouse.up();
    await tv.keyboard.press("Escape"); await until("Escape pauses", 1500, () => tv.isVisible(".coop-lobby")); await tv.keyboard.press("Escape"); await until("and goes on", 1500, async () => !(await tv.isVisible(".coop-lobby")));
    await tv.evaluate(() => coop.end("OVER")); await tv.click(".main"); await until("PLAY AGAIN alone is straight in again", 1500, async () => (await tv.evaluate(() => coop.phase)) === "playing");
    await tv.evaluate(() => coop.end("OVER")); await tv.click(".out"); await until("or back to the lobby", 1500, async () => (await tv.evaluate(() => coop.phase)) === "lobby");

    await tv.evaluate(() => coop.seats.forEach(s => coop.leave(s))); await wait(100);
    const pc = await open(url, "small guest"); await pc.keyboard.press("Space"); await until("a guest PC is first in", 1500, async () => (await tv.evaluate(() => coop.seats.length)) === 1);
    await tv.keyboard.press("Space"); await until("the captain is at the big screen all the same", 1500, () => tv.evaluate(() => coop.seats.some(s => s.captain && coop.isLocal(s))));
    await pc.keyboard.press("Space"); await tv.keyboard.press("Space"); await wait(150); await tv.keyboard.press("Space");
    await until("and starts the game", 1500, async () => (await tv.evaluate(() => coop.phase)) === "playing");
    await pad(tv, 0); await until("one press drops a pad in", 1500, async () => (await tv.evaluate(() => coop.playing.length)) === 3); await pad(tv, -1);
    await pad(tv, 9); await until("a pad's Start pauses", 1500, () => tv.evaluate(() => coop.paused)); await pad(tv, -1); await wait(60); await pad(tv, 9); await until("and goes on", 1500, () => tv.evaluate(() => !coop.paused)); await pad(tv, -1);

    const p = await phone(browser, url + "/phone", "Pia"); await p.tap("#ready"); await p.waitForSelector("#play:not([hidden])");
    check(await p.isVisible("#left") && await p.isVisible("#touchpad") && !(await p.isVisible("#right")), "the pad layout has a stick and a touchpad");
    await shot(p, "phone-pad");
    const touch = await fingers(p), [x, y] = await middle(p, "#left"), [lx, ly] = await middle(p, "#touchpad"), pia = () => tv.evaluate(() => { const s = coop.playing.find(s => s.name === "Pia"); return { ...s.input }; });
    await touch("touchStart", [[x, y]]); await touch("touchMove", [[x, y - 90]]); await until("the stick walks", 1500, async () => (await pia()).moveY > 0.9); await touch("touchEnd", []);
    await tv.evaluate(() => { sum.look = [0, 0]; }); await touch("touchStart", [[lx, ly]]); await touch("touchMove", [[lx + 40, ly - 20]]); await touch("touchEnd", []);
    await until("the touchpad looks right and up", 1500, () => tv.evaluate(() => sum.look[0] > 20 && sum.look[1] > 10));
  } finally { server.kill(); }

  server = await start({ lan: false, phones: false, controllers: false });
  try {
    const url = "http://127.0.0.1:" + server.found, tv = await open(url, "small tv, nothing on");
    check(!(await tv.isVisible(".left")), "nothing on offer that's off");
    check((await fetch(url + "/phone")).status === 404, "no phones when they're off");
    await pad(tv, 0); await wait(100); await pad(tv, -1); await tv.keyboard.press("Slash"); await wait(200);
    check((await tv.evaluate(() => coop.seats.length)) === 1, "and one player, whatever they pick up");
  } finally { server.kill(); rmSync(folder, { recursive: true }); }
}

async function csharpHost(browser) {
  console.log("Dice Party, the C# host");
  const host = await run("dotnet", ["run", "--project", join(kit, "examples/dice-party-dotnet"), "--", "--local"], /or type http:\/\/127\.0\.0\.1:?(\d*)/);
  try {
    const url = "http://127.0.0.1:" + (host.found || 80);
    const anna = await phone(browser, url, "Anna"), ben = await phone(browser, url, "Ben", devices["Pixel 7"]);
    await anna.tap("#addBot"); await until("a bot joins", 1500, async () => (await ben.textContent("#roster")).includes("BOT 1"));
    await anna.tap("#ready"); await ben.tap("#ready"); await anna.waitForSelector("#start:not([hidden])"); await anna.tap("#start");
    await anna.waitForSelector("#play:not([hidden])"); await anna.waitForSelector("#choices button.big");
    check((await ben.locator("#choices button").count()) === 0, "only the player whose turn it is has buttons");
    await anna.tap("#choices button.big"); await until("dice on the phone", 1500, async () => (await anna.locator("#choices button.die").count()) === 5);
    await anna.locator("#choices button.die").nth(2).tap(); await until("a die is kept", 1500, async () => (await anna.locator("#choices button.die.on").count()) === 1);
    await shot(anna, "phone-dice");
    await anna.tap("#emoteButton"); await anna.tap("#emotes button"); await anna.tap("#choices button.go");
    await until("the turn passes on", 1500, async () => (await ben.locator("#choices button.big").count()) === 1);
    await ben.reload(); await until("a reloaded phone still has its turn", 4000, async () => (await ben.locator("#choices button.big").count()) === 1);
    for (let i = 0; i < 400 && !(await anna.isVisible("#lobby")); i++) {
      for (const p of [anna, ben]) for (const b of ["#choices button.go", "#choices button.big:not(:disabled)"]) if (await p.locator(b).count() && await p.isVisible(b)) { await p.tap(b, { timeout: 500 }).catch(() => { }); break; }
      await wait(60);
    }
    await until("the game is played to the end", 1000, async () => /VICTORY|GIANT/.test(await anna.textContent("#lobbyText")));
    await shot(anna, "phone-end"); await anna.tap("#toLobby"); await until("and back to the lobby", 1500, () => ben.isVisible("#ready"));
    const tablet = await phone(browser, url + "/?split", null, { ...devices["iPad (gen 7) landscape"] });
    await tablet.fill("#nameInput", "Left"); await tablet.locator(".addSeat").first().tap();
    check((await tablet.locator(".seat").count()) === 2, "a tablet splits in two"); await tablet.locator(".seat").nth(1).locator("#nameInput").fill("Right");
    await tablet.locator(".seat").nth(1).locator("#joinButton").tap(); await until("each half is its own player", 1500, async () => (await anna.textContent("#roster")).includes("Right"));
    await shot(tablet, "tablet");
  } finally { host.kill(); }
}

(async () => {
  const browser = await chromium.launch();
  try {
    await Promise.all([webGame(browser), smallGame(browser), !process.argv.includes("--web-only") && csharpHost(browser)]); // apart from each other, so side by side
    const real = problems.filter(p => !/404/.test(p)); // a page without a server asks whether there is one
    if (real.length) throw new Error("errors in the pages:\n" + real.join("\n"));
    console.log("All good");
  } catch (e) { console.error(e.message, problems); process.exitCode = 1; }
  await browser.close();
})();
