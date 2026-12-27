#!/usr/bin/env python3
"""ANJ's Super Easy Co-op: the setup tool. Python 3.8 or newer, nothing to install.

  python tools/coop.py detect  <project>              what engine it is, what it has already, greenfield or retrofit
  python tools/coop.py audit   <project> [--only DIR] the places that assume one player, with file:line and what to do
  python tools/coop.py config  <project> --players 4 --modes steam,lan,phones,controllers [...]   write the config
  python tools/coop.py install <project>              copy the right parts of the kit in (again after an update)
  python tools/coop.py doctor  <project>              check that everything's in place
  python tools/coop.py link                           make /make-coop available to Claude Code in every project

<project> may be the repository: a game in a folder below it is found.
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

KIT = Path(__file__).resolve().parent.parent
MODES = ["steam", "lan", "phones", "controllers"]
SKIP = {".git", ".vs", ".idea", "node_modules", "Library", "Temp", "Logs", "obj", "bin", "Build", "Builds", "dist", "build", ".godot", ".import",
        "UserSettings", "__pycache__", "com.anj.easycoop", "com.anj.easycoop.steam", "coop", "Binaries", "Intermediate", "Saved", "DerivedDataCache"}
# Bought and downloaded things, which nobody should edit for this.
THIRD_PARTY = {"plugins", "thirdparty", "third-party", "third_party", "3rdparty", "vendor", "addons", "textmesh pro", "standard assets", "samples", "packages",
               "photon", "mirror", "fishnet", "demigiant"}


class Problem(Exception):
    pass


# ---------- Finding out what the project is ----------

def walk(root, suffixes):
    for folder, folders, files in os.walk(root):
        folders[:] = sorted(f for f in folders if f not in SKIP and not f.startswith(".") and Path(folder, f) != KIT)
        for name in sorted(files):
            if name.endswith(suffixes):
                yield Path(folder) / name


def read(path):
    return path.read_text(encoding="utf-8", errors="replace")


def engine_of(folder):
    if (folder / "ProjectSettings" / "ProjectVersion.txt").exists() and (folder / "Assets").is_dir():
        return "unity"
    if (folder / "project.godot").exists():
        return "godot"
    if any(folder.glob("*.uproject")):
        return "unreal"
    if any(folder.glob("*.yyp")):
        return "gamemaker"
    if (folder / "main.lua").exists():
        return "love"
    if (folder / "index.html").exists() or (folder / "package.json").exists():
        return "web"
    if any(folder.glob("*.csproj")) or any(folder.glob("*.sln")):
        return "dotnet"
    return None


def find_project(where):
    """The game's own folder: the one given, or the only game below it."""
    root = Path(where).resolve()
    if not root.is_dir():
        raise Problem(f"There's no folder {root}")
    if root == KIT or KIT in root.parents and "examples" not in root.parts:
        raise Problem("That's the kit itself. Give the folder of the game.")
    if engine_of(root):
        return root, engine_of(root)
    found = []
    level = [root]
    for _ in range(3):
        below = []
        for folder in level:
            for f in sorted(p for p in folder.iterdir() if p.is_dir() and p.name not in SKIP and not p.name.startswith(".") and p != KIT):
                if engine_of(f):
                    found.append(f)
                else:
                    below.append(f)
        if found:
            break
        level = below
    if len(found) > 1:
        # A Unity game often has small tools next to it.
        games = [f for f in found if engine_of(f) in ("unity", "godot", "unreal", "gamemaker")]
        if len(games) != 1:
            raise Problem("There's more than one project here. Give one of: " + ", ".join(str(f) for f in found))
        found = games
    return (found[0], engine_of(found[0])) if found else (root, "unknown")


CODE = {"unity": (".cs",), "dotnet": (".cs",), "web": (".js", ".mjs", ".ts", ".tsx", ".jsx"), "godot": (".gd", ".cs"), "unreal": (".cpp", ".h"), "gamemaker": (".gml",), "love": (".lua",)}

NETCODE = [
    ("Unity Netcode for GameObjects", r"com\.unity\.netcode\.gameobjects"), ("Mirror", r"\bMirror\b.*NetworkBehaviour|using Mirror;"), ("FishNet", r"using FishNet"),
    ("Photon", r"using Photon|using Fusion;"), ("Steamworks.NET", r"com\.rlabrecque\.steamworks|SteamAPI\.Init\("), ("Facepunch.Steamworks", r"SteamClient\.Init\("),
    ("socket.io", r"socket\.io"), ("Colyseus", r"colyseus"), ("Godot multiplayer", r"@rpc|MultiplayerSpawner"),
]


