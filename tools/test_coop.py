"""python3 -m unittest discover tools"""
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

TOOL = Path(__file__).with_name("coop.py")


class CoopTool(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.root = Path(self.folder.name) / "game"
        self.root.mkdir()

    def tearDown(self):
        self.folder.cleanup()

    def run_tool(self, *args, ok=True):
        r = subprocess.run([sys.executable, str(TOOL), *map(str, args)], capture_output=True, text=True)
        self.assertEqual(ok, r.returncode == 0, r.stdout + r.stderr)
        return r.stdout + r.stderr

    def unity(self, version="2022.3.10f1", handler=0):
        for d in ("Assets", "Packages", "ProjectSettings"):
            (self.root / d).mkdir()
        (self.root / "ProjectSettings/ProjectVersion.txt").write_text(f"m_EditorVersion: {version}\n")
        (self.root / "ProjectSettings/ProjectSettings.asset").write_bytes(f"PlayerSettings:\r\n  activeInputHandler: {handler}\r\n".encode())
        (self.root / "Packages/manifest.json").write_text("{}")

    def test_unity_install_twice(self):
        self.unity()
        self.run_tool("config", self.root, "--modes", "all", "--players", "6")
        self.run_tool("install", self.root)
        self.assertTrue((self.root / "Packages/com.anj.easycoop.steam/Plugins/Facepunch.Steamworks/redistributable_bin/win64/steam_api64.dll").exists())
        self.assertIn(b"activeInputHandler: 2\r\n", (self.root / "ProjectSettings/ProjectSettings.asset").read_bytes())
        theme = self.root / "Assets/StreamingAssets/EasyCoop/Phone/theme.css"
        theme.write_text(":root{--go:red}")
        old = self.root / "Packages/com.anj.easycoop/Runtime/Old.cs"
        old.write_text("")
        self.run_tool("install", self.root)
        self.assertEqual(":root{--go:red}", theme.read_text(), "the game's own look is kept")
        self.assertFalse(old.exists(), "files of an older version go")
        self.run_tool("doctor", self.root)
        # Changing their mind keeps the other answers.
        self.run_tool("config", self.root, "--modes", "controllers")
        self.assertEqual(6, json.loads((self.root / "Assets/Resources/EasyCoop/config.json").read_text())["maxPlayers"])
        self.run_tool("install", self.root)
        self.assertFalse((self.root / "Packages/com.anj.easycoop.steam").exists())

    def test_steam_library_thats_there_already(self):
        self.unity(handler=1)
        self.run_tool("config", self.root, "--modes", "steam")
        (self.root / "Assets/Plugins").mkdir()
        (self.root / "Assets/Plugins/Facepunch.Steamworks.Win64.dll").write_text("")
        self.run_tool("install", self.root)
        self.assertTrue((self.root / "Packages/com.anj.easycoop.steam/Runtime").exists())
        self.assertFalse((self.root / "Packages/com.anj.easycoop.steam/Plugins").exists())
        self.assertFalse((self.root / "Packages/com.anj.easycoop.steam/Plugins.meta").exists())
        self.assertIn(b"activeInputHandler: 1", (self.root / "ProjectSettings/ProjectSettings.asset").read_bytes())
        self.run_tool("doctor", self.root)

    def test_old_unity_and_bad_answers(self):
        self.unity("2019.4.1f1")
        self.assertIn("Unknown modes", self.run_tool("config", self.root, "--modes", "telepathy", ok=False))
        self.assertIn("isn't one of", self.run_tool("config", self.root, "--buttons", "Z=ZAP", ok=False))
        self.assertIn("no config yet", self.run_tool("install", self.root, ok=False))
        self.run_tool("config", self.root)
        self.assertIn("2021.3", self.run_tool("install", self.root, ok=False))

    def test_web(self):
        (self.root / "index.html").write_text("")
        (self.root / "game.js").write_text('let player = {};\naddEventListener("keydown", go);\n// Math.random() in a comment\n')
        self.assertIn('"engine": "web"', self.run_tool("detect", self.root.parent))
        found = self.run_tool("audit", self.root)
        self.assertIn("game.js:1", found)
        self.assertIn("game.js:2", found)
        self.assertNotIn("game.js:3", found)
        self.run_tool("config", self.root, "--modes", "phones,controllers")
        self.assertIn("isn't here", self.run_tool("doctor", self.root, ok=False))
        self.run_tool("install", self.root, "--into", "src/coop")
        self.assertTrue((self.root / "src/coop/phone/index.html").exists())
        self.run_tool("doctor", self.root)
        self.assertNotIn("src/coop", self.run_tool("audit", self.root))

    def test_ignored_files_are_noticed(self):
        self.unity(handler=1)
        self.run_tool("config", self.root, "--modes", "lan")
        self.run_tool("install", self.root)
        subprocess.run(["git", "init", "-q", str(self.root)], check=True)
        (self.root / ".gitignore").write_text("Packages/\n")
        self.assertIn(".gitignore", self.run_tool("doctor", self.root, ok=False))


if __name__ == "__main__":
    unittest.main()
