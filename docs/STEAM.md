# Steam

- **Testing needs two PCs with two Steam accounts that are friends.** One account can't host and join itself.
- **App ID 480** (Valve's test game) works from the first day. Steam then shows "Spacewar" as the game, which is normal. Put your own ID in the config when you have one.
- `steam_appid.txt` is written next to desktop builds, so they work when they aren't started by Steam. Leave it out of the store build.
- Steam's own invite window only exists when Steam started the game. Otherwise the kit's menu lists online friends with an invite button each. For testing with the window, add the build to Steam with "Add a Non-Steam Game".
- Everything goes over Steam's relay, so nobody opens a port and nobody sees another player's address.

`SteamLobbies` runs Steam itself, unless the game had started it already: then it leaves starting, callbacks and shutting down to the game.

**The project uses Steamworks.NET.** Its native library and Facepunch's have the same file name, so both can't be in one build and the installer leaves the kit's Steam part out. Write two classes over Steamworks.NET, with `SteamTransport.cs` and `SteamLobbies.cs` in `unity/com.anj.easycoop.steam/Runtime/` as the pattern: an `ICoopTransport` (`SteamNetworkingSockets.CreateListenSocketP2P`, `ConnectP2P`) and an `ICoopOnlineService` (`SteamMatchmaking`), and set `Coop.OnlineService` to it at startup.

**Another store** (Epic, a relay of your own) is the same two interfaces.
