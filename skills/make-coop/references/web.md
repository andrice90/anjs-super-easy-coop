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
coop.on("leave", seat => { if (coop.isHost) delete world.players[seat.id]; });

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
4. **Enemies** go for the nearest player who's up. The game ends when nobody is: `coop.end("GAME OVER")`.
5. **The game's own start key and title** go: the lobby starts it.
6. **`coop.scale("enemies")`** for counts and health.
7. **Extras**: `coop.view(seat, { title, stats: [["HEALTH", 3]] })` on their phone, `coop.buzz(seat, 60)`, `coop.botInput = seat => ({ moveX, moveY, held: ["A"] })`. For turn-based games `choices` in the view and `coop.on("chose", (seat, k, a, b) => ...)`.

Guests see the picture about a thirtieth of a second plus the network late, and their own moves by the same way. On a LAN that's fine for most games. For a fast one move your own player at once on the guest's side as well, and ease it to what the host says.

## Run it

```bash
node coop/server.mjs --game . --config easycoop.json
```

`--game` is the folder to serve: the build's output with a bundler. Add it to `package.json` as `"party": "..."`. It prints the addresses for the big screen, the phones and other PCs. Opened as a plain static page (itch.io) the same game has couch co-op with controllers and two on the keyboard, and no phones or other PCs: a browser can't be a server.