def own(path, root):
    return not any(p.lower() in THIRD_PARTY for p in path.relative_to(root).parts[:-1])


def detect(root, engine):
    files = [f for f in walk(root, CODE.get(engine, (".cs", ".js", ".py", ".lua", ".gd", ".cpp", ".rs"))) if own(f, root)]
    text = {f: read(f) for f in files}
    lines = sum(t.count("\n") for t in text.values())
    info = {"project": str(root), "engine": engine, "code_files": len(files), "code_lines": lines}
    joined = "\n".join(text.values())
    for extra in (root / "Packages" / "manifest.json", root / "package.json"):
        if extra.exists():
            joined += "\n" + read(extra)
    info["existing_netcode"] = [name for name, pattern in NETCODE if re.search(pattern, joined)]
    if engine == "unity":
        version = re.search(r"m_EditorVersion: (\S+)", read(root / "ProjectSettings" / "ProjectVersion.txt"))
        info["engine_version"] = version.group(1) if version else "?"
        settings = root / "ProjectSettings" / "ProjectSettings.asset"
        handler = re.search(r"activeInputHandler: (\d)", read(settings)) if settings.exists() else None
        info["input"] = {"0": "old Input Manager", "1": "Input System", "2": "both"}.get(handler.group(1) if handler else "0")
        info["scenes_in_build"] = scenes(root)
        info["sync_hint"] = "turns" if len(re.findall(r"\b(EndTurn|NextTurn|CurrentTurn|TurnManager|turnIndex|isPlayerTurn)\b", joined)) > 3 else "realtime"
        info["steam_plugin"] = steam_plugin(root)
    elif engine == "godot":
        version = re.search(r'config/features=PackedStringArray\("([\d.]+)"', read(root / "project.godot"))
        info["engine_version"] = version.group(1) if version else "?"
    elif engine == "web":
        package = root / "package.json"
        deps = {}
        if package.exists():
            data = json.loads(read(package))
            deps = {**data.get("dependencies", {}), **data.get("devDependencies", {})}
        info["framework"] = [d for d in ("three", "phaser", "pixi.js", "babylonjs", "@babylonjs/core", "react", "vite", "webpack", "kaboom", "excalibur") if d in deps]
    started = lines >= 60 if engine != "unity" else lines >= 300 or bool(set(info["scenes_in_build"]) - {"SampleScene"} and files)
    info["kind_guess"] = "a game that's there already (retrofit)" if started else "new (greenfield)"
    config = config_path(root, engine)
    info["kit_installed"] = config.exists()
    info["config"] = str(config)
    info["kit_support"] = {
        "unity": "full: every mode, spawning, sync, cameras, menu",
        "web": "full, except Steam: phones, controllers and other PCs on the network",
        "dotnet": "the C# core (seats, phones, LAN); the game does its own drawing and spawning. Steam needs a transport of your own",
        "godot": "C# projects: the C# core. GDScript: the phone page and its protocol (docs/OTHER_ENGINES.md)",
    }.get(engine, "the phone page and its protocol (docs/OTHER_ENGINES.md)")
    return info


def scenes(root):
    settings = root / "ProjectSettings" / "EditorBuildSettings.asset"
    if not settings.exists():
        return []
    return [Path(p).stem for on, p in re.findall(r"enabled: (\d)\s+path: (.+)", read(settings)) if on == "1"]


def steam_plugin(root):
    """The Steam library that's in the project already, if any."""
    for folder in (root / "Assets", root / "Packages"):
        for found in folder.rglob("Facepunch.Steamworks*.dll") if folder.is_dir() else ():
            if "com.anj.easycoop.steam" not in found.parts:
                return "Facepunch.Steamworks"
        for found in folder.rglob("*teamworks.NET*") if folder.is_dir() else ():
            return "Steamworks.NET"
    manifest = root / "Packages" / "manifest.json"
    return "Steamworks.NET" if manifest.exists() and "steamworks.net" in read(manifest) else None


# ---------- What assumes one player ----------

