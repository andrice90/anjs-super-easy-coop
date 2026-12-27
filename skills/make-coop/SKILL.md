---
name: make-coop
description: Adds complete multiplayer co-op to a game project, new or finished. Couch co-op with controllers, couch co-op with phones as controllers (scan a QR code), LAN and Steam online. Use when the user wants to make their game co-op or multiplayer, add local or online play, phone controllers or several gamepads, or start a new game that's co-op from the beginning.
---

# Make a game co-op

You add working co-op to the user's game with ANJ's Super Easy Co-op, "the kit". The user answers one round of questions. After that you work on your own until the game can be played together. Don't stop to ask for approval of a plan, a file or a step.

## 0. Find the kit and the game

The kit is the repository this file is in: two folders up from this file's real location (this folder may be a link: `python -c "import pathlib;print(pathlib.Path(r'${CLAUDE_SKILL_DIR}').resolve().parents[1])"`). If that fails, look for a folder `anjs-super-easy-coop` next to the project. Below, `KIT` is that path. Use `python3` where `python` isn't there.

The game is the project the user is working in, or the one they name. Never change the kit itself for one game.

```bash
python KIT/tools/coop.py detect <project>
```

Read the result, then look at the game for a few minutes: its README, notes for agents, main scenes and the player's own script. `kind_guess` is only a guess from the size: a game that can be played from start to end is a retrofit, however small. You need to know what the player does, who hurts them, how a game starts and ends, and whether it's played in turns.

If `kit_installed` is true, the user wants a change or an update: read the config, do what they asked, skip the questions they've answered before.

## 1. Ask once

Ask all of these in **one** round, with AskUserQuestion if you have it. Put your recommendation for this game first. Leave out any the user has answered already.

1. **How many players at most?** 2, 4, 6 or 8 (recommend 4).
2. **Which kinds of co-op?** Several may be picked:
   - Controllers: everyone at one screen with gamepads, and two on the keyboard
   - Phones: everyone at one screen with their phone as the controller. Scan a code, nothing to install
   - LAN: other PCs on the same network
   - Steam: friends over the internet
3. **How do players on one screen see the game?** One shared camera, or a split screen. (Recommend shared for top-down, side-on and arena games, split for first and third person. Leave it out for turn-based games.)
4. **What happens when a player goes down?** A friend helps them up, they come back after a while, everyone shares one health bar, or they're out until the next round.

If you can't ask, or the user said to just do it, take 4 players, every kind the engine supports, the view that suits the game, and helping each other up. Say so in the report.

**Everything else is yours to decide.** Buttons, scaling, spawn places, characters, whether a door waits for everyone, one key for all or one each, health between levels: choose what fits the game (nearest to how it plays alone) and list it at the end. Come back to the user only for something that can't be undone or costs money.

## 2. Set up

Work on a branch, or make a commit first, by the project's own rules, so the user can go back. If the project's notes don't say otherwise, leave the finished work uncommitted on that branch for the user to look at.

```bash
python KIT/tools/coop.py config <project> --players 4 --modes phones,controllers,lan,steam --view shared --death revive --title "..." --layout stick --buttons "A=JUMP,X=ATTACK"
python KIT/tools/coop.py install <project>
```

- `--layout`: `stick` (move and buttons), `twinstick` (move and aim), `pad` (move and look around: first and third person), `choices` (turn-based: the game deals out buttons).
- `--buttons`: what the player's actions are, in the player's words, at most four or five. The IDs and every other setting are in `KIT/docs/CONFIG.md`.
- `--sync turns` for a turn-based game.
- Unity, a game with a title screen of its own: `--menu button`. A new game: `--menu auto`. Then `--player-prefab`, `--game-scene`, `--lobby-scene` as far as you know them.
- Steam: `--steam-app-id` if the project has one (look for `steam_appid.txt`), otherwise 480.
- Existing netcode in `detect`: a working multiplayer game isn't to be replaced. Add what's missing (usually phones and controllers) and feed it from the seats. Half-finished netcode that nobody uses: take it out, and say so.

## 3. Build it

Read the one that fits, and follow it to the end:

| The game | Read |
| --- | --- |
| Unity, already playable alone | [references/unity-retrofit.md](references/unity-retrofit.md) |
| Unity, new or nearly empty | [references/unity-new.md](references/unity-new.md) |
| In the browser | [references/web.md](references/web.md) |
| Turn-based, any engine | `KIT/docs/TURN_BASED.md`, together with the one above |
| Anything else | `KIT/docs/OTHER_ENGINES.md` |

And always [references/design.md](references/design.md): what changes in a game when there are more players. That's what makes it feel like co-op rather than one game with extra bodies.

The rules that everything rests on:

1. **A player is a seat.** Gameplay reads its own seat's input and never a keyboard, pad or mouse.
2. **There is no "the player" any more.** Every place that means one gets the nearest, all, or the one who did it.
3. **The host decides** what's shared: enemies, damage, loot, doors, waves, the end. Each PC runs its own players.
4. **One code path.** Solo is a party of one. Don't write `if (coop)` around a second version of the game.
5. **Solo still plays as before**: same numbers, same start, same controls.

## 4. Check it

Follow [references/testing.md](references/testing.md). Don't call it done because it compiles: get two players into one game, and two copies of the game into one session, on this machine. Fix what you find. If something can't be run here (no editor, no second PC, no phone), say exactly what wasn't checked.

Before you finish:

- [ ] `coop.py doctor` finds nothing
- [ ] `coop.py audit` again: every line that's left is a menu, an effect or host-only, and you know which
- [ ] Solo plays from start to end
- [ ] Two players at one screen: join, move apart, one goes down and gets up, both down ends it, play again
- [ ] LAN or Steam chosen: a second copy joins, sees the same enemies and scores, and leaving doesn't break the game
- [ ] Phones chosen: the page opens, joins, moves the player, and comes back after a reload
- [ ] A short `COOP.md` in the project: how to play together, how to test it, where things are

## 5. Report

In plain words, short: what now works and how to start it (the exact steps for controllers, phones, LAN and Steam), what you decided for the user, what you checked and what you couldn't. If Steam was chosen, say that testing it takes two PCs with two Steam accounts. If phones were chosen, say that Windows asks once to let the game through the firewall, and to allow private networks.
