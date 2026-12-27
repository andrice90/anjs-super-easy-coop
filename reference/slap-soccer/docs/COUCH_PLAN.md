# COUCH COOP mode: plan

Status: Phases 0 to 2 played and good. Phase 3 built on branch `couch-coop`, waiting on a playtest. Phase 4 (hardening) is next. See DEVLOG, 2026-11-01.

Players join from phone browsers on the host's Wi-Fi by scanning a QR code on the TV. The phone is a touchpad and a kick button. The PC runs the whole game.

## Recommendation

**Serve everything from inside the game: a small HTTP and WebSocket server on the LAN, with no Cloudflare and no new package dependency.**

**Each phone becomes a server-owned character on the host, not a netcode client.** The game already has this shape: bots and clones are server-owned NetSlapCharacters, with input supplied through `NetworkSlapCharacter.ServerInput`. A phone player is the same thing with a `PhoneInput` source instead of a bot brain.

```
Phone browser                     Host PC (Unity)
index.html / app.js  --HTTP-->    CouchServer (socket threads)
touchpad             --WS---->      input and join messages, into a queue
state, hints         <--WS---       |
                                  CouchDirector (main thread)
                                    LobbyManager: roster, teams, spawn
                                    PhoneInput: ServerInput on NetSlapCharacter
                                    TeamNaming, UltimateSlapper: votes, slaps, draws
```

Why this works so cheaply:

- `SlapInput` is already the only thing a character needs. `ReadRelayedInput` checks `ServerInput` first, so `PhoneInput` needs no change to `SlapCharacter` or `SlapArm` movement code.
- 12 server-simulated characters is a load the game already handles. A host full of bots is the same work.
- The host is authoritative for owners on the server, so phone players get no ball lag. Their only latency is the phone to host hop.
- Phones replicate like bots, so a Steam or LAN lobby with remote players plus phones works without extra netcode. The first release only exposes a couch session, but nothing blocks the mix.

## Options considered

| Option | Verdict |
| --- | --- |
| **Embedded HTTP + WS on the LAN** | **Chosen.** Works with no internet, and no accounts or running costs. Lowest latency that a browser can do easily. Risk: home network and firewall problems, covered below. |
| Cloudflare relay (Worker + Durable Object, phone and game both connect out) | **Later fallback.** Solves guest Wi-Fi with client isolation, gives HTTPS and a short URL. Adds an internet dependency, a service to run, and my estimate is tens of ms of extra latency each way, which matters for slaps. Keep the protocol transport-agnostic so this can be added without touching game code. |
| Cloudflare page, then a direct `ws://` to the LAN | **Rejected.** An HTTPS page reaching a LAN `ws://` hits mixed content rules and Chrome's Local Network Access permission prompt, and other browsers differ. |
| WebRTC data channel (Cloudflare for signalling only) | **Rejected for now.** Best transport on paper (unreliable, no head-of-line blocking), but needs a native Unity package and internet for signalling. Revisit only if the spike shows WebSocket jitter ruins swings. |
| Phones as real NGO clients (WebGL build) | **Rejected.** The game is far too heavy for a phone browser, and a phone would then render the match it's only meant to control. |

## Controls: how a swipe maps onto the hand

The game's physics already gives the two meanings you described: **length of the reach sets walking speed** (`SlapCharacter.HandMoveStep`, by arm stretch) and **speed of the hand sets slap and ball power** (`SlapArm.SwingPower`).

A mouse is an absolute cursor. A phone has no cursor on screen and the player's looking at the TV, so the pad is relative:

