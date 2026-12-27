# Testing co-op

Do all of it that this machine allows, without the user. If the user has the Unity editor open, don't take it over and don't press Play in it: go by the project's notes for agents, or test with a build.

## Unity

**Does it compile, and is it set up?** (the editor closed)

```bash
Unity -batchmode -quit -projectPath <project> -executeMethod EasyCoop.EditorTools.CoopEditor.CheckBatch -logFile -
```

Exit code 0 and "The project is set up". The menu `Easy Co-op/Check Project` does the same in an open editor.

**Two copies on one PC.** Make a development build, then start both:

```bash
Game.exe -screen-fullscreen 0 -screen-width 960 -screen-height 540 -coop-host-lan -coop-autostart 2 -logFile host.log
Game.exe -screen-fullscreen 0 -screen-width 960 -screen-height 540 -coop-join-lan 127.0.0.1 -logFile join.log
```

They find each other, get ready and start by themselves. More flags: `-coop-bots 3`, `-coop-couch` (open for phones). Read both logs for `[Co-op]` and exceptions. Add a few lines of the game's own to the logs that must agree on both sides, like the number of enemies and the score every five seconds, and compare them. Take screenshots with `ScreenCapture` if you can look at them.

**Bots stand in for people**: set `Coop.Session.BotInput` and let four of them play a whole game. It finds most errors that need more than one player.

**By hand**, if someone's there: keyboard (Space to join, Space to be ready) and the arrow keys (right Ctrl) are two players without a pad.

## Phones

Open the address under the QR code in a browser on the same PC: it's the same page. With Playwright, one phone is a browser context with a touch screen of 844 x 390. Check that it joins, the character moves, a reload comes back to the same seat, and closing it leaves the seat waiting.

## Browser games

`KIT/web/test/e2e.cjs` is a complete example with Playwright: a big screen, two phones and a guest PC.

## What only people can check

Say these in the report when you couldn't do them:

- Steam: two PCs, two accounts that are friends
- Real phones on the home network: iPhone and Android, and after the phone has been locked for a minute
- More than four pads: many games stop at four because of XInput. The kit reads every pad the Input System sees, but Xbox pads on Windows still count to four. PlayStation and Switch pads come on top
- A second PC over Wi-Fi

## When it doesn't work

| What you see | Why |
| --- | --- |
| A phone can't open the page | The PC's firewall: allow the game on **private** networks, and set the network itself to private. Or the phone is on mobile data or a guest network, or the router keeps devices apart |
| The code works and the `.local` name doesn't | Normal on some Androids. Use the code |
| An Android build has no phones | An Android device can't host them. PC, Mac and Linux can |
| The LAN list is empty | The network blocks broadcast. Type the host's address |
| "DIFFERENT VERSIONS OF THE GAME" | `protocol` or the kit differs between the two builds |
| The other PC sees two of an enemy, or one that never dies | It's made or destroyed on every PC. Only the host may: `Coop.Spawn`, `Coop.Despawn` |
| A character slides back, or shivers | A script moves it on the PC that only watches. Put that script in `ownerOnly` |
| "There's no prefab named..." | The prefab has no `CoopEntity`, or two prefabs share a name |
| "This PC's scene has no..." | The builds differ, or something renamed or moved that object before the game began |
| Taps are lost in `FixedUpdate` | Use `me.TakePress` there |
| Everyone moves together | A script still reads the device, or `Coop.Players` instead of its own seat |
| Nothing reacts in the kit's menu | The project uses only the old Input Manager. `coop.py install` sets it to both; restart the editor |
| Turn-based: `DriftFound` | A rule isn't the same on every PC: engine random, the clock, or dictionary order. See `KIT/docs/TURN_BASED.md` |
