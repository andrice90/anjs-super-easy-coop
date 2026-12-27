#!/usr/bin/env node
// Serves a web game, its phone controller and its co-op session. No dependencies: Node 18 or newer.
//
//   node coop/server.mjs --game . --config easycoop.json [--port 8080] [--local]
//
// The first tab to open the game is the host screen. Other PCs open the same address to join as guests; phones open /phone.
import { createServer } from "node:http";
import { createHash } from "node:crypto";
import { readFile, stat } from "node:fs/promises";
import { readFileSync, existsSync, realpathSync } from "node:fs";
import { networkInterfaces } from "node:os";
import { dirname, extname, join, resolve, sep } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { Session } from "./session.js";
import { qrSvg } from "./qr.js";

const here = dirname(fileURLToPath(import.meta.url));
const TYPES = {
  ".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".mjs": "text/javascript; charset=utf-8", ".css": "text/css; charset=utf-8",
  ".json": "application/json", ".png": "image/png", ".jpg": "image/jpeg", ".jpeg": "image/jpeg", ".gif": "image/gif", ".webp": "image/webp", ".svg": "image/svg+xml",
  ".ico": "image/x-icon", ".wav": "audio/wav", ".mp3": "audio/mpeg", ".ogg": "audio/ogg", ".m4a": "audio/mp4", ".wasm": "application/wasm", ".ttf": "font/ttf",
  ".otf": "font/otf", ".woff": "font/woff", ".woff2": "font/woff2", ".glb": "model/gltf-binary", ".gltf": "model/gltf+json", ".txt": "text/plain; charset=utf-8",
  ".bin": "application/octet-stream", ".data": "application/octet-stream", ".mp4": "video/mp4", ".webm": "video/webm",
};
const MAX_MESSAGE = 1 << 20, MAX_BEHIND = 1 << 18, MAX_SOCKETS = 200, STALE_MS = 10000;

/** This PC's address on the home network: a real 192.168 or 10 address before a virtual adapter's. */
export function lanAddress() {
  const all = Object.entries(networkInterfaces()).flatMap(([name, list]) => (list || []).filter(a => a.family === "IPv4" && !a.internal).map(a => ({ name, address: a.address })));
  const score = a => (/^192\.168\./.test(a.address) ? 0 : /^10\./.test(a.address) ? 1 : 2) + (/virtual|vethernet|vmware|docker|br-|veth|wsl|tailscale|zerotier|tun|utun|hamachi/i.test(a.name) ? 10 : 0) + (/^169\.254\./.test(a.address) ? 20 : 0);
  return all.sort((a, b) => score(a) - score(b))[0]?.address || "127.0.0.1";
}

