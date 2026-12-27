using System;
using System.Collections.Generic;

namespace EasyCoop
{
    /// <summary>
    /// The answers from first-time setup (easycoop.json). The format is documented in docs/CONFIG.md, and tools/coop.py
    /// writes and checks it.
    /// </summary>
    public sealed class CoopConfig
    {
        /// <summary>Short and unique ("dice-dragons"). Lobbies and LAN games of any other game are ignored.</summary>
        public string GameId = "my-game";
        public string Title = "My Game";
        /// <summary>Raise it whenever the rules or messages change, so mismatched builds refuse each other cleanly.</summary>
        public int Protocol = 1;
        public int MaxPlayers = 4, MinPlayers = 1;

        public bool Steam, Lan, Phones, Controllers;
        public uint SteamAppId = 480;

        /// <summary>"realtime" (things move by themselves) or "turns" (a stream of moves, the same rules on every PC).</summary>
        public string Sync = "realtime";
        /// <summary>"shared" (one camera frames everyone) or "split".</summary>
        public string View = "shared";
        /// <summary>"revive", "respawn", "shared" (one health pool) or "out" (until the next round).</summary>
        public string Death = "revive";
        /// <summary>For "revive": how long a friend has to stay, how long the one who's down can wait, and the share of health they get up with.</summary>
        public double ReviveSeconds = 3, BleedOutSeconds = 30, ReviveHealth = 0.5;
        /// <summary>For "respawn".</summary>
        public double RespawnSeconds = 5;
        public bool DropIn = true;
        /// <summary>A bot plays for someone who dropped out, once AwaySeconds are up.</summary>
        public bool BotsFillAway = true;
        public double AwaySeconds = 25;

        /// <summary>"stick", "twinstick", "pad" (relative touchpad) or "choices" (buttons the game deals out).</summary>
        public string PhoneLayout = "stick";
        public readonly List<PhoneButton> PhoneButtons = new List<PhoneButton>();
        /// <summary>The .local name phones can type ("dice" gives dice.local).</summary>
        public string PhoneHostName = "game";

        public readonly List<string> Characters = new List<string>();
        /// <summary>One character each, or may two players pick the same one?</summary>
        public bool RepeatCharacters = true;
        public readonly List<string> Emotes = new List<string>();

        /// <summary>The prefab every player gets, at a CoopSpawnPoint. Empty: the game puts players in by itself.</summary>
        public string PlayerPrefab = "";
        /// <summary>The kit's own menu: "auto" (up at the start), "button" (when the game calls CoopMenu.Show) or "off".</summary>
        public string Menu = "auto";
        /// <summary>The scene a started game loads on every PC. Empty: the game handles it.</summary>
        public string GameScene = "";
        /// <summary>The scene to go back to for the lobby. Empty: stay where you are.</summary>
        public string LobbyScene = "";

        readonly Dictionary<string, double> scaling = new Dictionary<string, double>();

        public struct PhoneButton
        {
            public CoopButton Id;
            public string Label;
        }

        /// <summary>
        /// How much bigger a number gets with this many players: 1 plus the config's share for each player past the first.
        /// Scale("enemyHealth", 3) with "enemyHealth": 0.5 is 2. An unknown name is always 1, so solo and co-op agree.
        /// </summary>
        public double Scale(string what, int players) =>
            scaling.TryGetValue(what, out double per) ? 1 + per * Math.Max(0, players - 1) : 1;

        public static readonly string[] PlayerColors =
        {
            "#ff5447", "#3b80ff", "#61c245", "#fac233", "#b26bff", "#ff8a2b", "#33b3a8", "#ff6fb5",
            "#a0d911", "#8d6e63", "#7f8cff", "#c0c6d4",
        };

        public static CoopConfig Parse(string text)
        {
            var j = Json.Parse(text);
            var c = new CoopConfig();
            c.GameId = j.Get("gameId").Str(c.GameId);
            c.Title = j.Get("title").Str(c.Title);
            c.Protocol = j.Get("protocol").Int(c.Protocol);
            c.MaxPlayers = Math.Max(1, Math.Min(64, j.Get("maxPlayers").Int(c.MaxPlayers)));
            c.MinPlayers = Math.Max(1, Math.Min(c.MaxPlayers, j.Get("minPlayers").Int(c.MinPlayers)));
            var modes = j.Get("modes");
            c.Steam = modes.Get("steam").Bool();
            c.Lan = modes.Get("lan").Bool();
            c.Phones = modes.Get("phones").Bool();
            c.Controllers = modes.Get("controllers").Bool();
            c.SteamAppId = (uint)Math.Max(0, j.Get("steamAppId").Num(c.SteamAppId));
            c.Sync = OneOf(j, "sync", c.Sync, "realtime", "turns");
            c.View = OneOf(j, "view", c.View, "shared", "split");
            c.Death = OneOf(j, "death", c.Death, "revive", "respawn", "shared", "out");
            c.ReviveSeconds = Math.Max(0.1, j.Get("reviveSeconds").Num(c.ReviveSeconds));
            c.BleedOutSeconds = Math.Max(1, j.Get("bleedOutSeconds").Num(c.BleedOutSeconds));
            c.ReviveHealth = Math.Max(0, Math.Min(1, j.Get("reviveHealth").Num(c.ReviveHealth)));
            c.RespawnSeconds = Math.Max(0, j.Get("respawnSeconds").Num(c.RespawnSeconds));
            c.DropIn = j.Get("dropIn").Bool(c.DropIn);
            c.BotsFillAway = j.Get("botsFillAway").Bool(c.BotsFillAway);
            c.AwaySeconds = Math.Max(0, j.Get("awaySeconds").Num(c.AwaySeconds));
            var phone = j.Get("phone");
            c.PhoneLayout = OneOf(phone, "layout", c.PhoneLayout, "stick", "twinstick", "pad", "choices");
            c.PhoneHostName = phone.Get("hostName").Str(c.PhoneHostName);
            foreach (var b in phone.Get("buttons").Items)
            {
                if (!Enum.TryParse(b.Get("id").Str(), false, out CoopButton id))
                    throw new FormatException("easycoop.json: phone button \"" + b.Get("id").Str() + "\" isn't one of " + string.Join(", ", Enum.GetNames(typeof(CoopButton))));
                c.PhoneButtons.Add(new PhoneButton { Id = id, Label = b.Get("label").Str(id.ToString()) });
            }
            foreach (var v in j.Get("characters").Items) c.Characters.Add(v.Str());
            c.RepeatCharacters = j.Get("repeatCharacters").Bool(c.RepeatCharacters);
            foreach (var v in j.Get("emotes").Items) c.Emotes.Add(v.Str());
            c.PlayerPrefab = j.Get("playerPrefab").Str();
            c.Menu = OneOf(j, "menu", c.Menu, "auto", "button", "off");
            c.GameScene = j.Get("scenes").Get("game").Str();
            c.LobbyScene = j.Get("scenes").Get("lobby").Str();
            foreach (var p in j.Get("scaling").Pairs) c.scaling[p.Key] = p.Value.Num();
            return c;
        }

        static string OneOf(Json j, string key, string fallback, params string[] allowed)
        {
            string v = j.Get(key).Str(fallback);
            if (Array.IndexOf(allowed, v) < 0)
                throw new FormatException("easycoop.json: \"" + key + "\" is \"" + v + "\", expected one of " + string.Join(", ", allowed));
            return v;
        }
    }
}