AUDIT = {
    ".cs": [
        ("Input read from the device", r"\bInput\.(Get\w+|mousePosition|anyKey\w*|touches|touchCount)|\b(Keyboard|Mouse|Gamepad|Touchscreen)\.current|\bInputAction\b.*\.(ReadValue|WasPressed|IsPressed|triggered)",
         "Read the character's own seat: GetComponent<CoopEntity>().Input (TakePress in FixedUpdate). Leave menus alone."),
        ("The one player", r"Find(GameObject|GameObjects)?WithTag\(\s*\"Player\"|Find(First|Any)?ObjectOfType<\w*(Player|Hero|Character)\w*>|\b(Player|Hero|Character)\w*\.[Ii]nstance\b",
         "Enemies and turrets: Coop.NearestPlayer(position). UI: a loop over Coop.Players. Triggers: the CoopEntity that touched it."),
        ("A single static player", r"static\s+(?:\w+\s+)*\w*(Player|Hero|Character)\w*\s+[Ii]nstance\b", "There are several now. Keep it only for things there's one of (a score, a music player)."),
        ("Something is made", r"\bInstantiate\s*\(", "Shared things (enemies, bullets that hit, loot): Coop.Spawn, on the host. Effects and UI: leave them."),
        ("Something is removed", r"(?<!\w)(?:Object\.|GameObject\.)?Destroy\s*\(", "Shared things: Coop.Despawn, on the host. Effects and UI: leave them."),
        ("Health and death", r"\b(TakeDamage|ApplyDamage|GameOver|OnDeath|Die|PlayerDied)\s*\(", "The host decides. Players: CoopHealth, or Ask(\"hurt\") to the host. The game ends when everyone's down, not one."),
        ("The scene changes", r"SceneManager\.LoadScene(Async)?\s*\(", "Everyone goes together: Coop.LoadScene on the host, or Coop.Session.EndGame."),
        ("Time stops or slows", r"Time\.timeScale\s*=(?!=)", "Pause: Coop.Session.SetPaused. Hit-stop online: leave it off, or only on the PC that sees it, for effects."),
        ("Chance", r"(?<![\w.])(UnityEngine\.)?Random\.(Range|value|insideUnit\w+|onUnit\w+|rotation)\b|new\s+(System\.)?Random\s*\(", "Fine on the host. In rules that every PC runs: CoopRandom from Coop.Session.Seed."),
        ("The camera", r"\bCamera\.main\b|CinemachineVirtualCamera|\bCinemachineCamera\b", "Shared view: CoopCamera. Split: CoopSplitScreen. Aiming by mouse: seat.Input.AimX/AimY."),
        ("Saving", r"\bPlayerPrefs\.Set|File\.Write|BinaryFormatter", "Only the host saves shared progress. A player's own settings stay on their PC."),
        ("The mouse is caught", r"Cursor\.(lockState|visible)\s*=", "Only while a keyboard player at this PC is playing, and never in the lobby."),
    ],
    ".js": [
        ("Input read from the device", r"addEventListener\(\s*[\"'`](key(down|up|press)|mouse(down|move|up)|pointer(down|move|up)|touch(start|move|end))|\bon(keydown|keyup|mousedown)\s*=|getGamepads\(",
         "Read p.input and p.pressed(\"A\") for each p of coop.playing. Leave menus alone."),
        ("The one player", r"\b(const|let|var)\s+(player|hero)\b|\bthis\.(player|hero)\s*=", "A Map from seat id to player, filled on \"join\" and \"leave\"."),
        ("Chance", r"Math\.random\(", "Fine: the game runs on the host's screen only."),
        ("Time stops", r"\bpaused\s*=(?!=)", "coop.pause(true), so everyone stops."),
        ("Death and the end", r"\b(gameOver|die|takeDamage)\s*\(", "The game ends when everyone's down, not one."),
        ("Saving", r"localStorage\.(setItem|\w+\s*=)", "Only the host saves shared progress."),
    ],
    ".gd": [
        ("Input read from the device", r"\bInput\.(is_action\w*|get_vector|get_axis|get_action_strength|is_key_pressed|get_last_mouse\w*)|event\.is_action", "Read the player's own seat."),
        ("The one player", r"get_first_node_in_group\(\s*[\"']player|get_node\([\"'][^\"']*[Pp]layer|\$[\w/]*Player\b", "The nearest of all players, or a loop over them."),
        ("Something is made or removed", r"\.instantiate\(|\bqueue_free\(", "Shared things: only on the host."),
        ("The scene changes", r"change_scene_to\w*\(|reload_current_scene\(", "Everyone goes together."),
        ("Time stops or slows", r"\.paused\s*=|Engine\.time_scale\s*=", "For everyone, or not at all."),
        ("Chance", r"\brand[if]?(_range|n)?\(|\.pick_random\(", "Only on the host, or from a shared seed."),
        ("Saving", r"FileAccess\.open|ResourceSaver\.save", "Only the host saves shared progress."),
    ],
}
for same in (".mjs", ".ts", ".tsx", ".jsx"):
    AUDIT[same] = AUDIT[".js"]


