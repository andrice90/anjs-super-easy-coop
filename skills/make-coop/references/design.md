# What co-op changes in a game

Go through this list for the game you have. Most points are an hour's work and make the difference.

## Everyone gets to play

- **Nobody watches for long.** Someone who's down has to be saved, comes back, or the round is short. With `out`, bring everyone back at the next wave or room.
- **Enemies spread out.** Each goes for the nearest player who's up, and looks again now and then. Not all for the first player.
- **The camera leaves nobody behind.** One screen: it frames everyone. If a level goes one way, hold players at the edge or bring the last one along (`entity.Teleport`), rather than letting one run off.
- **Doors and exits wait** for everyone who's up, or carry everyone through when one goes. If they wait, show who's missing, count only those who are up, and go after some 20 seconds anyway: someone may have put their pad down.
- **Pickups**: health and coins in arenas go to whoever's there, and score counts for all. Things that make a player stronger go to everyone, or there's one each. First come first served starts fights at home.
- **Don't let players hurt each other** unless the game is about that. They also shouldn't block each other in narrow places: put them in a layer that doesn't collide with itself.

## Who's who

- Each player has a colour, the same on the character, the HUD, the lobby and the phone. `tinted` does the character. Add a ring or a name above heads when characters look alike.
- HUD: one small block per player along an edge, in their colour. Not the solo HUD four times.
- An arrow at the edge of the screen for friends who are out of sight (online and split screen), and a clear sign for one who needs help.

## How hard it is

- Two players are more than twice as strong: one draws the enemies and the other shoots. Start with `enemyCount` +35% and `enemyHealth` +60% per extra player.
- Prefer more enemies to tougher ones. Shooting at a sponge isn't more fun with friends.
- Bosses: more health, and something that hits several places at once.
- Damage to players stays as it is.
- Solo is exactly as it was. `Coop.Scale` is 1 for one player.
- If the number of players changes, use the new number from the next wave on, not in the middle of a fight.

## Things that used to belong to one player

| It was | In co-op |
| --- | --- |
| Pause | The host pauses for everyone. A menu opened by one player online doesn't stop the game |
| Cutscenes, dialogue | Everyone sees them. The host skips, or a vote |
| Level-ups with a choice | Everyone chooses at the same time, with a time limit, on their own part of the screen or their phone. The game waits for that one moment |
| Shops, upgrades | One purse for all is simplest, and makes people talk |
| Slow motion, hit-stop | Couch only |
| Save games | The host's. Guests keep nothing, or only what's cosmetic |
| Checkpoints | For the whole party |
| Quest and tutorial texts | Once per screen, and with the right button for each device |
| Achievements | For everyone who's there |

## Phones

- A phone has no feel for where the buttons are. Give it at most four or five, big, and named after what they do.
- Look at the big screen, not the phone: put only what's private or personal on it (own health, hand of cards, own choices).
- Buzz for being hit, picking something up, "your turn": `Coop.Rumble(seat)`, which shakes pads too.
- Numbers on the phone: `seat.View.Stat("HP", 3)` in Unity, on the PC that runs the couch.
- Precise aiming is hard. Help: snap to enemies within some 15 degrees, or aim by itself and leave only the firing.

## People come and go

- Joining a running game takes one press, and gives a fair start: spawn next to a friend, with the usual kit, safe for a second or two.
- Leaving never ends the game for the rest. The kit keeps the seat 25 seconds, then a bot plays. Give the bot something simple and useful to do (on the host: `Coop.Session.BotInput = seat => new CoopInput { MoveX = ..., MoveY = ... }`; for a tap `input.Set(CoopButton.A, held: true, pressed: true)`, and `pressed` only for one frame), like following the nearest friend and hitting what's close.