- **Finger down:** finger movement integrates into a hand offset around the body, multiplied by `PadGain`. The camera yaw is 0, so pad up is world +Z and pad right is world +X.
- **Offset is clamped to `MaxReach`.** Finger travel past the clamp is discarded, so reversing direction responds at once. There's no dead travel, and you don't need to re-centre your thumb.
- **Finger held still:** the offset holds relative to the body, so you keep walking. That's how you run without repeated swiping.
- **Finger up:** the offset shrinks over about 0.25 s to just inside `HandMoveDeadZone`, keeping its direction. The body stops, with the hand still pointing where you aimed.
- **Kick:** the button, or a tap on the pad (under ~180 ms, under ~12 px of travel). `TryKick` aims along the arm and uses arm stretch for range, so a held swipe plus the button is a long kick and a tap is a short one. That's a skill curve for free.
- **Weapons:** the same rule as `LocalPlayerInput`: the kick control fires when `HoldingWeapon`, otherwise it kicks. Holding it holds `Fire`.
- **Connection lost or page hidden:** `HasHandTarget = false`, so the character relaxes and stands still.

**Biggest feel risk: landing a slap.** `SwingToSlap` is 40 m/s and `MaxReach` is 3.2 m, so a full side-to-side swing has to cross 6.4 m in about 0.16 s. At a starting gain of 0.025 m per CSS px that's a 256 px stroke at 1600 px/s. That's a hard flick, and it has to hold for a few physics steps because `SwingPower` is averaged. So expect a phone-specific threshold, as bots already have (`BotSwingToSlap`). Add `PadGain`, `PadReleaseSeconds` and `PhoneSwingToSlap` as `[Tune]` fields, so they're live on F7 and sit with the rest of the tuning data. `SlapArm.SlapThreshold` picks the phone value.

**Jitter makes false swing speeds.** Hand velocity is displacement per 50 Hz step. Two packets landing in one step look like double speed, and a stall followed by a burst looks like a huge swing. `PhoneInput` plays deltas out over a small buffer (about 2 steps) with a per-step cap, the same idea as the existing `ConsumeRemoteInput` jitter buffer.

## Phone protocol

One WebSocket per phone.

- **Input, phone to host, binary, up to 60 Hz plus a 10 Hz keepalive:** sequence, accumulated dx and dy since the last send, flags (finger down, kick, tap), phone timestamp. Deltas are cumulative per message, and TCP delivers them all, so nothing is lost; the cap above deals with bursts.
- **Commands, phone to host, JSON:** join (name, hat, face, token), pick team, submit team name, vote, showdown vote, clock ping, and the captain's settings and match commands.
- **State, host to phone, JSON, on change at up to 5 Hz:** phase, roster, team, captain, match settings, vote stage with timer and options, showdown role and mode, hint text, rumble events. `CouchDirector` polls the existing NetworkVariables on the main thread and sends a diff, so NGO code doesn't change.

Socket threads never touch Unity or NGO. They push to a concurrent queue that the main thread drains.

`apiCompatibilityLevel` is 3 (.NET Framework profile) with the default Mono backend, so don't count on `WebSocket.CreateFromStream`. `TcpListener` plus a hand-written HTTP GET and RFC 6455 frame codec is about 300 lines, needs no dependency, and also avoids `HttpListener` differences between Mono and IL2CPP.

## Getting phones connected

- **QR code: `http://<lan-ip>:<port>`.** A raw IP is the reliable path, since no name resolution is involved. Needs a QR generator: vendor one single-file MIT encoder into `Assets/_Game` and draw it to a point-filtered `Texture2D` in the lobby, large enough to scan from a sofa.
- **`http://slapsoccer.local` is a best-effort extra.** The game answers mDNS itself on UDP 5353. iOS resolves `.local`. Android gained it through a system update around Android 12-13, but reports vary. So it's shown as a second line under the QR, along with the IP. It only omits the port if the game can bind port 80, with fallback to 8080 and friends; show whichever URL is real.
- **Plain HTTP is fine for now.** Chrome 154 (October 2026) turns on HTTPS warnings by default, but only for public sites; local IP addresses are excluded. How it treats `.local` is unverified.
- **Choosing the IP:** ask the OS for the default-route interface (UDP connect trick), skip virtual adapters, and let the host cycle addresses in the lobby if the machine has several (VPN, Hyper-V).

