// node --test web/test/session.test.mjs
import test from "node:test";
import assert from "node:assert/strict";
import { Session, readConfig, scale, cleanName } from "../session.js";
import { serve } from "../server.mjs";
import { connect as tcp } from "node:net";

function make(config = {}) {
  let now = 0;
  const s = new Session({ modes: { phones: true }, ...config }, () => now), heard = [];
  const host = s.addScreen(m => heard.push(m));
  const phone = (n, name) => { const said = [], send = m => said.push(m), p = s.helloPhone(`token-${n}-0123456789`, send); if (name) s.hearPhone(p, { t: "join", name }); return Object.assign(p, { said, sender: send }); };
  return { s, host, heard, phone, wait: ms => { now += ms; s.tick(); }, last: (list, t) => list.findLast(m => m.t === t) };
}

test("lobby, captain and start", () => {
  const { s, host, phone, wait, last } = make();
  assert.equal(s.blocker(), "NOBODY'S IN YET");
  const a = phone(1, "Anna<>"), b = phone(2, "Ben");
  wait(50);
  assert.equal(a.seat.name, "Anna");
  assert.ok(last(a.said, "state").captain && !last(b.said, "state").captain);
  s.hearPhone(b, { t: "cap", cmd: "start" }); s.hearPhone(a, { t: "cap", cmd: "start" });
  assert.equal(s.phase, "lobby", "not until everyone's ready");
  s.hearPhone(a, { t: "ready", on: true }); s.hearPhone(b, { t: "ready", on: true }); s.hearPhone(b, { t: "cap", cmd: "start" });
  assert.equal(s.phase, "lobby", "only the captain starts it");
  s.hearPhone(a, { t: "cap", cmd: "start" });
  assert.equal(s.phase, "playing");
  s.hearScreen(host, { t: "view", seat: a.seat.id, view: { choices: [{ label: "HIT", k: "hit", a: 2, b: 0 }] } });
  s.hearPhone(a, { t: "do", k: "hit", a: 3 }); s.hearPhone(b, { t: "do", k: "hit", a: 2 });
  s.hearPhone(a, { t: "do", k: "hit", a: 2 });
});

test("only a choice that's on offer reaches the game", () => {
  const { s, host, heard, phone } = make();
  const a = phone(1, "A"); s.hearPhone(a, { t: "ready", on: true }); s.start();
  s.hearScreen(host, { t: "view", seat: a.seat.id, view: { choices: [{ label: "HIT", k: "hit", a: 2 }, { label: "NO", k: "no", off: true }] } });
  for (const m of [{ k: "hit", a: 3 }, { k: "no" }, { k: "win" }, { k: "hit", a: 2 }]) s.hearPhone(a, { t: "do", ...m });
  assert.deepEqual(heard.filter(m => m.t === "chose").map(m => m.a), [2]);
});

test("a phone that drops keeps its seat, then a bot plays, then it's back", () => {
  const { s, phone, wait } = make({ awaySeconds: 5 });
  const a = phone(1, "A"), b = phone(2, "B"); s.hearPhone(a, { t: "ready", on: true }); s.hearPhone(b, { t: "ready", on: true }); s.start();
  const seat = a.seat, old = a.sender;
  s.dropPhone(a, old); wait(1000);
  assert.ok(!seat.here && !seat.botTookOver); wait(5000); assert.ok(seat.botTookOver);
  assert.ok(b.seat.captain, "the captain's job moves on");
  const back = phone(1);
  assert.equal(back.seat, seat); assert.ok(seat.here && !seat.botTookOver);
  s.dropPhone(back, old); assert.ok(seat.here, "an old socket closing late changes nothing");
});

test("full, bots give way, kick, vote, votes tie", () => {
  const { s, host, heard, phone, wait, last } = make({ maxPlayers: 2 });
  s.addBot(); s.addBot(); s.addBot(); assert.equal(s.seats.length, 2);
  const a = phone(1, "A"), b = phone(2, "B"), c = phone(3, "C");
  assert.ok(a.seat && b.seat && !c.seat); assert.equal(last(c.said, "refused").why, "THE GAME IS FULL");
  s.hearScreen(host, { t: "openVote", title: "?", options: ["X", "Y"], seconds: 9 }); s.hearPhone(a, { t: "vote", v: 1 }); wait(50);
  assert.equal(last(b.said, "state").vote.options[1].votes, 1); s.hearPhone(b, { t: "vote", v: 1 }); wait(50);
  assert.equal(last(heard, "voted").winner, 1);
  s.kick(b.seat); assert.ok(last(b.said, "kicked")); assert.equal(s.seats.length, 1);
});

test("a guest screen speaks only for its own seats, and gets them back after a reload", () => {
  const { s, host, wait } = make();
  const g = s.addScreen(() => { }, "tab"); s.hearScreen(host, { t: "join", key: "keyboard", name: "H" }); s.hearScreen(g, { t: "join", key: "keyboard", name: "G" });
  const [h, mine] = s.seats;
  s.hearScreen(g, { t: "name", seat: h.id, v: "HACK" }); s.hearScreen(g, { t: "end", result: "x" }); assert.equal(h.name, "H");
  s.setReady(h, true); s.setReady(mine, true); s.start();
  s.dropScreen(g); assert.ok(!mine.here); const again = s.addScreen(() => { }, "tab"); assert.ok(mine.here && mine.screen === again.id);
  assert.ok(h.captain, "the host's own player is captain");
  s.dropScreen(host); wait(1); assert.equal(s.phase, "lobby"); assert.equal(s.host, again, "the next screen can start a new game");
});

test("with no screen open it waits", () => {
  const s = new Session({}, () => 0); s.tick(); assert.match(s.blocker(), /BIG SCREEN/); const g = s.addScreen(() => { }); s.dropScreen(g); s.tick(); assert.equal(s.host, null);
});

test("config", () => {
  assert.throws(() => readConfig({ phone: { buttons: [{ id: "Z" }] } })); assert.throws(() => readConfig({ phone: { layout: "wheel" } }));
  assert.equal(scale(readConfig({ scaling: { x: 0.5 } }), "x", 3), 2); assert.equal(cleanName("   ", "P"), "P");
});

test("the server refuses paths outside, strange origins and broken frames", async () => {
  const srv = await serve({ game: new URL("../../examples/coin-rush-web/after", import.meta.url).pathname, config: { modes: { phones: true } }, port: 0, local: true });
  const raw = text => new Promise(done => { const s = tcp(srv.port, "127.0.0.1", () => s.write(text)); let got = ""; s.on("data", d => { got += d; done(got); }); s.on("close", () => done(got)); });
  const get = path => raw(`GET ${path} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n`);
  assert.match(await get("/"), /200 OK/); assert.match(await get("/phone/"), /200 OK/); assert.match(await get("/coop/coop.js"), /200 OK/);
  for (const p of ["/../before/index.html", "/%2e%2e/before/index.html", "/..%2fbefore/index.html", "/.git/config", "/coop/server.mjs", "/%00", "/%"]) assert.doesNotMatch(await get(p), /200 OK/, p);
  const up = origin => `GET /ws HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n${origin}\r\n`;
  assert.match(await raw(up("Origin: http://evil.example\r\n")), /403/); assert.match(await raw(up("")), /403/);
  assert.match(await raw(up("Origin: http://x\r\n")), /101[^]*s3pPLMBiTxaQ9kYGzzhZRbK\+xOo=/);
  await raw(up("Origin: http://x\r\n") + "\x81\x05hello"); // not masked
  assert.match(await get("/"), /200 OK/, "still running");
  srv.close();
});