def audit(root, engine, only, most):
    start = root / only if only else root
    if not start.exists():
        raise Problem(f"There's no {start}")
    hits, advice, files = {}, {}, 0
    for path in walk(start, CODE.get(engine, tuple(AUDIT))):
        if path.suffix not in AUDIT or not (only or own(path, root)) or {"Editor", "Tests"} & set(path.relative_to(root).parts):
            continue
        files += 1
        for number, line in enumerate(read(path).splitlines(), 1):
            if line.lstrip().startswith(("//", "#", "*", "///")):
                continue
            for name, pattern, fix in AUDIT[path.suffix]:
                if re.search(pattern, line):
                    hits.setdefault(name, []).append((path.relative_to(root).as_posix(), number, line.strip()[:110]))
                    advice[name] = fix
    total = sum(map(len, hits.values()))
    order = list(dict.fromkeys(name for rules in AUDIT.values() for name, _, _ in rules))  # what matters most first
    print(f"{total} places in {files} files of {start} assume one player, one screen or one PC.\n")
    for name, places in sorted(hits.items(), key=lambda h: order.index(h[0])):
        print(f"## {name} ({len(places)})\n{advice[name]}")
        for path, number, line in places[:most]:
            print(f"- {path}:{number}  `{line}`")
        if len(places) > most:
            print(f"- ...and {len(places) - most} more (--most 0 for all)")
        print()
    if engine == "unity" and not only:
        print("Bought assets are left out by folder name. If the game's code is in one folder, use --only Assets/<that folder>.")


# ---------- The config ----------

def config_path(root, engine):
    return root / "Assets" / "Resources" / "EasyCoop" / "config.json" if engine == "unity" else root / "easycoop.json"


BUTTONS = ["A", "B", "X", "Y", "L", "R", "L2", "R2", "Start", "Select", "Up", "Down", "Left", "Right"]
CHOICES = {"sync": ["realtime", "turns"], "view": ["shared", "split"], "death": ["revive", "respawn", "shared", "out"], "menu": ["auto", "button", "off"]}
LAYOUTS = ["stick", "twinstick", "pad", "choices"]
KEYS = {"gameId", "title", "protocol", "maxPlayers", "minPlayers", "modes", "steamAppId", "sync", "view", "death", "reviveSeconds", "bleedOutSeconds", "reviveHealth", "respawnSeconds", "dropIn", "botsFillAway", "awaySeconds", "phone",
        "characters", "repeatCharacters", "emotes", "playerPrefab", "menu", "scenes", "scaling"}


def check_config(c):
    """What's wrong with a config. The same rules as CoopConfig.cs and readConfig in session.js."""
    wrong = [f'"{k}" isn\'t a setting (docs/CONFIG.md has the list)' for k in c if k not in KEYS]
    if not re.fullmatch(r"[a-z0-9][a-z0-9-]{1,40}", str(c.get("gameId", ""))):
        wrong.append('"gameId" has to be short, lower case, and your own, like "dice-dragons"')
    most = c.get("maxPlayers", 4)
    if not isinstance(most, int) or not 1 <= most <= 64:
        wrong.append('"maxPlayers" has to be 1 to 64')
    elif not 1 <= c.get("minPlayers", 1) <= most:
        wrong.append('"minPlayers" has to be between 1 and maxPlayers')
    modes = c.get("modes", {})
    wrong += [f'"modes" has no "{m}"' for m in modes if m not in MODES]
    if not any(modes.values()):
        wrong.append('no "modes" are on: ' + ", ".join(MODES))
    for key, allowed in CHOICES.items():
        if c.get(key, allowed[0]) not in allowed:
            wrong.append(f'"{key}" has to be one of {", ".join(allowed)}')
    phone = c.get("phone", {})
    if phone.get("layout", "stick") not in LAYOUTS:
        wrong.append(f'"phone.layout" has to be one of {", ".join(LAYOUTS)}')
    wrong += [f'the phone button "{b.get("id")}" isn\'t one of {", ".join(BUTTONS)}' for b in phone.get("buttons", []) if b.get("id") not in BUTTONS]
    return wrong