Consequences of no HTTPS:

- No Wake Lock API, so the screen could sleep. Use the looping muted inline video trick (the NoSleep.js approach).
- No fullscreen on iPhone Safari regardless. Design the page to fit with browser chrome showing. `touch-action: none` and `overscroll-behavior: none` stop scroll and zoom.
- `navigator.vibrate` works on Android only, so rumble is a bonus and never the only feedback.

### Home network problems, in the order they'll bite

1. **Windows Firewall prompt** on first listen, and a dismissed prompt or a network marked Public means phones just time out. A Steamworks install script can pre-register a firewall exception, which covers Steam installs. In the lobby, if no phone has connected after a while, show "phones can't connect? Allow Slap Soccer in Windows Firewall, and check they're on the same Wi-Fi".
2. **Guest Wi-Fi or client isolation:** phones can't reach the PC at all. Only a relay fixes this (the later Cloudflare option). Say so in the same help text.
3. **PC on Ethernet, phones on Wi-Fi:** normally fine, same subnet.

### Security

The server only runs during a couch session and serves a fixed list of files. Beyond that:

- Check `Origin` on the WebSocket upgrade, so a website can't drive the game from a visitor's browser.
- Cap message size, connections and rate. Clean names the same way `TeamNaming.Clean` does, and the host can kick a phone.

## The TV side

- **Camera.** `IsoCameraFollow` already centres on the field when `Target` is null. A couch session never sets a target and picks a `Distance` that fits the 36 x 22 m pitch. `NetworkSlapCharacter.OnNetworkSpawn` must not retarget the camera for phone characters. Dynamic framing can come later if a static view feels too small.
- **Finding yourself.** Name tags already draw for everyone. Scale them up for couch distance, and pulse a player's ring when they first touch the pad.
- **Hints.** Text gated on `IsLocalHuman` (rocket "AIM + LEFT CLICK TO FIRE", "RUN!!!") never reaches phone players. Send it to their phone instead.
- **Spectator paths already exist.** Dev test `spectate` runs the showdown on a host that isn't a fighter, so the TV view is a tested code path.
- **The host defaults to TV only, not a player.** `BalanceUnassigned` must skip them, and `DrawDropIn` (SlapNetworkSession.cs:686) must not ask the TV to pick a team mid-match. A "PLAY ON THIS PC" toggle lets them join with the mouse.
- **Captain.** See the next section. The TV shows a crown tag on the captain's roster row.

## Captain controls

The first phone to join is captain, and can run the match from the sofa without touching the mouse. The host's mouse keeps working alongside.

**Match settings, everything on the host's card (`DrawMatchSettings`):**

| Setting | Server call the phone uses |
| --- | --- |
| Map, with pictures, and RANDOM | `LobbyManager.ChooseMap` |
| Score to win | `StepGoalTarget` |
| Add bot, clear bots | `AddBot`, `RemoveBots` |
| Friendly fire | `ToggleFriendlyFire` |
| Vote on team names | `ToggleVoteTeamNames` |
| Slap battle after the match | `ToggleSlapBattle` |
| Events: how often, all, none, each event on or off | `MatchEventDirector.Frequency`, `SetIncluded` |

**Match controls, the host's buttons around that card:**

- Lobby: START MATCH.
- Team vote: skip the rest (`TeamNaming.Skip`).
- In a match: END MATCH.
- Showdown: skip to results.
- Result screen: REMATCH (with the same settings popup, minus the team name vote) and LOBBY.

**Host only:** closing the session, the developer tuning panel, Settings (audio, video), moving other players between teams, and kicking. Those affect the PC or other people rather than the match. Every player can still swap their own team.

How it works:

