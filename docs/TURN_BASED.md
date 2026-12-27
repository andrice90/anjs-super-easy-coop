# Turn-based games

Use this for cards, dice, boards and tactics: `"sync": "turns"` in the config. The whole game is a list of moves. The host puts them in order, every PC applies the same list to the same rules from the same seed, so nothing but the moves has to travel. Late joiners get the seed and the list, and replay it.

The complete example is `unity/com.anj.easycoop/Samples~/TurnBasedDice/DiceRules.cs`: one class, used unchanged by Unity, a console program and the tests.

## What the rules need

1. **A class of plain C#** that holds the whole state. No MonoBehaviour, no scene.
2. **`Commands.Reset`** puts it back to the start of a game for a seed. Take the players from `session.StartSeats`, not from who's here now: a late joiner replays the start.
3. **`Commands.Apply`** makes one move. It also gets `CoopSession.JoinMove` and `LeaveMove` when a player comes or goes. If the one whose turn it was leaves, go on to the next.
4. **The same on every PC.** Chance comes from `CoopRandom` made from the seed. Never `UnityEngine.Random`, the clock, `Dictionary` or `HashSet` order, or floats that decide something.
5. **`Commands.StateHash`** returns a `CoopHash` of everything that matters. PCs that drift apart are then noticed (`DriftFound`) and put right.
6. **After every move, fill in each seat's `View`**: whose turn, the choices, some stats. Phones and `CoopTurnPanel` draw it, and a move only counts when it's one of the choices. For free-form moves set `Commands.Validate` instead.

```csharp
var session = Coop.Session;
session.Commands.Reset += seed => { random = new CoopRandom(seed); /* new game for session.StartSeats */ };
session.Commands.Apply += move => { /* change the state */ };
session.Commands.StateHash = () => new CoopHash().Add(health).Add(turn).Value;

session.Submit(seat, "play", card);       // a player's move, from their own PC
session.SubmitHost("enemyTurn");          // the host's move: enemies, time's up
session.EndGame("VICTORY!");
```

## Drawing

The rules run ahead of the animations. Keep a queue: `Apply` changes the state at once and adds what happened to the queue, and the view plays the queue at its own speed. While `Commands.Replaying` is true, skip the queue and draw the result.

## Turning an existing game into this

- Find every place where a click changes the state. Each becomes a `Submit`, and what it did moves into `Apply`.
- `player` and `enemy` become a list of players and `Current`.
- Decide who acts when: one after the other (simplest), or everyone plans and then it resolves (nobody waits: `SubmitHost("resolve")` when all have moved or the time's up).
- Shared choices (which way to go, which reward) are a vote: `session.OpenVote(title, options, seconds, winner => session.SubmitHost("path", winner))`.
- Bots: `session.BotChoice = seat => index into seat.View.Choices`. Without one they pick at random.