def make_config(root, engine, a):
    path = config_path(root, engine)
    c = json.loads(read(path)) if path.exists() else {}
    title = a.title or c.get("title") or root.name.replace("-", " ").replace("_", " ").title()
    slug = re.sub(r"[^a-z0-9]+", "-", title.lower()).strip("-") or "my-game"
    c.setdefault("gameId", slug[:41])
    c["title"] = title
    c.setdefault("protocol", 1)
    if a.players or "maxPlayers" not in c:
        c["maxPlayers"] = a.players or 4
    c.setdefault("minPlayers", 1)
    if a.modes:
        wanted = MODES if a.modes == "all" else [m.strip() for m in a.modes.split(",")]
        unknown = [m for m in wanted if m not in MODES]
        if unknown:
            raise Problem(f"Unknown modes: {', '.join(unknown)}. Use {', '.join(MODES)} or all.")
        c["modes"] = {m: m in wanted for m in MODES}
    c.setdefault("modes", {m: m != "steam" for m in MODES})
    if engine != "unity" and c["modes"].get("steam"):
        print("Note: the kit's Steam part is for Unity. In this engine the mode needs a transport of your own (docs/OTHER_ENGINES.md).")
    if a.steam_app_id or c["modes"].get("steam"):
        c["steamAppId"] = a.steam_app_id or c.get("steamAppId", 480)
    for key in CHOICES:
        if getattr(a, key):
            c[key] = getattr(a, key)
        c.setdefault(key, CHOICES[key][0])
    phone = c.setdefault("phone", {})
    if a.layout:
        phone["layout"] = a.layout
    phone.setdefault("layout", "choices" if c["sync"] == "turns" else "stick")
    phone.setdefault("hostName", re.sub(r"[^a-z0-9]", "", slug)[:12] or "game")
    if a.buttons:
        phone["buttons"] = [dict(zip(("id", "label"), b.split("=", 1))) if "=" in b else {"id": b, "label": b} for b in a.buttons.split(",")]
    phone.setdefault("buttons", [] if phone["layout"] == "choices" else [{"id": "A", "label": "JUMP"}, {"id": "X", "label": "ATTACK"}])
    if a.player_prefab:
        c["playerPrefab"] = a.player_prefab
    if a.game_scene or a.lobby_scene:
        c["scenes"] = {**c.get("scenes", {}), **{k: v for k, v in (("game", a.game_scene), ("lobby", a.lobby_scene)) if v}}
    c.setdefault("scaling", {"enemyHealth": 0.6, "enemyCount": 0.35})
    wrong = check_config(c)
    if wrong:
        raise Problem("\n".join(wrong))
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(c, indent=2) + "\n", encoding="utf-8", newline="\n")
    print(f"Wrote {path}")


def load_config(root, engine):
    path = config_path(root, engine)
    if not path.exists():
        raise Problem(f"There's no config yet at {path}. Run: coop.py config {root} --players 4 --modes phones,controllers,lan")
    try:
        c = json.loads(read(path))
    except json.JSONDecodeError as e:
        raise Problem(f"{path} isn't valid JSON: {e}")
    wrong = check_config(c)
    if wrong:
        raise Problem(f"{path}:\n" + "\n".join(wrong))
    return c


# ---------- Installing ----------

def replace_folder(source, target, leave_out=()):
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(source, target, ignore=lambda folder, names: [n for n in names if n.replace(".meta", "") in leave_out or n in ("node_modules", "test")])
    print(f"  {target}")


def copy_phone_page(target):
    """The page is replaced, except theme.css: that's the game's own look."""
    target.mkdir(parents=True, exist_ok=True)
    for f in sorted((KIT / "phone").iterdir()):
        if f.name == "theme.css" and (target / f.name).exists():
            continue
        shutil.copy2(f, target / f.name)
    print(f"  {target}")


