# Between a phone and the game

The game serves the page in `phone/` over plain HTTP and talks to it over a WebSocket at `/ws`. Any engine that can do that can use the page unchanged. `CouchServer.cs` and `CouchHost.cs` are the C# side, `web/server.mjs` the JavaScript one.

## Text messages (JSON, `t` is the kind)

**From the phone**

| `t` | Fields | |
| --- | --- | --- |
| `hello` | `token` | First. 32 random hex digits, kept on the phone: the same token is the same player after a reload, a sleep or a lost connection |
| `join` | `name` | Sit down, or change the name |
| `color` | `v` -1 or 1 | The next free colour |
| `character` | `v` index | |
| `ready` | `on` | |
| `do` | `k`, `a`, `b` | Press one of the choices |
| `vote`, `emote` | `v` index | |
| `leave` | | |
| `cap` | `cmd`: `start` `addBot` `removeBot` `pause` `resume` `lobby` `kick` (with `v`: seat) | Only counts from the captain |

**From the game**

| `t` | Fields | |
| --- | --- | --- |
| `hello` | `known` (has a seat already), `title`, `maxName`, `characters`, `emotes`, `layout`, `buttons` `[{id, label}]` (`id` is the bit number) | |
| `state` | see below | At most 10 a second, and only when something changed |
| `buzz` | `p`: milliseconds on, off, on... | Android only |
| `refused` | `why` | No seat |
| `left`, `kicked` | | The seat is gone |
| `closed` | `again`: keep dialling | The game or the server is closing |

`state`: `phase` (`lobby`, `playing`, `ended`), `you` (seat), `name`, `color`, `character`, `ready`, `captain`, `playing`, `paused`, `banner`, `result`, `canStart`, `blocker` (why not), `canAddBot`, `canRemoveBot`, `taken` (per character), `roster` `[{id, name, color, character, here, ready, captain, bot, playing}]`, `view` `{title, text, yourTurn, choices: [{label, k, a, b, on, off, style}], stats: [[label, value]]}`, and `vote` `{title, options: [{label, votes}], mine}` while there is one. A choice's `style` is a CSS class: `big`, `go`, `die` or your own.

## Binary messages (little-endian)

**Input**, 15 bytes, as fingers move and at least 10 times a second:

| Offset | Type | |
| --- | --- | --- |
| 0 | u8 | 1 |
| 1 | u16 | Counts up. Drop one that's older than the last |
| 3, 4 | i8 | Move x, y: -127 to 127, up is positive |
| 5, 6 | i8 | Aim x, y |
| 7, 9 | i16 | Look x, y since the last message, in eighths of a CSS pixel |
| 11 | u16 | Buttons held, one bit each (A is bit 0, in the order of docs/CONFIG.md) |
| 13 | u16 | Buttons pressed since the last message, so the shortest tap arrives |

Let go of everything for a phone that's silent for a second.

**Ping**, 9 bytes, twice a second: u8 2, f64 the phone's clock. Answer with 17 bytes: the same nine and f64 your clock. **The answer matters**: a phone that gets none for 4 seconds hangs up and dials again, because iPhones keep dead connections open after a sleep.

## What real phones taught us

- The QR code holds the IP address. `.local` names don't work on every Android, so the name is the second line, for typing.
- Phones may only be let in on the local network, and requests from other web pages refused (check `Origin`).
- Never replace a button while a finger is on it, or the tap is lost. Change its text.
- Two players on a tablet have to be in one page. With two iframes the second player's fingers go to the first.
- When a phone drops, keep the seat and wait. People take calls.
