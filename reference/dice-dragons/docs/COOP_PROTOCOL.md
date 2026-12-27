# Couch co-op: phone protocol

The game (Windows build) hosts the phone page and a WebSocket on the LAN (`CouchServer`, ported from Slap Soccer).
The page is `dice-dragons/Assets/StreamingAssets/Phone/` (`index.html`, `app.js`, `style.css`). A phone is not a
netcode client: it is an input source for a seat the host owns. Plan: `docs/COOP_PLAN.md` §5.

Transport: the page opens `ws://<host>/ws` (same host and port it was served from). Text frames carry JSON.
Binary frames are only the clock ping, unchanged from Slap Soccer: the page sends `[0x02, ...8 bytes of its own
clock as a float64]` (9 bytes, `PingMessage = 2`, `PingBytes = 9`); the server echoes those 9 bytes plus its own
clock (float64, seconds) as 17 bytes. The page uses it for round-trip time and to show a "connection" dot.

All names are upper case on screen (the game's fonts are upper case only). Hero indices: 0 knight, 1 mage, 2 archer.

## Phone to host

| Message | When | Meaning |
| --- | --- | --- |
| `{"t":"hello","token":"…","debug":false}` | on every (re)connect | `token` is random, kept in `localStorage` so a dropped phone gets its seat back |
| `{"t":"profile","name":"…"}` | name screen | first one joins (makes a seat with no hero); later ones rename |
| `{"t":"hero","v":i}` | hero screen | take hero `i` (0-2) if free; `-1` gives it back |
| `{"t":"look","v":i}` | customize screen | colour scheme `i` of your hero (0-3) |
| `{"t":"ready","on":true}` | customize screen DONE | ready in the lobby |
| `{"t":"cap","cmd":"start"}` | lobby, captain only | start the run (needs every seat with a hero) |
| `{"t":"cap","cmd":"addBot"}` | lobby, captain only, `canAddBot` | a bot takes the next free hero |
| `{"t":"cap","cmd":"removeBot"}` | lobby, captain only, `canRemoveBot` | the last bot leaves |
| `{"t":"cap","cmd":"kick","v":id}` | lobby, captain only | remove seat `id` (a bot or another phone) |
| `{"t":"cap","cmd":"pause"}` / `"resume"` | run or fight, captain only | pause / resume the whole game (the TV shows PAUSED) |
| `{"t":"tap"}` | `waitTap` is true (captain only) | the TV is waiting for a click (the title after the intro, the end of the run): this is that click. Only the captain's tap counts. Inside a run nothing waits on the phones: how to play, the Lucky Number and the cards go on by themselves |
| `{"t":"vote","v":i}` | `vote` is open | vote for option `i` (again to change it); the most votes wins, a tie is random |
| `{"t":"toggle","v":d}` | play | select / unselect die `d` (0-4) |
| `{"t":"roll"}` | play, your turn | roll (or roll again) |
| `{"t":"bank"}` | play | bank the hand: an attack, or your hero's ULTIMATE when `huge` is true |
| `{"t":"target","v":e}` | play | aim basic attacks at enemy `e` |
| `{"t":"item"}` | play, `items > 0` | use a Lucky Die (the hand becomes a Lucky Strike) |
| `{"t":"leave"}` | any | give the seat up |

The host ignores anything that does not fit the moment (a bank with nothing picked, a roll mid-animation). The page
should still grey buttons out from the flags below so a tap never feels dropped.

## Host to phone

`{"t":"hello","known":bool, ...}` answers `hello`. When `known`, it also has `name`, `hero`, `look`. Always:
`"heroes":[{"name":"KNIGHT","color":"#ffcc33","looks":["ROYAL","PALADIN","VERDANT","OBSIDIAN"],"moves":["SWORD QUAKE",…]}, …]`.

`{"t":"state", …}` is sent whenever it changes (at most 5 times a second):

```
{"t":"state",
 "phase":"lobby" | "run" | "fight" | "ended",
 "you":3, "name":"ANNA", "hero":0, "look":1, "ready":true, "captain":true,
 "taken":[true,false,false],            // heroes other seats have
 "roster":[{"id":3,"name":"ANNA","hero":0,"look":1,"here":true,"ready":true,"captain":true,"bot":false}, …],
 "canStart":true,                       // captain may send cap start now
 "canAddBot":true, "canRemoveBot":false, // captain lobby controls
 "paused":false,                        // the game is paused (captain: RESUME; others: PAUSED BY <captain>)
 "waitTap":false,                       // the TV waits for the captain's click (only ever true for the captain)
 "waitWho":"ANNA",                      // who the TV waits for, for everyone else's waiting screen ("" for none)
 "vote":null | {"kind":"difficulty"|"shop", "title":"CHOOSE THE DIFFICULTY",
         "options":[{"name":"EASY","blurb":"EXPERIENCE THE STORY","color":"#5ad05a","votes":1,"off":false}, …],
         "mine":-1, "voted":2, "voters":3},   // mine: your vote (-1 none); off: can't be picked (sold out)
 "banner":"FOREST: FIGHT 2",            // one line for the waiting screen ("" for none)
 "result":"won" | "lost" | ""}          // with phase "ended"
```

`{"t":"hand", …}` is sent during a fight whenever the seat's hand, meter, the pool or the enemies change:

```
{"t":"hand",
 "faces":[1,5,3,3,3], "kept":[f,f,f,f,f], "sel":[f,t,t,t,t], "pick":[t,t,t,t,t],  // pick = may be tapped now
 "pinned":[f,f,f,f,t],                  // a die stabbed out of play (grey, not tappable)
 "phase":"ready" | "choosing" | "farkled" | "lucky" | "locked",
 "points":350, "combo":"THREE 3S", "tier":1,      // tier 0 none, 1 basic, 2 advanced (glow gold)
 "canRoll":true, "canBank":true, "odds":34,       // odds: % chance the next roll is NO DICE (-1 hide)
 "huge":false, "hugeName":"SWORD QUAKE", "attack":35,   // bank shows ULTIMATE: SWORD QUAKE! when huge, else ATTACK 35
 "meter":120, "meterMax":600,           // your own ULTIMATE meter
 "pool":84, "poolMax":120,              // the party's shared health
 "target":0,
 "enemies":[{"name":"SLIME","hp":12,"max":30,"alive":true,"big":false}],
 "turn":true,                           // it's your turn (true turn-based combat, Andrew Nov 13)
 "turnName":"ANNA", "turnHero":0,        // whose turn it is (yours or someone else's)
 "turnId":7,                            // counts up each time a turn starts: blink YOUR TURN when it changes to yours
 "items":1,                             // Lucky Dice
 "roll":17, "rolled":[t,t,f,f,f],       // roll counts up on each roll: tumble the dice in "rolled", land on "faces"
 "busy":"",                             // e.g. "HUGE PLAY: MAGE!" while someone's big move has the TV
 "event":"" | "farkle" | "hot" | "huge" | "toolate" | "hit" | "turn",   // one-shot, with "eventId" counting up
 "eventId":4}
```

`{"t":"buzz","p":[40,30,45]}`: `navigator.vibrate` pattern (Android only; iOS has no vibrate on plain http).
`{"t":"closed"}`: the game shut the server down. `{"t":"kicked"}`: the TV removed this phone.

## Turns (Andrew, Nov 13: true turn-based)

Combat is turn-based: each player in turn rolls and banks (or busts on NO DICE), then the enemies act, then the next
round. Only the player whose turn it is can roll, pick and bank (`turn:true`, `canRoll` / `canBank`). When it becomes
your turn (`turnId` changes and `turn` is true, also `event:"turn"`) and the player hasn't touched the screen for 3
seconds since, the whole phone screen blinks a few times with YOUR TURN (Juice 3; it must be impossible to miss from
the sofa) and buzzes, once per turn. A player already tapping gets no blink. When it isn't, the tray is greyed and
says whose turn it is (`turnName`), and your dice wait for your turn. The Lucky Die (`items`) is shared: anyone can
use it on their turn, and the first one to use it uses it up for everyone. A Lucky Strike (`phase:"lucky"`, from the
Lucky Number or a Lucky Die) fires by itself a moment later, as it does solo; a bust (`farkled`) passes the turn by
itself. Neither waits for a tap.

A phone that hears no clock reply for 4 seconds (an iPhone that locked keeps a dead socket "open") drops the link and
dials again with its token; the host gives it its seat back. While a phone is away, a bot plays its turns.

## Votes (Andrew, Nov 13)

In multiplayer, the difficulty and each shop are a vote: `state.vote` opens a vote screen with one big button per
option (name, blurb, colour, the live vote count, your pick highlighted). Tapping sends `{"t":"vote","v":i}`; tapping
another changes the vote. `voted / voters` shows how many have voted. When everyone has voted, the TV takes the most
voted option (a tie is picked at random) and the vote closes (`vote:null`). The shop's options include LEAVE.

## Phone screens

connecting → name → pick your hero (taken ones greyed) → customize your hero (look carousel, DONE) → lobby (roster,
START for the captain) → play (the dice tray) ↔ waiting (between fights: the banner and a big TAP TO CONTINUE when
`waitTap`) → ended (won / lost, back to the lobby when the host says `phase:"lobby"`).

The play screen is the dice tray: five big dice to tap, ROLL and BANK, points, combo and the tier glow, the odds,
your ULTIMATE meter, the party's health, the enemy list as targets with their attack timers, the item button,
"ULTIMATE READY: SWORD QUAKE!" when `huge`. Dice tumble on `roll` changes and land on `faces`. Juice on the phone
stays 1-3; the show is on the TV.

## Dice art on the phone

`dice.png` (in the Phone folder) is the game's own dice sheet: 16x16 cells, 6 columns (faces 1-6), rows top to
bottom `face` (white), `kept` (gold, banked earlier this hand), `tumble` (6 tumbling frames), `dead` (grey, cracked:
NO DICE). Draw it scaled by a whole number with `image-rendering: pixelated`. The roll copies the TV tray
(`CombatHud.PlayRoll`): each rolled die shows tumble frames (start frame 2 x slot, next frame every 0.05 s) on a
sine hop a quarter of a die high; they land one after another at 0.30 s + 0.05 s x order (0.55 s in all), each with
a one-pixel settle dip for 0.05 s. A picked die sits 4/32 of a die higher. NO DICE (`PlayFarkle`): the live dice turn
`dead`, shake one pixel left/right every 0.035 s for 0.22 s, then drop 2/32 of a die.

## Nov 14 additions (couch playtest 3)

- **Hands:** the host re-sends the phone's hand whenever the phase changes, and the phone keeps a `hand` that arrives
  while its last `state` still says `run` (the fight's first hand can beat the `fight` state).
- **Lucky Strike** waits for the player: in phase `lucky` with `canBank`, the phone's bank button reads LUCKY STRIKE!
  and sends `bank`.
- **Drop in:** a phone may `profile` during a run (only a full party is refused). Until its hero is in the band,
  `state.inBand` is false and it may send `hero`, `look` and `ready` as in the lobby; `ready` asks to drop in at the
  next turn break. `state.running` is true during a run. Roster rows carry `joining`.
- **Drop out:** `leave` during a run marks the seat gone; the hero ascends out on the TV and the seat goes when the
  fight ends. Only the captain pauses; everyone else shows LEAVE (with a confirm).
- **Captain (`cap`) commands:** `addBot`, `removeBot` and `kick` also work while the run is paused (the pause menu's
  LOBBY); new: `mainMenu`, `quit` (both only while paused), `music` and `sfx` with `v` 0..100 (the TV's volumes).
  `state` carries `music`, `sfx` (0..100) and `canQuit`.

## Nov 14 additions (couch playtest 4)

- **Emotes:** `{"t":"emote","v":0..4}` (Zz, !, angry, HAHA, heart: Kenney's emotes, `Phone/emotes/`), sent on the
  press. The phone shows the five buttons in ROLL/BANK's place while it isn't its turn. The TV shows one sign at a
  time over the hero for 2 s. Online the same goes as `dd.emote` (client to host, host to every client), outside the
  command stream. Every waiting player (2+, no bots, not the turn's player) holding up the same emote within 2 s fires
  FRIENDSHIP once a run: the host stamps `CoopCommandKind.Friendship` (appended; hero = the turn's player, arg = the
  emoters' party bits).
- **Goodbye:** `{"t":"closed","again":true}` when the TV goes back to its menu or closes: the phone returns to its
  connecting page, keeps dialling, and rejoins the next couch game under its name (straight to the hero pick).
  `closed` without `again` still ends the page.
