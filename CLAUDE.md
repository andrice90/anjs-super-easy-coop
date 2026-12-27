# ANJ's Super Easy Co-op: notes for agents

**If you were sent here to make a game co-op**, read `skills/make-coop/SKILL.md` and follow it. The game is the user's other project, not this repository. Don't change anything here for one game.

**If you're working on the kit itself:**

- `unity/com.anj.easycoop/Runtime/Core/` is plain C# with no engine in it: C# 9, .NET Standard 2.1, no file-scoped namespaces or records, since Unity 2021.3 has to compile it.
- `web/session.js` has the same rules as `CoopSession.cs`, and both use `phone/`. Change a rule in both. The formats are in `docs/PROTOCOL.md` and `docs/PHONE_PROTOCOL.md`: raise `WireVersion` when the first changes.
- After adding or moving a file under `unity/`, run `python3 tools/make_metas.py`.
- `reference/` is a copy of two finished games' code, to read. It isn't used by anything.
- Checks, all of them quick (the first needs the .NET 8 SDK, the web ones Node 22, the last Playwright):

```bash
dotnet run --project dotnet/Tests             # the core: network, phones, turns, party rules
dotnet run --project dotnet/UnitySim          # the Unity scripts on an imitation of the engine
dotnet build dotnet/UnityCheck -p:Steam=1     # do they compile against Unity's own assemblies
python3 -m unittest discover tools            # the setup tool
node --test web/test/session.test.mjs         # the JavaScript rules
node web/test/e2e.cjs                         # real browsers: big screen, phones, a guest PC
```

None of these is Unity. After a change to the Unity side, also open a project with the kit in the editor.