- **Almost no game code changes.** All the setters above are already server methods with their own phase checks, and `CouchDirector` calls them on the main thread. Start, end and lobby go through `TransitionThen`, as the host's buttons do, so everyone gets the screen transition.
- **The TV stays honest.** The card reads the live values, so it shows a captain's change as it happens, even with the host's popup open. If host and captain both change something, the last change wins.
- **The host's defaults change too.** The setters save to `SlapSettings` (`HostGoalTarget`, `HostMap` and so on), so a captain's choices become that PC's next defaults. That's acceptable, and it needs no extra code.
- **Checked on the server.** Every captain command is rejected unless it comes from the current captain's connection. The page hiding the buttons isn't the protection.
- **Handover.** If the captain leaves, or stays disconnected for more than about 10 s, the next phone by join order takes over, and the TV and phones say so. A returning captain doesn't take it back. The host can hand it to anyone from the roster.
- **On the phone.** In the lobby and on the result screen, the captain gets a MATCH SETTINGS button that opens a scrolling page. During play the page stays as you described, plus a small menu button in a top corner for the captain only, placed away from the thumb areas. END MATCH needs a second tap ("SURE?"), like the host's `ConfirmButton`.
- **Map pictures.** Copy the images the map picker already uses into the page's folder, along with the hat and face thumbnails.

## Phone flow

1. Scan, name, then customize (hat and face carousels through the model), then the lobby showing team and roster with the option to swap. The captain also gets MATCH SETTINGS and START MATCH.
2. The captain or host starts. `TeamVote` runs: phones get the name field, then the poll, and the TV shows progress. `SubmitSeconds` is 10, too short for typing on a phone, so use about 25 s in couch sessions. Stages already end early once everyone's done.
3. Match: logo, full-screen pad, kick button bottom left.
4. Showdown: voters get the three cards on their phone, and then the same page with an overlay line. Fighters get "SWIPE LEFT AND RIGHT" for Battle and Race or "TAP ON DRAW" for the Duel. Spectators get "WATCH THE TV".
5. Reconnect: a token in `localStorage` reclaims the slot after a lock screen or a dropped tab. A character stands idle meanwhile. Drop them after about 30 s in a lobby, or at the end of the match otherwise.

Hat and face images: `BakePhoneLooks` renders each in the same frame, so the page can stack them and line them up.

Page files live in `Assets/StreamingAssets/Phone/` (plain HTML, JS and CSS with no build step), so they ship in the player and a phone refresh picks up edits.

## Where the code assumes every human is an NGO client

These are the real work. A phone character's `OwnerClientId` is the host's, which is the trap: without changes the host would be treated as owning every phone player.

Add a stable player ID: `LobbyPlayer` gets a kind (bot, client, phone), and phones get synthetic IDs from a range like `BotIdBase`. `NetworkSlapCharacter` carries it too. **Bump `ProtocolVersion`.** `LobbyManager` gets a helper for "is this player present" that covers both kinds.

| Where | Problem | Change |
| --- | --- | --- |
| `LobbyManager.Spawn` (LobbyManager.cs:557) | `SpawnAsPlayerObject` needs a real client | Phones use `Spawn(true)` like bots, set `ServerInput` first, and set hat and face after spawn (as ClonesEvent does) |
| `LobbyManager.RegisterRpc`, `PickTeamRpc`, `OnClientDisconnected` | Keyed on RPC sender | Split out server methods taking a player ID; add phone leave |
| `NetworkSlapCharacter.OnNetworkSpawn` (:104, :111, :121) | IsOwner and not bot means "local human": enables mouse input, reads the host's hat, grabs the camera | Exclude phones |
| `UltimateSlapper.TryBegin` (UltimateSlapper.cs:241) | `OwnerA/B = OwnerClientId` makes the host "own" phone fighters | Use the player ID |
| `UltimateSlapper.Race.cs:229` | A rider not in `ConnectedClients` counts as gone, so **the horse runs at bot pace** | Use the presence helper |
| `UltimateSlapper.Choice.cs:59` | Phone votes are dropped as "left" | Use the presence helper; split `VoteRpc` |
| `SlapRpc`, `DrawRpc`, `UpdateLocalInput`, `UpdateRaceInput` | Slaps and draws arrive only by mouse or RPC | Extract the validated server path; a shared `SwingMeter` holds per-player `handX` and side crossing, used by mouse and phone |
| `TeamNaming.SubmitNameRpc`, `VoteRpc` | Use `SenderClientId` | Split out server methods taking a player ID |
| `SlapNetworkSession` `OthersConnected` (:702), lobby roster (:1620) | Count and label only clients | Count phones when closing; add a PHONE tag and a kick button |
| `SlapArm.SlapThreshold` (SlapArm.cs:668) | Human threshold | Phone threshold |

