# Dice Dragons Phase 2: 3-player co-op plan

Status: **built to a testable state on the `coop` branch (Nov 13)**: steps 1-5 below, minus the balance sim and the per-player shop. Phone protocol: `docs/COOP_PROTOCOL.md`; notes in `MEMORY.md` (Co-op). This is **Phase 2**, after the WebGL game jam entry (Phase 1, due Sat Nov 14).
The jam build stays single player and nothing here changes it.

## 0. Andrew's decisions (Nov 12)

- **Up to 3 players.** Each player **picks a hero at the start of the run** (one each, no duplicates).
- **One shared health pool** for the whole party. **No downed players**: the party loses together when the pool empties.
- **Asynchronous play, no waiting.** Every player rolls their own dice whenever they like, and a banked hand
  **attacks straight away**. Nobody waits for anyone to finish planning.
- **Huge Plays are character specific**: a player's Huge Play is their own hero's next big move (no card pick).
- **Ultimates no longer clear a fight in multiplayer**, and enemy health scales up so more attacks are needed.
- **Two ways to play together, the Slap Soccer setup:** couch co-op with **phones as controllers**, with its own TV
  UI, and **internet co-op through Steam lobbies.**
- A **mini 5-dice strip above each hero** shows how that player is playing their dice (rolls, picks, banks) live.
- **Port as much of Slap Soccer's couch and Steam code as possible**: it's working well in testing (§5, §6).
- **Each player has their own Huge Play meter.**
- **Solo stays the whole party**: one player, the band of three sharing one hand, picking a Huge Play card as now.
- **In co-op, enemies attack on a timer**, so the pressure stays on to play your dice.

## 1. What this changes in the project rules

These need Andrew's OK to be written into `CLAUDE.md` when the work starts:

- **"Combat always goes planning → resolution"** becomes **"every bank resolves at once"** (§2). Solo plays the same
  as today through the same code path (a party of 1 whose enemy clock is 1 bank).
- **"WebGL first: no threads, no Steam, no file IO"** splits by platform. The phone server needs sockets and threads,
  and Steam needs a desktop build. So: **co-op is the Windows build only**; WebGL stays the solo browser build.
  Co-op code sits behind `UNITY_STANDALONE` (and a `DD_STEAM` define) so the WebGL build never compiles it.
- **"Slap Soccer is inspiration, reimplement its ideas, don't copy its code"** is a jam rule, so it covers the jam
  build only. For Phase 2 Andrew wants **as much of Slap Soccer's code ported as possible** (it's his own code). The
  `CLAUDE.md` line should say "jam build only" when Phase 2 starts. Ported code goes in `Assets/_Game/` under the
  `DiceDragons` namespace like everything else, and Facepunch.Steamworks (MIT) gets a line in the credits table.
- "One seeded RNG per run" can stay: the host applies every command in one order (§6), so one stream still works.
  Seed codes stop reproducing a co-op run exactly (timing changes the order), which is fine.

## 2. The async turn (core, pure C#)

Today `Combat` collects every hero's plan and resolves them together. Co-op replaces that with:

- **`Combat.Bank(hero, action, target, move)`** resolves that hero's action **immediately** and returns its events.
  The hero's hand resets and they can roll again at once.
- **The enemy timer (Andrew: attacks on a timer keep the pressure on).** In co-op there's no turn boundary; each
  enemy attacks when its own timer runs out, then the timer restarts with its next intent.
  - The timer is data: `EnemyMove.windupSeconds` per move (a big hit winds up longer), scaled by a `CoopScaling`
    factor per party size. Starting point: about 8 s for a normal attack, 12 s for a big one.
  - Each enemy's intent shows the timer as a draining bar (Juice 1), turning red and shaking in the last 2 s (Juice 3),
    so players see the hit coming and push for a Huge Play first.
  - Enemies are staggered at the start of a fight, so they don't all hit at once.
  - **The timer pauses** while a Huge Play has the screen, during the enemy's own attack, during intros, and when the
    game is paused. It counts real (unscaled) time, so hit-stop doesn't stretch it.
  - **Core stays clock-free**: `Combat` gets `Combat.EnemyAct(enemy)` and the timers live in the director (or a small
    `EnemyClock` class in Core that is ticked with seconds, so tests can drive it). Online, only the host's clock counts:
    it puts an `enemyAct` command into the same ordered stream as the players' taps (§6).
  - **Solo is not on a timer**: bank → attack → enemies act, exactly as today (solo is the whole party, turn-based).
  - **[Suggestion]** a Farkle also knocks a second or two off every enemy's timer, so busting still stings when nobody
    waits on you.
