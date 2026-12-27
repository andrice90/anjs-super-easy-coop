# ANJ's Super Easy Co-op

Makes a game co-op. Put this folder next to any game project, tell your AI agent **"make my game co-op"**, answer up to four questions, and it does the rest. It works on a new project and on a finished game.

| Kind of co-op | What players do | Unity | Browser games | C# without Unity |
| --- | --- | --- | --- | --- |
| Controllers | One screen, a gamepad each, or two on the keyboard | yes | yes | you read the pads |
| Phones | One screen, scan the code, the phone is the controller. No app | yes | yes | yes |
| LAN | Other PCs on the same network | yes | yes | yes |
| Steam | Friends over the internet, with invites | yes | no | no |

Players can mix: a phone, two pads and a friend on Steam in one game. Everyone can drop in and out, a bot takes over for someone who's gone, and playing alone stays as it was. Godot, Unreal and other engines get the phone page and a guide ([docs/OTHER_ENGINES.md](docs/OTHER_ENGINES.md)).

## Use it

Once per PC, so that every project knows it:

```bash
git clone https://github.com/andrice90/anjs-super-easy-coop
```

```bash
python anjs-super-easy-coop/tools/coop.py link
```

Then open your game in Claude Code and say:

> make my game co-op

Without the link, or with another agent, say: *"Make my game co-op with ../anjs-super-easy-coop. Follow its skills/make-coop/SKILL.md."*

It asks how many players, which kinds of co-op, one shared camera or a split screen, and what happens when someone goes down. Then it sets the kit up, changes your game, tests it and tells you how to play. It works best in a project that's in git, so you can look at the changes and go back.

You need Python 3.8. For Unity: 2021.3 or newer. For browser games: Node 18.

## Try it now

A browser game with phones, on this PC:

```bash
node web/server.mjs --game examples/coin-rush-web/after --config examples/coin-rush-web/after/easycoop.json
```

A dice game in the console, with phones as the players (.NET 8):

```bash
dotnet run --project examples/dice-party-dotnet
```

In Unity: put `unity/com.anj.easycoop` in a project's `Packages`, copy a sample's `config.json` to `Assets/Resources/EasyCoop/config.json`, and put `OrbRush` on an empty object. `python tools/coop.py config` and `install` do the first two for a real game.

## What's in it

| Folder | |
| --- | --- |
| `skills/make-coop/` | What the agent follows: the questions, then the steps for a new or finished game |
| `tools/coop.py` | Finds out what a project is, lists what assumes one player, installs and checks |
| `unity/` | The Unity package, two samples, and Steam as a second package |
| `phone/`, `web/` | The phone controller, and co-op for browser games |
| `examples/` | A browser game before and after, and a dice game without an engine |
| `docs/` | [All settings](docs/CONFIG.md), [how it works](docs/ARCHITECTURE.md), [turn-based games](docs/TURN_BASED.md), [Steam](docs/STEAM.md), [credits](docs/CREDITS.md) |
| `reference/` | The original co-op code of Slap Soccer and Dice Dragons |
| `dotnet/` | The tests |

## How far it's tested

The rules, the network code, the phone page and the browser side are tested by running them, on one machine. The Unity scripts compile against Unity's own assemblies and run on an imitation of the engine. The skill was also tried on two small finished games, one in the browser and one in Unity: an agent made both co-op without asking anything after the first questions. **Nothing has been opened in the Unity editor yet**, and Steam, real phones and a second PC haven't been tried with this version. The code for those comes from Slap Soccer and Dice Dragons.
