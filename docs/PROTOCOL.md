# Between PCs

Binary messages, little-endian, over an `ICoopTransport`: TCP on the LAN (port 47770, then up to 10 further), Steam's relay online. A string is a length and UTF-8 (`Wire.cs`). The first byte is the kind. The layouts are in `CoopSession.Net.cs`: this is what they're for.

A client sends **Hello** (the kit's format version, `gameId`, `protocol`, its secret token) and gets **Welcome** (its number, the host's clock) or **Reject** with a reason. Then the host sends the seats and the running game.

| Message | From | For |
| --- | --- | --- |
| SeatRequest, SeatEdit | client | Sit down; change name, colour, character, ready; leave |
| Roster | host | Every seat, whenever one changes |
| Phase | host | Lobby, playing, ended, paused, seed, who started |
| Input | client | A local player's controls, unreliable. For host-run players and gates |
| Move, Stamped | client, host | Turn-based: a wish, and the host's numbered move |
| Hash, Resync | host, client | Turn-based: the state's hash; "I differ, send it all again" |
| Spawn, Despawn, Value, Teleport | host | Real-time: shared things |
| Poses | both | Where things are, about 30 a second, unreliable, at most 1000 bytes each |
| Ask, Shout | client, both | A wish for the host about a thing; something that happened to it |
| Game | both | The game's own messages (`On`, `Tell`, `Announce`) |
| Vote, Emote, Arrived, Ping, Pong | both | Votes, emotes, "my scene is up", the shared clock |

The host checks that a PC only speaks for its own seats and only moves its own things. A malformed message drops that PC.

LAN games are found by a UDP broadcast once a second on port 47771, with `gameId` and `protocol` in it. Networks that block broadcast still take the address by hand.