def install(root, engine, into):
    c = load_config(root, engine)
    print("Installing:")
    if engine == "unity":
        install_unity(root, c)
    elif engine == "web":
        target = root / (into or "coop")
        replace_kept_theme(KIT / "web", target)
        print(f"\nStart it with: node {target.relative_to(root).as_posix()}/server.mjs --game <the built game's folder> --config easycoop.json")
    elif engine == "dotnet" or (engine == "godot" and any(root.glob("*.csproj"))):
        # Under the project's folder, so its .csproj compiles them with the rest.
        target = root / (into or "coop")
        replace_folder(KIT / "unity" / "com.anj.easycoop" / "Runtime" / "Core", target / "Core")
        for extra in list((target / "Core").rglob("*.meta")) + list((target / "Core").rglob("*.asmdef")):
            extra.unlink()
        copy_phone_page(target / "Phone")
        print("\nWire it up as in docs/OTHER_ENGINES.md. The phone page has to be copied next to the build.")
    else:
        copy_phone_page(root / (into or "coop") / "Phone")
        shutil.copy2(KIT / "docs" / "PHONE_PROTOCOL.md", root / (into or "coop"))
        print("\nThis engine gets the phone page and its protocol. Follow docs/OTHER_ENGINES.md.")


def replace_kept_theme(source, target):
    theme = target / "phone" / "theme.css"
    kept = theme.read_bytes() if theme.exists() else None
    replace_folder(source, target)
    copy_phone_page(target / "phone")
    if kept is not None:
        theme.write_bytes(kept)


def install_unity(root, c):
    version = re.search(r"m_EditorVersion: (\d+)\.(\d+)", read(root / "ProjectSettings" / "ProjectVersion.txt"))
    if version and (int(version.group(1)), int(version.group(2))) < (2021, 3):
        raise Problem("The kit needs Unity 2021.3 or newer. Upgrade the project first.")
    packages = root / "Packages"
    replace_folder(KIT / "unity" / "com.anj.easycoop", packages / "com.anj.easycoop")
    steam = packages / "com.anj.easycoop.steam"
    if not c["modes"].get("steam"):
        if steam.exists():
            shutil.rmtree(steam)
            print(f"  (took {steam} out: Steam is off)")
    else:
        library = steam_plugin(root)
        if library == "Steamworks.NET":
            print("  The project has Steamworks.NET, which can't be in one build with Facepunch.Steamworks, so the Steam part was NOT installed.\n"
                  "  Either take Steamworks.NET out, or write ICoopTransport and ICoopOnlineService over it (docs/STEAM.md).")
        else:
            replace_folder(KIT / "unity" / "com.anj.easycoop.steam", steam, leave_out=("Plugins",) if library else ())
            if library:
                print("  (with the Facepunch.Steamworks the project already has)")
    page = root / "Assets" / "StreamingAssets" / "EasyCoop" / "Phone"
    if c["modes"].get("phones"):
        copy_phone_page(page)
    settings = root / "ProjectSettings" / "ProjectSettings.asset"
    text = settings.read_bytes().decode("utf-8") if settings.exists() else ""
    if re.search(r"activeInputHandler: 0", text):
        settings.write_bytes(re.sub(r"activeInputHandler: 0", "activeInputHandler: 2", text).encode("utf-8"))
        print("  Input: both the old and the new input are on now (the editor has to restart once)")
    print("\nOpen the project in Unity, let it import, and run the menu Easy Co-op/Check Project.")