- **Shared health pool**: `Combat.PartyHp` / `PartyMaxHp` replace per-hero HP. Enemies still pick a random hero to
  swing at (for the animation), but the damage comes off the pool. Block (the Boomerang Shield) protects the pool.
  Pool at 0 → `Lost`.
- **Huge Play per hero.** `HugePlayReady(hero)` as today (Hot Dice or an advanced combo, the Lucky Number, or a full
  meter). Banking it casts **that hero's** next big move from their rotation (`nextMove[hero]`).
- **Each player has their own Huge Play meter** (Andrew). It fills from that player's own banks, so nobody uses up
  someone else's full meter. `Combat.Charge` becomes per hero (`HeroState.Charge`); solo keeps one meter for the band.
  This also removes today's double-spend risk (`spendCharge` is one bool for the whole fight).
- Victory is decided at the bank that kills the last enemy; later banks are rejected (the phone shows "TOO LATE!").
- Banks are **applied in the order the host receives them**. That order is the only source of truth (§6).

## 3. Scaling (all data)

A `CoopScaling` table in `DiceTuning`, one row per party size. Solo's row is all 1.0 and "ultimate clears: yes",
so solo balance doesn't move.

| Number | 1 player | 2 players | 3 players | Why |
| --- | --- | --- | --- | --- |
| Enemy max HP | 1.0 | 2.0 | 3.0 | N players deal about N times the damage in the same time |
| Enemy timer (x `windupSeconds`) | turn-based | 1.0 | 1.0 | The time pressure; tune so a hand takes about one timer |
| Party health pool | 1.0 | 1.3 | 1.6 | Fights last a little longer with more enemy health |
| Enemy damage | 1.0 | 1.0 | 1.0 | The timer sets the pace of incoming damage; tune the pool first |
| Ultimate on a normal enemy | clears it | 0.55 of max HP | 0.4 of max HP | Andrew: ultimates no longer clear everything |
| Ultimate on a boss (`ultimateShare` x) | 1.0 | 0.55 | 0.4 | N heroes earn Huge Plays about N times as often |
| Huge Play meter size (per hero) | 1.0 | 1.0 | 1.0 | Each hero fills their own |
| Gold | 1.0 | 1.5 | 2.0 | Three heroes to dress |

The ultimates still add their points bonus (`ultimateBonusDivisor`) on top of the share. All numbers are starting
points. They get tuned with a **balance sim** (§8 step 1): bots play a few hundred seeded fights per party size and it
reports banks per fight, Huge Plays per fight and pool lost, compared to solo. For co-op the sim gives each bot a
"seconds per roll" so the enemy timer can be simulated too.

## 4. Presentation (TV and PC)

- **Action queue.** The core resolves a bank at once, but the screen plays events in arrival order from a queue.
  Players keep rolling while it plays. HUD numbers follow the queue (as `CombatDirector` already does with its
  `enemyHp` copy), not the core.
  - Basic attacks are short (Juice 4) and may overlap a little when several land together.
  - **A Huge Play takes over the TV** at full length. Other players can keep rolling and banking; their attacks wait
    in the queue and play after it. Their phones say "HUGE PLAY: KNIGHT!".
  - The enemy turn plays when it comes up in the queue.