Already fine as they are: clones (`CloneInput` reads the leader's `LastInput`), BALLS and BAZOOKA (`LastInput.Fire`), hit RPCs (the host is the owner), highlights, and `GoalieEvent`'s client count, which only limits balls for the host's upload.

### Duel fairness

The duel is decided by milliseconds and the tap arrives over Wi-Fi, so timing it on arrival punishes the worse connection. Clock-sync over the socket (ping-pong, take the lowest round trip) and send the touch event's timestamp. The server converts it to shared time and computes the same `rx` the mouse path reports, with the same `DrawRpc` validation. Both players watch the same TV, so display lag cancels out.

## Phases

Each phase ends with something you can playtest. New code goes in `Assets/_Game/Scripts/Runtime/Net/Couch/`, with small edits elsewhere.

**Start after the mechanics session commits.** It has uncommitted changes in `LobbyManager`, `NetworkSlapCharacter`, `SlapArm`, `SlapCharacter` and the tuning files, and the swing numbers above depend on its results.

**Phase 0: feel spike. Decides whether the plan holds.**
`CouchServer` (HTTP, WS) and a bare page with no join flow. `PhoneInput` drives an existing character in a bot match on typed URL. Debug readout: round-trip time, packet gaps, swing power.
Exit: on one iPhone and one Android phone, you can walk, slap and kick comfortably, and round trip stays low on your Wi-Fi. If WebSocket jitter ruins swings, reconsider WebRTC here, before anything else depends on it.

**Phase 1: join and lobby.**
Menu entry, couch session (loopback NGO host as in `StartBotMatch`, with its own flag rather than `botMatch`, which pauses the game), QR, roster kind and IDs, name and customize page, TV camera, spawn path. `ProtocolVersion` bump.
Exit: phones join, pick teams and play a full match, and the TV shows it.

**Phase 2: full match flow.**
Team name vote, captain settings and match controls with handover, event hints, rematch, back to lobby, leave and reconnect, kick.
Exit: a whole evening's loop with no mouse except starting the session, including changing the map, rules and events between matches.

**Phase 3: round-end minigames.**
Phone votes, `SwingMeter`, Battle and Race slaps, Duel tap with clock sync, fixes for the table above.
Exit: all three modes with phone fighters, including two phones against each other.

**Phase 4: hardening.**
mDNS, port fallback, IP selection, firewall help text, Steam install script firewall entry, wake lock workaround, thumbnails, rumble. `Tools/fake_phones.py`: 11 simulated phones against a running host, to find Wi-Fi and CPU limits (run by you, since agents don't drive play mode in your editor).
Exit: 12 phones on a normal home router.

**Phase 5, only if needed: Cloudflare relay.**
Build only if real players hit client isolation. The Durable Object forwards the same messages, and a menu toggle chooses LAN or relay.

## Open questions for testing

- Does a CSS-pixel gain feel the same across phone sizes, or should it scale with pad width?
- Does a release decay feel right, or would a mouse-like "walk to where the hand was left" be better? Easy to A/B in Phase 0.
- Does Wi-Fi power saving on phones add latency spikes? Sending constantly should keep the radio awake, but that needs measuring.
- Does mDNS co-exist with Windows' own listener on port 5353 on this machine? If not, try the `DnsServiceRegister` API.
- `.local` on Android Chrome, and Chrome on iOS and its Local Network permission, need checking on real devices.
