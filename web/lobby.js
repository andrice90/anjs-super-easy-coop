// A lobby, pause menu and result screen that work as they are. Restyle with the .coop- classes, or draw your own from coop.seats.
import { KEYBOARDS } from "./coop.js";

const CSS = `
.coop-lobby{position:fixed;inset:0;z-index:1000;display:flex;align-items:center;justify-content:center;background:#10131dd9;color:#f4f1e8;font:700 18px/1.3 system-ui,sans-serif}
.coop-lobby[hidden]{display:none}
.coop-box{display:grid;grid-template-columns:auto minmax(260px,420px);gap:12px 32px;padding:24px;max-height:100%;overflow:auto}
.coop-box h1{grid-column:1/-1;font-size:34px;margin:0}
.coop-qr{width:220px;background:#fff;border-radius:12px;overflow:hidden}.coop-qr svg{display:block;width:100%}
.coop-seat{display:flex;gap:10px;align-items:center;background:#2a3145;border-radius:10px;padding:8px 12px;margin-bottom:6px}
.coop-seat i{width:18px;height:18px;border-radius:50%}.coop-seat b{flex:1}.coop-seat span{color:#a7b0c8;font-size:14px}
.coop-hint{color:#a7b0c8;font-size:15px;margin:4px 0}
.coop-lobby button{font:inherit;color:#fff;background:#465070;border:0;border-radius:10px;padding:10px 16px;margin:4px 6px 4px 0;cursor:pointer}
.coop-lobby button.go{background:#3fae5a}.coop-lobby button:disabled{opacity:.4}`;

const KEY_NAMES = { Slash: "/", Period: ".", Comma: ",", ControlRight: "right Ctrl", ShiftRight: "right Shift" };
const keyName = code => KEY_NAMES[code] || code.replace(/^Key/, "");

/** pause: Escape and a pad's Start pause the game. Off for a game that does that itself. */
export function addLobby(coop, { pause = true } = {}) {
  document.head.append(Object.assign(document.createElement("style"), { textContent: CSS }));
  const root = Object.assign(document.createElement("div"), { className: "coop-lobby" });
  root.innerHTML = `<div class="coop-box"><h1></h1><div class="left"><div class="coop-qr"></div><p class="coop-hint url"></p><p class="coop-hint guests"></p></div>
    <div><div class="seats"></div><p class="coop-hint keys"></p><p class="coop-hint blocker"></p>
    <button class="bots less">- BOT</button><button class="bots more">+ BOT</button><button class="out">TO THE LOBBY</button><button class="go main"></button></div></div>`;
  document.body.append(root);
  const $ = s => root.querySelector(s);
  let shownQr = "", wasAlone = false;
  $(".more").onclick = () => coop.addBot();
  $(".less").onclick = () => coop.removeBot();
  $(".out").onclick = () => coop.toLobby();
  $(".main").onclick = main;
  coop.on("start", () => { wasAlone = coop.alone && coop.config.modes.controllers; });

  function main() {
    if (!coop.isHost) return;
    if (coop.phase === "ended") { if (!wasAlone || !coop.playSolo()) coop.toLobby(); }
    else if (coop.paused) coop.pause(false);
    else coop.start();
  }

  function draw() {
    const c = coop, lobby = c.phase === "lobby";
    root.hidden = c.phase === "playing" && !c.paused;
    $("h1").textContent = c.phase === "ended" ? c.result : c.paused ? "PAUSED" : c.config.title;
    $(".left").hidden = !c.info.url && !c.info.guests;
    $(".coop-qr").hidden = !c.info.url;
    $(".guests").textContent = c.info.guests ? "Other PCs: " + c.info.guests : "";
    if (c.info.url && shownQr !== c.info.url) { shownQr = c.info.url; $(".coop-qr").innerHTML = c.info.qr; $(".url").textContent = c.info.url; }
    $(".seats").replaceChildren(...c.seats.map(s => {
      const row = Object.assign(document.createElement("div"), { className: "coop-seat" });
      const dot = document.createElement("i"), name = document.createElement("b"), note = document.createElement("span");
      dot.style.background = s.color;
      name.textContent = s.name + (s.captain ? " ★" : "");
      note.textContent = !s.here ? "AWAY" : s.source === "bot" ? "BOT" : s.ready ? "READY" : "";
      row.append(dot, name, note);
      return row;
    }));
    const pads = c.config.modes.controllers ? "Controllers: press A to join, A again for ready. " : "";
    $(".keys").textContent = lobby ? `${pads}Keyboard: ${Object.values(KEYBOARDS).slice(0, c.config.modes.controllers ? 2 : 1).map(k => `${keyName(k.A)} for ${k.name}`).join(", ")}.${c.isHost && !c.seats.length ? ` Alone: ${keyName(KEYBOARDS.keyboard.Start)}.` : ""}` : "";
    $(".blocker").textContent = lobby ? c.blocker || (c.isHost ? "" : "WAITING FOR THE HOST TO START") : "";
    for (const b of root.querySelectorAll(".bots")) b.hidden = !lobby || !c.isHost;
    $(".out").hidden = lobby || !c.isHost;
    $(".main").hidden = !c.isHost;
    $(".main").disabled = lobby && !!c.blocker;
    $(".main").textContent = c.phase === "ended" ? "PLAY AGAIN" : c.paused ? "RESUME" : "START";
  }
  coop.on("change", draw);
  draw();

  /** Call after coop.update(): devices join, get ready and go on with A. */
  return function lobbyFrame() {
    if (pause && coop.isHost && coop.phase === "playing" && coop.wantsPause) coop.pause(!coop.paused);
    if (coop.phase === "lobby" && !coop.seats.length && coop.wantsSolo && coop.playSolo()) return;
    for (const key of coop.newPads) if (coop.phase === "lobby" || (coop.phase === "playing" && coop.config.dropIn)) coop.join(key);
    for (const s of coop.confirms) {
      if (coop.phase === "ended") main();
      else if (!s.playing) { if (s.ready && s.captain && !coop.blocker) main(); else coop.setReady(s, !s.ready); }
    }
  };
}