export function serve({ game, config, port = 8080, local = false, phonePage }) {
  const session = new Session(config);
  const gameRoot = realpathSync(resolve(game));
  // Next to this file after "coop.py install", or in the kit's own folder.
  const coopRoot = realpathSync(here);
  const phoneRoot = realpathSync(phonePage || [join(here, "phone"), join(here, "..", "phone")].find(p => existsSync(join(p, "index.html"))));
  let sockets = 0;

  async function sendFile(root, path, res) {
    try {
      let file = resolve(root, "." + path);
      if (path.split("/").some(part => part.startsWith("."))) throw 0; // no .git, .env and the like
      if ((await stat(file)).isDirectory()) file = join(file, "index.html");
      file = realpathSync(file);
      if (!file.startsWith(root + sep)) throw 0;
      const type = TYPES[extname(file).toLowerCase()];
      if (!type) throw 0;
      const data = await readFile(file);
      res.writeHead(200, { "Content-Type": type, "Cache-Control": "no-cache", "X-Content-Type-Options": "nosniff" }).end(data);
    } catch { res.writeHead(404, { "Content-Type": "text/plain" }).end("Not found"); }
  }

  const { phones, lan } = session.config.modes;
  if (!phones && !lan) local = true;
  const thisPc = socket => { const a = (socket.remoteAddress || "").replace(/^::ffff:/, ""); return a === "::1" || a.startsWith("127.") || Object.values(networkInterfaces()).flat().some(n => n.address === a); };

  const http = createServer((req, res) => {
    let path;
    try { path = decodeURIComponent(new URL(req.url, "http://x").pathname); } catch { res.writeHead(400).end(); return; }
    if (req.method !== "GET" && req.method !== "HEAD") { res.writeHead(405).end(); return; }
    if (path.includes("\0") || path.includes("\\")) { res.writeHead(400).end(); return; }
    // With LAN off, the game opened on another PC is a game of its own.
    if (path === "/coop/here" && !lan && !thisPc(req.socket)) { res.writeHead(404).end(); return; }
    if (!phones && /^\/phone(\/|$)/.test(path)) { res.writeHead(404, { "Content-Type": "text/plain" }).end("This game has no phone controllers"); return; }
    if (path === "/coop/here") { res.writeHead(200, { "Content-Type": "text/plain" }).end("easycoop"); return; }
    if (path === "/phone") { res.writeHead(302, { Location: "/phone/" }).end(); return; }
    if (path.startsWith("/phone/")) sendFile(phoneRoot, path.slice(6), res);
    else if (/^\/coop\/\w+\.js$/.test(path)) sendFile(coopRoot, path.slice(5), res);
    else sendFile(gameRoot, path, res);
  });

  http.on("upgrade", (req, socket) => {
    const path = req.url.split("?")[0], key = req.headers["sec-websocket-key"], origin = req.headers.origin;
    // Only pages this server gave out may connect: another site open on a phone can't reach in.
    let same = false;
    try { same = new URL(origin).host === req.headers.host; } catch { /* no origin */ }
    if (!key || !same || sockets >= MAX_SOCKETS || !(path === "/screen" ? lan || thisPc(socket) : path === "/ws" && phones)) { socket.end("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n"); return; }
    socket.write("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " +
      createHash("sha1").update(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").digest("base64") + "\r\n\r\n");
    socket.setNoDelay(true);
    sockets++;
    if (path === "/screen") screenSocket(socket, new URL(req.url, "http://x").searchParams.get("token") || ""); else phoneSocket(socket);
  });

  function open(socket, onText, onBytes, onClose) {
    let buffer = Buffer.alloc(0), message = [], messageType = 0, done = false, heardAt = Date.now();
    const frame = (type, data) => {
      const head = data.length < 126 ? Buffer.from([0x80 | type, data.length]) : data.length < 65536 ? Buffer.from([0x80 | type, 126, data.length >> 8, data.length & 255])
        : (() => { const h = Buffer.alloc(10); h[0] = 0x80 | type; h[1] = 127; h.writeBigUInt64BE(BigInt(data.length), 2); return h; })();
      if (!done) socket.write(Buffer.concat([head, data]));
    };
    const link = {
      send: m => { if (m.t !== "shared" || socket.writableLength < MAX_BEHIND) frame(1, Buffer.from(JSON.stringify(m))); }, // a guest that can't keep up skips pictures
      bytes: data => frame(2, data),
      close() {
        if (done) return;
        done = true; sockets--; clearInterval(watch); socket.destroy(); onClose();
      },
    };
    const watch = setInterval(() => { if (Date.now() - heardAt > STALE_MS) link.close(); else frame(9, Buffer.alloc(0)); }, 2500);
    socket.on("close", link.close);
    socket.on("error", link.close);
    socket.on("data", chunk => {
      heardAt = Date.now();
      buffer = buffer.length ? Buffer.concat([buffer, chunk]) : chunk;
      while (!done && buffer.length >= 2) {
        const last = buffer[0] & 0x80, type = buffer[0] & 15, masked = buffer[1] & 0x80;
        let length = buffer[1] & 127, at = 2;
        if (length === 126) { if (buffer.length < 4) return; length = buffer.readUInt16BE(2); at = 4; }
        else if (length === 127) { if (buffer.length < 10) return; const big = buffer.readBigUInt64BE(2); if (big > MAX_MESSAGE) return link.close(); length = Number(big); at = 10; }
        if (!masked || length > MAX_MESSAGE) return link.close();
        if (buffer.length < at + 4 + length) return;
        const mask = buffer.subarray(at, at + 4), data = Buffer.from(buffer.subarray(at + 4, at + 4 + length));
        for (let i = 0; i < length; i++) data[i] ^= mask[i & 3];
        buffer = buffer.subarray(at + 4 + length);
        if (type === 8) return link.close();
        if (type === 9) { frame(10, data); continue; }
        if (type === 10) continue;
        if (type !== 0) { messageType = type; message = []; }
        message.push(data);
        if (message.reduce((n, d) => n + d.length, 0) > MAX_MESSAGE) return link.close();
        if (!last) continue;
        const whole = Buffer.concat(message);
        message = [];
        try { if (messageType === 1) onText(JSON.parse(whole.toString("utf8"))); else onBytes(whole); }
        catch (e) { if (!(e instanceof SyntaxError)) console.error("Bad message:", e.message); return link.close(); }
      }
    });
    return link;
  }

  function screenSocket(socket, token) {
    let screen = null;
    const link = open(socket, m => { if (screen && m) session.hearScreen(screen, m); }, () => { }, () => { if (screen) session.dropScreen(screen); });
    screen = session.addScreen(link.send, token);
  }

  function phoneSocket(socket) {
    let phone = null;
    const link = open(socket, m => {
      if (!m) return;
      if (m.t === "hello") phone = session.helloPhone(m.token, link.send);
      else if (phone && phone.send === link.send) session.hearPhone(phone, m);
    }, b => {
      if (b.length === 9 && b[0] === 2) {
        const pong = Buffer.alloc(17);
        b.copy(pong);
        pong.writeDoubleLE(performance.now() / 1000, 9);
        link.bytes(pong);
      } else if (b.length === 15 && b[0] === 1 && phone && phone.send === link.send && phone.seat && !session.paused) session.input(phone.seat, Session.decodeInput(b));
    }, () => { if (phone) session.dropPhone(phone, link.send); });
  }

  const ticker = setInterval(() => session.tick(), 50);
  return new Promise((done, failed) => {
    let tries = 0;
    http.on("error", e => { if (e.code === "EADDRINUSE" && port && tries++ < 10) http.listen(++port, local ? "127.0.0.1" : "0.0.0.0"); else failed(e); });
    http.on("listening", () => {
      const address = `http://${local ? "127.0.0.1" : lanAddress()}:${http.address().port}`;
      if (session.config.modes.phones) session.info = { url: address + "/phone", qr: qrSvg(address + "/phone/") };
      if (lan) session.info.guests = address;
      done({ session, port: http.address().port, address, close() { clearInterval(ticker); http.closeAllConnections?.(); http.close(); for (const p of session.phones.values()) p.send?.({ t: "closed", again: true }); } });
    });
    http.listen(port, local ? "127.0.0.1" : "0.0.0.0");
  });
}

if (process.argv[1] && import.meta.url === pathToFileURL(realpathSync(process.argv[1])).href) {
  const option = (name, fallback) => { const i = process.argv.indexOf("--" + name); return i > 0 ? process.argv[i + 1] : fallback; };
  const game = option("game", "."), configPath = option("config", join(game, "easycoop.json"));
  const config = JSON.parse(readFileSync(configPath, "utf8"));
  const s = await serve({ game, config, port: Number(option("port", 8080)), local: process.argv.includes("--local") });
  console.log(`${config.title || "The game"} is running.\n  This PC (the big screen): http://localhost:${s.port}`);
  if (s.session.config.modes.phones) console.log(`  Phones:                   ${s.address}/phone`);
  if (s.session.config.modes.lan) console.log(`  Other PCs:                ${s.address}`);
}
