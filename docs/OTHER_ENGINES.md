# Without Unity

What each engine gets. "Untested" means that nobody has built a game with it yet: the pieces are tested, the wiring in that engine isn't.

| Engine | Phones, controllers | LAN | Steam | |
| --- | --- | --- | --- | --- |
| Browser (canvas, Three, Phaser, Pixi...) | yes | yes, guests watch what the host shares | no | `web/`, tested. See `skills/make-coop/references/web.md` |
| C# without Unity (MonoGame, FNA, Stride, console) | phones yes, read pads yourself | yes | write a transport | `examples/dice-party-dotnet`, tested as a console program |
| Godot with C# | as above | as above | write a transport | The core is plain C# for .NET. Untested |
| Godot with GDScript, Unreal, GameMaker, LÖVE, others | the page is ready, the server is yours to write | use the engine's own | use the engine's own | Untested |

## C#

`tools/coop.py install` puts the core's source in `coop/Core` (the project compiles it with the rest) and the page in `coop/Phone`. Copy that folder next to the build:

```xml
<ItemGroup><None Include="coop/Phone/**" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>
```

```csharp
var session = new CoopSession(CoopConfig.Parse(File.ReadAllText("easycoop.json")), peerToken: savedRandomText);
session.OpenCouch("coop/Phone");                          // phones: show session.Couch.Url and its QR code
session.HostOnline(TcpTransport.Host(), out string error); // LAN
var seat = session.Join(SeatSource.Pad, "pad:0");         // someone pressed A on a pad

// every frame
seat.Controls.Feed(new CoopInput { MoveX = x, MoveY = y });  // each device at this PC
session.Tick(secondsSinceStart);
if (session.Phase == CoopPhase.Playing && !session.Paused)
    foreach (var s in session.Seats.All)
        if (s.Playing && session.IsLocal(s)) MovePlayer(s, s.Input);
```

`session.GameStarted`, `PlayerIn`, `PlayerOut` and `GameEnded` drive the game. Shared things are in `session.World`: the host calls `Spawn`, `Set` and `Despawn`, whoever owns a thing calls `thing.Move(pose)` each frame, and everyone else draws `thing.Smoothed(session.HostTime)`. `CoopEntity.cs` and `CoopWorldView.cs` show the same thing done for Unity, and are the pattern for another engine.

## Everything else

The page only needs a web server with a WebSocket, on the PC that runs the game. In this order:

1. **Seats**: a list of players with a source, a colour and their controls. Turn "the player" into "the players", each reading their own seat. Several pads work now.
2. **Phones**: serve `coop/Phone` and speak [PHONE_PROTOCOL.md](PHONE_PROTOCOL.md). `web/server.mjs` with `web/session.js` is the smallest complete server to copy from. If the engine can't serve HTTP, run that server next to the game and connect to `/screen` as a screen (`web/coop.js` shows how).
3. **Other PCs**: use the engine's own multiplayer (Godot's `MultiplayerSpawner` and `MultiplayerSynchronizer`, Unreal's replication) with the rules of [ARCHITECTURE.md](ARCHITECTURE.md): the host decides, each PC runs its own players.
