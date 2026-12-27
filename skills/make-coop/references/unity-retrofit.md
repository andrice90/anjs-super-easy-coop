# Unity: a game that works for one player

`KIT/tools/coop.py install` has put the kit in `Packages/com.anj.easycoop`. It starts by itself when the config is there, so nothing has to be added to a scene.

Work in this order. After each step the game still runs alone.

## 1. Find what assumes one player

```bash
python KIT/tools/coop.py audit <project> --only Assets/<the game's own folder>
```

Go through every line. Most `Instantiate`, `Random` and `Destroy` calls are effects and stay as they are. If the game's code is in an assembly definition, add `EasyCoop.Core` and `EasyCoop.Unity` to its references.

## 2. The player's prefab

1. The player has to be a **prefab**, not an object placed in the scene. If it's in the scene, make it a prefab, remove it there, and put `CoopSpawnPoint` objects (one per player) where it stood.
2. Add **`CoopEntity`**. In `ownerOnly`, list the scripts that move it or decide for it: controller, shooting, abilities. They're switched off on PCs that only watch. In `animatorParameters`, list the floats, ints and bools its animator uses. In `tinted`, the renderers to colour per player.
3. Take cameras, audio listeners, HUD canvases and event systems out of the prefab. There's one of each per screen, not per player.
4. Set the prefab's name as `playerPrefab` in the config.

If you can't edit prefabs in the editor, write a small editor script that does it with `PrefabUtility.LoadPrefabContents` and `SaveAsPrefabAsset`, and run it with `-batchmode -executeMethod`. That's safer than editing the YAML by hand.

## 3. Input

Replace device reads with the entity's own seat:

```csharp
// before
float x = Input.GetAxis("Horizontal");
if (Input.GetButtonDown("Jump")) Jump();

// after
CoopEntity me;                                    // GetComponent<CoopEntity>() in Awake
var input = me.Input;
float x = input.MoveX;
if (input.WasPressed(CoopButton.A)) Jump();       // in FixedUpdate: me.TakePress(CoopButton.A)
```

| It was | Now |
| --- | --- |
| Horizontal, Vertical, a Move action | `input.MoveX`, `input.MoveY` |
| The mouse's position, to aim | `input.AimX`, `input.AimY`: a direction on the screen, from the mouse, the right stick or a thumb. Nothing when it isn't used: keep the last one |
| Mouse X, Mouse Y, to look around | `input.LookX`, `input.LookY` (mouse and phone), plus `AimX * speed * Time.deltaTime` (stick) |
| A held button | `input.IsHeld(CoopButton.X)` |

If the game has keys the kit doesn't map, change `First` and `Second` in `LocalDevices.cs` in the project's copy of the package, and note it in `COOP.md`, since installing again replaces it. A `PlayerInput` component on the prefab has to go. Menus keep their own input.

## 4. No single player any more

| It was | Now |
| --- | --- |
| `FindWithTag("Player")`, `Player.Instance` in an enemy | `Coop.NearestPlayer(transform.position)`, again every half second or so, not once in `Start` |
| `OnTriggerEnter` with `CompareTag("Player")` | `other.GetComponentInParent<CoopEntity>()`, and act when `Coop.IsHost`. Doors that need everyone: count the players inside |
| A HUD that reads the player | One per local player: loop over `Coop.Players` where `Coop.Session.IsLocal(seat)`, `Coop.PlayerOf(seat)` |
| `Player.Instance.gold` | Shared: a value on the game itself, `Coop.Session.World.Set(Coop.Session.World.Game, "gold", n)`, read with `World.Game.Num("gold")`. Each their own: `entity.Set` |

Build players up in `Coop.PlayerEntered`, not in a scene's `Start`: people also drop in later.

## 5. What the host decides

| Thing | How |
| --- | --- |
| Enemies, moving platforms, loot | `CoopEntity` on the prefab, AI scripts in `ownerOnly`. Made with `Coop.Spawn(prefab, at, turned)` where it was `Instantiate`, only `if (Coop.IsHost)`. Removed with `Coop.Despawn` |
| Enemies placed in the scene | `CoopEntity` on them, nothing more. Two objects with the same name under one parent are told apart by their order |
| Doors, chests, switches | `CoopEntity` with `syncTransform` off. `me.Ask("open")` from the player who touches it; the host's `Asked` checks it and calls `me.Set("open", 1)`; every PC shows it in `ValueChanged`. Late joiners get it too |
| Waves, spawners, timers, score | Run them only `if (Coop.IsHost)`, and `Set` what others have to see |
| Damage to an enemy | `enemy.Ask("hit", amount)` from the player's PC. The host takes it off and `Set`s the health |
| Damage to a player | `CoopHealth` on the prefab, `Hurt(amount)` from any PC. A game with its own health script: keep its look, and drive it from `CoopHealth.HealthChanged` and `LifeChanged` |
| Bullets | Fast ones: no entity. The shooter's PC checks the hit and asks; everyone sees the shot by `me.Shout("shoot", angle)` and draws their own in `Heard`. Slow ones that can be dodged: an entity |
| Sounds, particles, camera shake | On each PC, from `Heard`, `ValueChanged` or `LifeChanged` |
| A rigidbody that players push | It's the host's. Pushing from another PC goes by `Ask("push", ...)` |

A script that makes or destroys things on every PC gives doubles or ghosts. When in doubt: the host makes it, everyone draws it.

## 6. The camera

- `shared`: `CoopCamera` on the game's camera, in place of its follow script. Set `nearest` to the distance it has now, so solo looks the same.
- `split`: `CoopSplitScreen` on the camera. The first player gets this one and the rest get copies. A follow script of the game's own gets its target by a method `void SetCoopTarget(Transform t)`.
- Cinemachine: switch its brain off on that camera for `CoopCamera`, or put the players in a target group. For a split screen use `CoopSplitScreen` with a plain follow script.
- UI on a `Screen Space - Camera` canvas follows the camera's part of the screen: one canvas per view.

## 7. Start, end, pause, levels

| It was | Now |
| --- | --- |
| The title screen's PLAY | `Coop.PlaySolo()`. With `"menu": "button"` the kit's menu then stays away, and the game keeps its own pause and end screens. When those go back to the title, call `Coop.Session.ReturnToLobby()` |
| (new) a CO-OP button | `CoopMenu.Show()`: how to play, lobby, QR code, invites |
| The game's start code in `Start` | `Coop.GameReady`: the scene is up on every PC. Host-only setup goes behind `Coop.IsHost` |
| `SceneManager.LoadScene(next)` | `Coop.LoadScene(next)` on the host. Players come in again at the new spawn points. Carry over what they own in your own data, by `seat.Id` |
| Game over when the player dies | When the party's down. `CoopHealth` ends the game by itself. For a screen of your own handle `Coop.PartyWiped`, then call `Coop.Session.EndGame("...")` |
| Restart | `Coop.Session.ReturnToLobby()`, or `Coop.LoadScene` of the same scene |
| `Time.timeScale = 0` to pause | `Coop.Session.SetPaused(true)`: for everyone, by the host |
| Hit-stop, slow motion | Only when nobody else is online: `if (!Coop.Session.IsOnline)` |

## 8. Numbers

`Coop.Scale("enemyHealth")` where an enemy gets its health, `Coop.Scale("enemyCount")` where a wave gets its size. The shares are in the config. One player always gives 1. See [design.md](design.md).

Then go to [testing.md](testing.md).
