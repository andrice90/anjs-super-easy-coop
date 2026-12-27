# How it fits together

```
keyboard, pads ─┐                                   ┌─ TcpTransport (LAN)
phones ─ CouchHost ─ seats ─ CoopSession ─ ICoopTransport
bots ───────────┘        │                          └─ SteamTransport
                         ├─ CoopWorld: things that move (real-time)
                         └─ CommandStream: moves in order (turn-based)
```

- **A seat is a player**, whatever they hold. The game reads `seat.Input` and never a device, so the same code serves a keyboard, five pads, a phone and a friend on another PC.
- **A phone is an input device, not a network client.** The PC runs a small web server, the phone opens a page. Nothing is installed.
- **One PC is the host.** It decides everything shared: enemies, damage, loot, doors, waves. Solo and couch play are a host with nobody connected, so there's one code path.
- **Each PC runs its own players**, so they answer at once with no prediction or rollback. That's right for co-op, where players trust each other. It isn't cheat-proof, and players who shove each other or fight over one physics object will notice the delay. A competitive game needs something else.
- **Real-time**: the owner sends a thing's position about 30 times a second, others draw it a moment in the past so it's smooth. Values (health, open, team) are set by the host, sent once and kept for late joiners.
- **Turn-based**: only moves travel. Every PC runs the same rules from the same seed ([TURN_BASED.md](TURN_BASED.md)).

| Part | Files |
| --- | --- |
| The core: seats, session, LAN, phones, turn order, party rules. Plain C#, no engine | `unity/com.anj.easycoop/Runtime/Core/` |
| Unity: devices, spawning, following, health, cameras, menu | `unity/com.anj.easycoop/Runtime/Unity/` |
| Steam for Unity: its own package, installed only when it's wanted | `unity/com.anj.easycoop.steam/` |
| The phone page | `phone/` |
| Browser games: the same rules in JavaScript, and the server | `web/` |
| Formats | [PROTOCOL.md](PROTOCOL.md), [PHONE_PROTOCOL.md](PHONE_PROTOCOL.md) |
