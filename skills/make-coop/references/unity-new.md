# Unity: a new game

Co-op from the first day is much less work than later. The design is the same as in [unity-retrofit.md](unity-retrofit.md), so read its tables 3 to 7 for the calls. This is the order for a new project.

1. **Start from the sample that's closest.** `KIT/unity/com.anj.easycoop/Samples~/RealtimeOrbRush` is a whole real-time game in three short scripts: players, enemies, pickups, revive, winning and losing. `TurnBasedDice` is the turn-based one. Read it, then write the user's game in its shape. Don't leave the sample in the project.
2. **Two scenes**: `Title` (nearly empty: the kit's menu is on top of it) and `Game`, both in the build settings. Put them in the config as `scenes.lobby` and `scenes.game`.
3. **The player's prefab**: `CoopEntity`, `CoopHealth` if it can be hurt, one controller in `ownerOnly` that reads `me.Input`. Name it in the config. Put a `CoopSpawnPoint` per player in `Game`.
4. **One script runs the game**, on the host: it starts on `Coop.GameReady`, makes enemies with `Coop.Spawn`, sizes waves with `Coop.Scale`, and ends with `Coop.Session.EndGame("...")`.
5. **The camera**: `CoopCamera`, or `CoopSplitScreen`.
6. **Test with two players from the first hour.** Add a second pad, or use the arrows and right Ctrl. Add the second copy over LAN ([testing.md](testing.md)) as soon as something moves.

Rules for every later feature, worth writing in the project's CLAUDE.md or AGENTS.md so other sessions keep to them:

```markdown
## Co-op (ANJ's Super Easy Co-op, see COOP.md)
- Gameplay reads `GetComponent<CoopEntity>().Input`, never a device.
- Never "the player": `Coop.Players`, `Coop.PlayerOf(seat)`, `Coop.NearestPlayer(position)`.
- Shared things are made with `Coop.Spawn` and removed with `Coop.Despawn`, by the host only. Effects are local.
- The host decides damage, loot, doors, waves and the end. Other PCs `Ask`.
- Values that everyone sees go through `entity.Set`. Things that happen go through `entity.Shout`.
- Numbers that grow with the party go through `Coop.Scale`. Solo is a party of one, not a separate mode.
- Check every feature with two players and over LAN.
```