def doctor(root, engine):
    wrong = []
    try:
        c = load_config(root, engine)
    except Problem as e:
        print(e)
        return 1
    here = []
    if engine == "unity":
        need = [root / "Packages" / "com.anj.easycoop" / "package.json"]
        if c["modes"].get("phones"):
            need.append(root / "Assets" / "StreamingAssets" / "EasyCoop" / "Phone" / "index.html")
        if c["modes"].get("steam"):
            need.append(root / "Packages" / "com.anj.easycoop.steam" / "package.json")
            if not steam_plugin(root):
                need.append(root / "Packages" / "com.anj.easycoop.steam" / "Plugins" / "Facepunch.Steamworks" / "Facepunch.Steamworks.Win64.dll")
        here = need
        settings = root / "ProjectSettings" / "ProjectSettings.asset"
        if settings.exists() and "activeInputHandler: 0" in read(settings):
            wrong.append("The project uses only the old Input Manager. Run install again.")
        for key, scene in c.get("scenes", {}).items():
            if scene and Path(scene).stem not in scenes(root):
                wrong.append(f'The {key} scene "{scene}" isn\'t in the build settings ({", ".join(scenes(root)) or "none are"}).')
        prefab = c.get("playerPrefab")
        if prefab:
            found = [p for p in (root / "Assets").rglob(prefab + ".prefab")]
            guid = re.search(r"guid: (\w+)", read(KIT / "unity" / "com.anj.easycoop" / "Runtime" / "Unity" / "CoopEntity.cs.meta")).group(1)
            if not found:
                wrong.append(f"There's no prefab named {prefab}.")
            elif guid not in read(found[0]):
                wrong.append(f"{found[0]} has no CoopEntity on it.")
    elif engine == "web":
        found = [p.parent for p in root.rglob("coop.js") if "node_modules" not in p.parts]
        if not found:
            wrong.append("The kit isn't here (coop.js). Run install.")
        else:
            here = [found[0] / "server.mjs", found[0] / "phone" / "index.html"]
    wrong += [f"{f} is missing. Run install." for f in here if not f.exists()]
    ignored = subprocess.run(["git", "-C", str(root), "check-ignore", *map(str, here)], capture_output=True, text=True) if here and shutil.which("git") else None
    if ignored and ignored.stdout.strip():
        wrong.append(".gitignore leaves these out, so the next clone won't have them:\n  " + ignored.stdout.strip().replace("\n", "\n  "))
    for w in wrong:
        print("- " + w)
    if not wrong:
        print("Everything's in place.")
    return 1 if wrong else 0


def link():
    source = KIT / "skills" / "make-coop"
    target = Path.home() / ".claude" / "skills" / "make-coop"
    if target.exists() or target.is_symlink():
        if target.resolve() == source.resolve():
            print(f"Already linked: {target}")
            return
        raise Problem(f"There's something else at {target}. Move it away first.")
    target.parent.mkdir(parents=True, exist_ok=True)
    if os.name == "nt":  # a junction needs no administrator, a symlink does
        subprocess.run(["cmd", "/c", "mklink", "/J", str(target), str(source)], check=True, stdout=subprocess.DEVNULL)
    else:
        target.symlink_to(source, target_is_directory=True)
    print(f"Linked {target}. In any project, say: make my game co-op")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    parts = {name: commands.add_parser(name) for name in ("detect", "audit", "config", "install", "doctor", "link")}
    for name, p in parts.items():
        if name != "link":
            p.add_argument("project")
    parts["audit"].add_argument("--only", help="look only in this folder of the project")
    parts["audit"].add_argument("--most", type=int, default=12, help="lines per heading, 0 for all")
    parts["install"].add_argument("--into", help='web and C#: the folder to put it in, in place of "coop" (src/coop for a bundler)')
    p = parts["config"]
    p.add_argument("--players", type=int)
    p.add_argument("--modes", help="steam,lan,phones,controllers or all")
    p.add_argument("--title")
    p.add_argument("--steam-app-id", type=int)
    p.add_argument("--layout", choices=LAYOUTS, help="what the phones show")
    p.add_argument("--buttons", help='on the phones: "A=JUMP,X=ATTACK"')
    p.add_argument("--player-prefab")
    p.add_argument("--game-scene")
    p.add_argument("--lobby-scene")
    for key, allowed in CHOICES.items():
        p.add_argument("--" + key, choices=allowed)
    a = parser.parse_args()
    if a.command == "link":
        return link()
    root, engine = find_project(a.project)
    if a.command == "detect":
        print(json.dumps(detect(root, engine), indent=2))
    elif a.command == "audit":
        audit(root, engine, a.only, a.most or 10 ** 9)
    elif a.command == "config":
        make_config(root, engine, a)
    elif a.command == "install":
        install(root, engine, a.into)
    elif a.command == "doctor":
        return doctor(root, engine)


if __name__ == "__main__":
    try:
        sys.exit(main() or 0)
    except Problem as e:
        print(e, file=sys.stderr)
        sys.exit(1)