- **Mini dice strip above each hero** (Andrew's idea). 5 dice about 5 px, about 29 px wide, in the player's colour,
  mirroring that player's hand live:
  - roll: the unkept dice tumble and land (3 low-fps frames); select: the die hops 1 px and glows gold;
  - a tiny points number under it, pulsing on a combo;
  - pushing your luck: the strip shakes a little more with each reroll on few dice;
  - bank: the dice fly at the enemy as the attack starts; Farkle: grey and a puff; Hot Dice: all five flash orange.
  - Juice 1-2 for roll and select (seen constantly), 3-4 for Hot Dice and Farkle.
  - **On the couch TV the strips are the main dice view** (the full trays are on the phones). In Steam co-op each PC
    shows its own full tray at the bottom and strips for the others.
- **Party health bar**: one pool bar (today's bar, bigger), with a hit flash showing which hero took the swing.
- **Enemy timer bars** under each intent (§2).
- **A Huge Play meter per hero**, drawn as a small bar under that hero's mini dice strip (with the solo meter's shake,
  smoke and arcs as it fills, scaled down: Juice 1 empty to 4 full, since three of them are on screen).
- Phone players' names over their heroes (from the phone's name screen).

## 5. Couch co-op with phones (Slap Soccer's setup)

How Slap Soccer does it, and what Dice Dragons takes from it:

- **The game hosts a small web server on the LAN** (`CouchServer`: `TcpListener`, a hand-written WebSocket, tries
  ports 80, 8080, 8000, 8888). It serves a plain HTML/JS/CSS phone page from `StreamingAssets/Phone/`. No relay, no
  service, no cost. Socket work stays on background threads; messages reach the main thread through a queue.
- **A phone is not a netcode client.** It's an input source for a seat the host owns, like a bot. That suits Dice
  Dragons even better than Slap Soccer: a phone only sends a handful of taps per turn.
- **Join:** the TV shows a **SCAN TO JOIN** card with a QR code for `http://<lan-ip>:<port>` (Slap Soccer's own QR
  encoder) plus the typed address (and an mDNS name like `dice.local` as an extra). The phone keeps a token in
  `localStorage`, so a dropped phone reconnects to the same seat.
- **Phone to host** (JSON, low rate): `hello` (token, name), `hero` (pick), `look` (colour scheme), `toggle i`,
  `roll`, `takeAll`, `bank`, `target i`, `leave`, ping.
- **Host to phone** (JSON on change): the hand (faces, kept, selected, phase, points, tier, can-roll, can-bank), roll
  results to animate, your meter, the party pool, whose Huge Play is on, lobby state, `buzz` patterns.
- **The phone screens:** connecting → name → **pick your hero** (taken heroes greyed out) → **dress your hero** (colour
  scheme; later shop cosmetics) → lobby → **play** → ended.
- **The phone play screen is the dice tray:** 5 big dice to tap, ROLL, TAKE ALL and BANK, points and the tier glow,
  your Huge Play meter, the target picker, and "HUGE PLAY READY: SWORD QUAKE!" when it lights. The dice tumble on the
  phone and land on the faces the host's RNG chose. Haptics (Android only): Farkle, Hot Dice, Huge Play, the party
  taking a hit. Juice on the phone stays low (1-3); the show is on the TV.
- **The TV in couch mode:** title → **couch lobby** (QR card, three hero slots filling as phones pick, names, a START
  button for the host or the first phone, "PLAY ON THIS PC" so the PC can take a seat with mouse and keyboard) → the
  run, with mini strips as the dice view.
- **Gotchas Slap Soccer already hit:** Windows Firewall or a "Public" network blocks phones (show a hint on the join
  card); guest Wi-Fi with client isolation can't work without a relay; no HTTPS means no Wake Lock and no iOS
  vibrate; check the WebSocket `Origin` against `Host`; `Uri.Authority` drops `:80`; rebuilding buttons under a
  finger loses the tap.
- **Social Creativity:** dressing your hero on your own phone and seeing it on the TV is the moment co-op adds. Later
  shop cosmetics, painted dice (shown on the strips) and a name for the band fit the phone screens.
