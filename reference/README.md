# Reference: the two games this came from

The original co-op code of Slap Soccer and Dice Dragons, as it was in their repositories. **It's for reading, not for installing**: it's tied to those games. The kit in `unity/`, `phone/` and `web/` is the reusable version. Art, fonts and sounds are left out.

Look here when a game needs something the kit doesn't do, since one of these may have solved it already.

| You need | Read |
| --- | --- |
| Netcode for GameObjects over Steam, with owner-run characters and host-run balls and goals | `slap-soccer/net/` (`SlapNetworkSession`, `NetworkSlapCharacter`, `NetAuthority`, `FacepunchTransport`) |
| A phone controller for a fast action game: relative aiming, two thumbs, two players on a tablet | `slap-soccer/phone/`, `slap-soccer/couch/PhoneInput.cs` |
| Looks, hats, teams and maps chosen on the phone | `slap-soccer/couch/CouchDirector.cs` |
| How the phone design was reached, and what went wrong on real phones and networks | `slap-soccer/docs/COUCH_PLAN.md` |
| Turn-based co-op as one ordered stream of moves, with votes and mandatory seats | `dice-dragons/coop/CoopSession.cs`, `dice-dragons/docs/COOP_PROTOCOL.md` |
| Leaving, bots taking over, late joining and drift repair in a turn-based game | `dice-dragons/coop/`, `dice-dragons/core/CoopTests.cs` |
| Phones showing the player's own dice, with sounds | `dice-dragons/phone/`, `dice-dragons/couch/CouchDirector.cs` |
| Scaling fights for a party | `dice-dragons/core/CoopScaling.cs` |
