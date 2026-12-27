# The config

First-time setup writes one JSON file: `Assets/Resources/EasyCoop/config.json` in a Unity project, `easycoop.json` in the project's root elsewhere. `tools/coop.py config` writes it from flags and checks it, and `tools/coop.py doctor` checks it again. Every PC in a game needs the same config, so raise `protocol` when you change it after a release.

| Setting | Default | Meaning |
| --- | --- | --- |
| `gameId` | from the title | Short, lower case, your own. Steam lobbies and LAN games of any other game are ignored |
| `title` | the folder's name | On the menu and the phones |
| `protocol` | 1 | Raise it when the rules or messages change. Different numbers refuse each other with a clear message |
| `maxPlayers` | 4 | 1 to 64. Players, bots included, over all PCs |
| `minPlayers` | 1 | The start button waits for this many |
| `modes.steam` | off | Friends over the internet, by Steam lobbies (Unity) |
| `modes.lan` | on | Other PCs on the same network |
| `modes.phones` | on | Phones as controllers for the game on one screen |
| `modes.controllers` | on | Several gamepads, and two people on one keyboard |
| `steamAppId` | 480 | 480 is Valve's test game, fine until yours has an ID |
| `sync` | `realtime` | `realtime`: things move by themselves. `turns`: the game is a stream of moves (docs/TURN_BASED.md) |
| `view` | `shared` | `shared`: one camera frames everyone at this PC. `split`: a view each. The game's camera has to have the matching component |
| `death` | `revive` | `revive`: a friend stands close to help you up. `respawn`: back after a while. `shared`: one health pool for all. `out`: out until the next round. A single player has nobody to help them, so with `revive` they are out at once. In all of them the game is lost when nobody's left. In browser games you build this yourself |
| `reviveSeconds`, `bleedOutSeconds`, `reviveHealth` | 3, 30, 0.5 | For `revive`: how long a friend has to stay, how long the one who's down can wait, and the share of health they get up with (rounded up to whole points). How close the friend has to be is on `CoopHealth` |
| `respawnSeconds` | 5 | For `respawn` |
| `dropIn` | true | Join a running game |
| `botsFillAway` | true | A bot plays for someone who dropped out, once `awaySeconds` are up |
| `awaySeconds` | 25 | How long a seat waits for its player |
| `phone.layout` | `stick` | `stick`: one stick and buttons. `twinstick`: move and aim. `pad`: a stick, and a touchpad that looks around like a mouse. `choices`: buttons the game deals out |
| `phone.buttons` | jump, attack | `[{ "id": "A", "label": "JUMP" }]`. IDs: A B X Y L R L2 R2 Start Select Up Down Left Right |
| `phone.hostName` | from the title | Phones can type `http://<this>.local` |
| `characters` | none | Names to pick from. Without any, players pick a colour |
| `repeatCharacters` | true | May two players pick the same one? |
| `emotes` | none | Short texts phones can send |
| `playerPrefab` | none | Unity: the prefab every player gets, at a CoopSpawnPoint. Empty: spawn them in `Coop.PlayerEntered` |
| `menu` | `auto` | Unity: the kit's menu at the start (`auto`), when `CoopMenu.Show()` is called (`button`), or never (`off`) |
| `scenes.game`, `scenes.lobby` | none | Unity: the scene a started game loads, and the one to go back to. Empty: stay in the scene |
| `scaling` | enemy health and count | `"enemyHealth": 0.5` makes `Coop.Scale("enemyHealth")` 1 for one player, 1.5 for two, 2 for three. Any names you like |

## The buttons

| | Pad | Keyboard | Second keyboard player | Phone |
| --- | --- | --- | --- | --- |
| Move | left stick or d-pad | WASD | arrows | left thumb |
| Aim | right stick | the mouse, from the player (web: with `coop.aimFrom`) | | right thumb (`twinstick`) |
| Look | | mouse movement | | right thumb (`pad`) |
| A | A / cross | Space | right Ctrl (web: /) | its button |
| B | B / circle | E | right Shift (web: .) | its button |
| X | X / square | left mouse, left Ctrl (web: Q, left mouse) | / (web: ,) | its button |
| Y | Y / triangle | F | . (web: M) | its button |
| L, R | shoulders | Q, right mouse (web: Z, and C or right mouse) | | its button |
| L2, R2 | triggers | left Shift, left mouse (Unity) | R2: / (Unity) | its button |
| Start | Start | Enter | numpad Enter | its menu |

A solo game gives its one player the whole table. The Unity mapping is in `LocalDevices.cs`: a game with its own keys changes them in its copy of the package. A browser game sets `KEYBOARDS` from its own code (`skills/make-coop/references/web.md`).