- **What gets ported from Slap Soccer** (project at `D:\game-dev\projects\slap-soccer\slap-soccer`, scripts under
  `Assets\_Game\Scripts\Runtime\Net\`; history and gotchas in its `docs\COUCH_PLAN.md` and `docs\DEVLOG.md`):

  | Slap Soccer piece | Port | Change for Dice Dragons |
  | --- | --- | --- |
  | `Couch\CouchServer.cs` (HTTP and WebSocket on `TcpListener`, port fallback, Origin check, send thread) | As is | Namespace, phone folder path |
  | `Couch\QrCode.cs` (QR encoder to `Texture2D`) | As is | Drawn into the 320x180 HUD, point-sampled |
  | `Couch\CouchNameResponder.cs` (mDNS name) | As is | `dice.local` |
  | `Couch\CouchDirector.cs` (join, reconnect token, leave, grace periods, captain, state push, `buzz`) | Most of it | New messages: dice commands in, hand state out |
  | `LobbyManager.cs` phone seats (`IsPhone`, `AddPhone` / `RemovePhone`, `PhoneIdBase`) | The pattern | Seats map to heroes, not teams; 3 at most |
  | Phone page `StreamingAssets\Phone\` (`index.html`, `app.js`, `style.css`) | The shell | Keep connection, token, ping and clock sync, name, customise carousel, lobby, buzz; replace the play screen with the dice tray; Dice Dragons fonts and colours |
  | TV join card and couch roster (`SlapNetworkSession.DrawCouchJoinCard`, roster, PLAY ON THIS PC) | The layout | Rebuilt in the game's HUD style, not IMGUI |
  | `Couch\PhoneControl.cs`, `PhoneInput.cs` (touchpad movement and swings) | No | Dice need taps, not a touchpad |

## 6. Internet co-op with Steam (Slap Soccer's setup)

- **Facepunch.Steamworks** (MIT; add the licence to the credits table), Windows x64, Mono. App ID 480 (Spacewar) for
  testing, with lobbies filtered by a `game` key since 480 is shared. A real Dice Dragons Steam app (Steam Direct fee)
  is needed to ship.
- **Lobbies** like Slap Soccer's `SteamSession`: HOST STEAM LOBBY, INVITE FRIENDS through the overlay, Join Game from
  rich presence (`+connect_lobby`, including a cold start), a friends list, and a protocol version in the lobby data so
  mismatched builds can't join.
- **What gets ported from Slap Soccer:** `Net\SteamSession.cs` (lobbies, invites, rich presence, friends list,
  protocol version, cold start from `+connect_lobby`) and `Net\FacepunchTransport.cs` (NGO transport over Steam
  Networking Sockets relay, lobby-member-only connections) almost as they are; the Facepunch DLLs from
  `Assets\Plugins\Facepunch.Steamworks\`; `steam_appid.txt` and the build step that copies it; Netcode for
  GameObjects 2.13 and Unity Transport 2.7 (Unity Transport also gives LAN play); the connect and approval flow from
  `SlapNetworkSession` (host = StartHost then open the lobby; join = JoinLobby, owner's Steam ID, StartClient); the
  lobby screen layouts (rebuilt in the HUD style, not IMGUI).
- **Netcode: Slap Soccer's stack, used more lightly.** Slap Soccer syncs physics with NetworkObjects. Dice Dragons only
  needs taps and a log, so it keeps NGO and the transport for connections, but sends **host-ordered commands** as NGO
  custom (named) messages, with no NetworkObjects in combat:
  - Every peer, phone and local player sends commands (`toggle`, `roll`, `bank`...) to the host. The host's enemy
    timers add `enemyAct` commands to the same stream.
  - The host stamps each command with a sequence number and broadcasts the ordered stream.
  - Every PC runs the same `Combat` with the same seed and applies the stream in order, so all of them reach the same
    dice and the same state, and play the same event queue. Bandwidth is a few bytes per tap.
  - A hash of the combat state every few commands catches a desync; the host can resend a full snapshot.
  - Joining mid-run: the host sends a snapshot (run state plus combat state) instead of the history.
- **Phones and Steam mix for free** in this model: a phone is just another command source at the host. So a host with
  two phones on the couch can invite one friend over Steam. Slap Soccer's design allows this too (phones replicate like
  bots) but never exposed it; here it falls out of the seat model.
- **Gotchas Slap Soccer recorded:** set NGO's MTU only after StartHost (a player build throws otherwise); one Steam
  account can't host and join itself, so test over LAN or with two accounts; `lobby.GetData` is stale outside the
  lobby, so request the data again; filter app 480 lobbies on the `game` key; smoke-test every build by reading
  `Player.log`.
- A dropped Steam player's seat is taken by the bot (the autoplay policy) until they rejoin.

## 7. One seat model for everything

All inputs feed one interface, so the director never knows where a seat's input comes from:

| Seat source | Where it lives |
| --- | --- |
| Local mouse and keyboard | Today's `CombatHud` events, now per seat |
| Phone | `CouchServer` → command queue |
| Steam peer | Steam socket → command queue |
| Bot | `HandBot` (the `-autoplay` policy moved into Core) |

Run start becomes: pick a mode (Solo, Couch, Steam) → lobby → each seat picks a hero → run. **Solo is the whole party**
(Andrew): no hero pick, the band of three shares one hand, one meter, and picks a Huge Play card, turn-based as today.

## 8. Steps

Phase 2 runs in these steps. Each one ends with a build that still plays solo exactly as before.

1. **Core, about 1-2 evenings.** `Bank()`, `EnemyAct()` and the `EnemyClock` timers, the shared pool, `CoopScaling`,
   per-hero meters, ultimates as a share in co-op, `HandBot` in Core, edit-mode tests (banks in any order, timers and
   pauses, pool loss, solo behaving as today, the same command stream giving the same state twice) and the balance sim.
2. **Presentation, about 2 evenings.** The action queue, mini dice strips, per-hero meters, the pool bar, enemy timer
   bars, per-hero Huge Plays. Test with `-autoplay` running three bot seats; check screenshots, no play mode.
3. **Seats and the desktop build, 1 evening.** The seat interface, mode select, hero pick, `UNITY_STANDALONE` /
   `DD_STEAM` guards, a Windows co-op build next to the WebGL solo build.
4. **Couch, about 2 evenings (ported).** Port `CouchServer`, `QrCode`, `CouchNameResponder` and most of
   `CouchDirector`; take Slap Soccer's phone page shell and write the dice tray play screen, hero pick and dress screens;
   the TV lobby and join card; haptics; reconnect.
5. **Steam, about 2 evenings (ported).** Port `SteamSession`, `FacepunchTransport`, the Facepunch DLLs, NGO and Unity
   Transport, and the connect flow; then the command stream as named messages, snapshots for joining, the desync check,
   mixed phone and Steam seats.
6. **Run flow.** Shop per player on phones (shared gold, each dresses their own hero), save and continue (party, heroes,
   pool), the run start intro with each hero's cut-in in turn.

## 9. Juice levels for the new pieces

| Piece | Juice |
| --- | --- |
| Mini dice roll and select | 1-2 |
| Mini dice Hot Dice and Farkle | 3-4 |
| Basic attack in co-op | 4 (as solo) |
| A Huge Play | as solo (8-10), one at a time |
| Phone tray | 1-3 |
| Couch lobby: a hero slot filling as a phone joins | 3 |
| Enemy timer bar draining / last 2 s | 1 / 3 |
| Per-hero Huge Play meter | 1 empty to 4 full |

## 10. Still open

- Enemy timer lengths (start: about 8 s for an attack, 12 s for a big one) and whether a Farkle shortens them
  ([Suggestion], §2). Tune with the sim and a couch playtest.
- Team Combos when two Huge Plays land close together (GDD §0.2 table): later, not decided.

Settled Nov 12: port Slap Soccer's code (§1, §5, §6); one meter per player; solo is the whole party; enemies on a
timer in co-op.
