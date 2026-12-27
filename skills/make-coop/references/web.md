# Browser games

`KIT/tools/coop.py install` has put the kit in `coop/`. With a bundler use `--into src/coop`. The game runs on the host's screen; phones are controllers; other PCs open the same address and watch and play along.

`KIT/examples/coin-rush-web` has the same small game before and after. Compare the two `game.js` files first: that's the whole job.

## Wire it up

```js
import { connect } from "./coop/coop.js";
import { addLobby } from "./coop/lobby.js";

const coop = await connect(await fetch("easycoop.json").then(r => r.json()));
const lobbyFrame = addLobby(coop);          // lobby, QR code, pause, result. Or draw your own from coop.seats

coop.on("start", () => { if (coop.isHost) world = newWorld(); });
coop.on("join",  seat => { if (coop.isHost) world.players[seat.id] = newPlayer(seat); });   // at the start and later
coop.on("leave", seat => { if (coop.isHost) { delete world.players[seat.id]; checkLost(); } });    // the last one standing may leave

function frame(now) {
  coop.update();                            // first, every frame
  lobbyFrame();
  if (coop.isHost && coop.phase === "playing" && !coop.paused) { update(dt); coop.share(world); }
  draw(coop.isHost ? world : coop.shared);  // guests draw what the host shares
  requestAnimationFrame(frame);
}
```

1. **Gather the state** into one plain object, `world`: players, enemies, score. `draw(world)` reads only that. It's sent as JSON 30 times a second when there are guests, so keep it small: numbers and names, no engine objects. With Three or Phaser, `draw` moves the sprites or meshes to where `world` says, and makes and removes them by id.
2. **`player` becomes `world.players[seat.id]`**, in a loop over `coop.playing`.
3. **Input**: `seat.input.moveX`, `moveY` (up is positive, a canvas is the other way), `aimX`, `aimY`, `lookX`, `lookY`, `seat.pressed("A")`, `seat.held("X")`. Remove the game's own key listeners, except in menus.
   - Aimed with the mouse: `coop.aimFrom = seat => [x, y]`, where that player is on the page in CSS pixels. Then `aimX`, `aimY` come from the mouse, its left button is X and its right one R. In first person use pointer lock: `lookX`, `lookY` have the movement, up is positive.
   - Other keys: change `KEYBOARDS` (exported by `coop.js`) before `connect()`, from the game's own code: `KEYBOARDS.keyboard.X = "KeyJ"`. Not in `coop/` itself, which the next install replaces. Leave Ctrl out: with W it closes the tab.
   - Diagonals are evened out, so nobody is faster by going aslant. If the game was, and solo has to feel the same, undo it for keys.
4. **Enemies** go for the nearest player who's up. The game ends when nobody is: `coop.end("GAME OVER")`. What `death` in the config says is yours to build here: being down, helping up, coming back. `helpUp` in the example is twenty lines.
5. **The game's own title** goes: the lobby starts it. Enter in an empty lobby starts a solo game at once, with every device for the one player, and PLAY AGAIN does the same. A game that keeps its title calls `coop.playSolo()` from it.
6. **`coop.scale("enemyCount")`** and any other name that's in the config's `scaling`. A name that isn't there gives 1.
7. **Pause**: Escape, a pad's Start and the first phone's menu do it. Take the game's own pause out, or use `addLobby(coop, { pause: false })`. Everything that moves waits while `coop.paused`.
8. **Extras**: `coop.view(seat, { title, stats: [["HEALTH", 3]] })` on their phone, `coop.buzz(seat, 60)`, `coop.botInput = seat => ({ moveX, moveY, held: ["A"] })`. A choice (an upgrade between waves, or a turn): `choices: [{ label: "+2 HEALTH", k: 1 }]` in the view puts buttons on that phone in any layout, and `coop.on("chose", (seat, k, a, b) => ...)` hears it. Players without a phone choose on the big screen with their own controls.

`join` comes once per player after `start`, when `coop.playing` is already full.

| On a seat | |
| --- | --- |
| `id`, `name`, `color`, `character` | who they are. The first player is red: if that's what enemies look like, `coop.nextColor(seat)` on the host |
| `source` | `"keyboard"`, `"pad"`, `"phone"` or `"bot"`. `key` is which keyboard or pad |
| `here`, `bot` | false while they're away; true when a bot plays for them |
| `playing`, `ready`, `captain` | |

| On `coop` | |
| --- | --- |
| `isHost`, `isLocal(seat)` | does the game run here; is this player at this screen |
| `phase`, `paused`, `result` | `"lobby"`, `"playing"` or `"ended"` |
| `info.url`, `info.qr`, `info.guests` | the phones' address and code, and the other PCs' address |
| `tell`, `hear`, `announce` | messages of the game's own between screens |

Guests see the picture about a thirtieth of a second plus the network late, and their own moves by the same way. On a LAN that's fine for most games. For a fast one move your own player at once on the guest's side as well, and ease it to what the host says.

## Run it

```bash
node coop/server.mjs --game . --config easycoop.json
```

`--game` is the folder to serve: the build's output with a bundler. Add it to `package.json` as `"party": "..."` if there is one, and to `COOP.md`. It prints the addresses for the big screen, the phones and other PCs. The host is the first tab that opens the game. It has to stay in front: a hidden tab stops, and the game with it. If it's closed or reloaded, the round is over and everyone's back in the lobby. Opened as a plain static page (itch.io) the same game has couch co-op with controllers and two on the keyboard, and no phones or other PCs: a browser can't be a server.
