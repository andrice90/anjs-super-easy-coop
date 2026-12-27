using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EasyCoop
{
    /// <summary>
    /// Runs the session inside Unity: ticks it before everything else, loads scenes, and holds the devices, the spawned things and
    /// the menu. Made by itself at startup when the config is there.
    /// </summary>
    [DefaultExecutionOrder(-10000)]
    [DisallowMultipleComponent]
    public sealed class CoopManager : MonoBehaviour
    {
        public const string ConfigPath = "EasyCoop/config", PhoneFolder = "EasyCoop/Phone";
        const float SceneWait = 20f;

        public CoopSession Session { get; private set; }
        public LocalDevices Devices { get; private set; }
        public CoopWorldView View { get; private set; }
        /// <summary>Health and revives (host only), used by CoopHealth.</summary>
        public PartyRules Party { get; private set; }
        public LanDiscovery LanGames { get; private set; }
        /// <summary>The last thing that went wrong, for the menu.</summary>
        public string Notice = "";

        readonly List<Seat> waiting = new List<Seat>();
        LanDiscovery announcing;
        LanDiscovery.Game announcement;
        bool ready;
        float timeScale = 1f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Boot()
        {
            var file = Resources.Load<TextAsset>(ConfigPath);
            if (file == null) return;
            CoopLog.Info = m => Debug.Log("[Co-op] " + m);
            CoopLog.Warn = m => Debug.LogWarning("[Co-op] " + m);
            CoopLog.Error = m => Debug.LogError("[Co-op] " + m);
            CoopConfig config;
            try { config = CoopConfig.Parse(file.text); }
            catch (FormatException e) { Debug.LogError("[Co-op] Resources/" + ConfigPath + ".json: " + e.Message); return; }
            var go = new GameObject("Co-op");
            DontDestroyOnLoad(go);
            var manager = go.AddComponent<CoopManager>();
            manager.Begin(config);
            go.AddComponent<CoopMenu>();
            go.AddComponent<CoopTestFlags>();
        }

        void Begin(CoopConfig config)
        {
            Application.runInBackground = true; // an online host that loses focus must keep going
            Coop.Manager = this;
            Session = new CoopSession(config, PeerToken());
            CoopMenu.Enabled = config.Menu != "off";
            CoopMenu.Open = config.Menu == "auto";
            Devices = new LocalDevices(this);
            View = new CoopWorldView(this);
            Session.GameStarted += OnGameStarted;
            Session.World.Game.Changed += (key, v) => { if (key == SceneValue) OnSceneValue(v.Str()); };
            Session.PlayerIn += s => { if (ready) Enter(s); else if (!waiting.Contains(s)) waiting.Add(s); };
            Session.PlayerOut += OnPlayerOut;
            Session.GameEnded += () => Coop.RaiseEnded(Session.Result);
            Session.LobbyOpened += OnLobbyOpened;
            Session.PauseChanged += OnPauseChanged;
            Session.Disconnected += why => { Notice = why; StopLan(); Coop.OnlineService?.Leave(); };
            Session.Refused += why => Notice = why;
        }

        /// <summary>This PC's own secret, which gets its players their seats back after a crash. Two copies on one PC are told apart by the host.</summary>
        static string PeerToken()
        {
            const string key = "easycoop.token";
            string token = PlayerPrefs.GetString(key, "");
            if (token.Length > 0) return token;
            PlayerPrefs.SetString(key, token = Guid.NewGuid().ToString("N"));
            return token;
        }

        void Update()
        {
            Coop.OnlineService?.Tick();
            Devices.Read();
            Session.Tick(Time.realtimeSinceStartupAsDouble);
            if (announcing != null)
                announcement = new LanDiscovery.Game
                {
                    HostName = SystemInfo.deviceName, Players = Session.Seats.Count, MaxPlayers = Session.Config.MaxPlayers, Playing = Session.Phase == CoopPhase.Playing,
                };
            View.Update();
            Party?.Tick(Session.Phase == CoopPhase.Playing && !Session.Paused ? Time.deltaTime : 0);
        }

        // ---------- A game's course ----------

        void OnGameStarted()
        {
            StopAllCoroutines();
            ready = false;
            waiting.Clear();
            Party = null;
            if (Session.IsHost)
            {
                var c = Session.Config;
                Party = new PartyRules(c.Death) { ReviveSeconds = c.ReviveSeconds, BleedOutSeconds = c.BleedOutSeconds, RespawnSeconds = c.RespawnSeconds, ReviveHealth = c.ReviveHealth };
                Party.PartyWiped += () => { if (!Coop.RaiseWiped()) Session.EndGame("GAME OVER"); };
            }
            StartCoroutine(LoadGame(Session.Config.GameScene, "game " + Session.GameNumber));
        }

        const string SceneValue = "$scene";
        int scenesLoaded;

        /// <summary>
        /// Host only: the whole party goes to another scene, in place of SceneManager.LoadScene. Everything shared is cleared, the new
        /// scene's own objects are shared, and every player comes in again (GameReady, then PlayerEntered).
        /// </summary>
        public void LoadScene(string scene)
        {
            if (!Session.IsHost || Session.Phase != CoopPhase.Playing) return;
            foreach (var t in new List<CoopThing>(Session.World.Things)) Session.World.Despawn(t);
            Session.World.Set(Session.World.Game, SceneValue, ++scenesLoaded + "/" + scene); // numbered, so a restart of the same scene counts
        }

        void OnSceneValue(string value)
        {
            StopAllCoroutines();
            ready = false;
            waiting.Clear();
            waiting.AddRange(Session.Seats.Playing());
            if (Session.IsHost && Party != null)
            {
                foreach (var s in waiting) Party.Remove(s.Id, false); // they come in fresh
            }
            StartCoroutine(LoadGame(value.Substring(value.IndexOf('/') + 1), "scene " + Session.GameNumber + "/" + value));
        }

        IEnumerator LoadGame(string scene, string gate)
        {
            View.Hold(); // what the host spawns meanwhile is made once there's a scene for it
            if (scene.Length > 0) yield return SceneManager.LoadSceneAsync(scene);
            else yield return null;
            CoopSpawnPoint.StartOver();
            View.Bind();
            Session.Arrive(gate);
            if (Session.IsHost)
            {
                // Everyone loads at their own speed. One PC that hangs doesn't hold up the rest for ever.
                for (float end = Time.realtimeSinceStartup + SceneWait; !Session.EveryoneArrived(gate) && Time.realtimeSinceStartup < end;) yield return null;
            }
            ready = true;
            Coop.RaiseReady();
            var now = new List<Seat>(waiting);
            waiting.Clear();
            foreach (var s in now) if (s.Playing) Enter(s);
        }

        void Enter(Seat s)
        {
            if (Session.IsHost && Session.Config.PlayerPrefab.Length > 0 && View.PlayerOf(s) == null)
            {
                CoopSpawnPoint.Next(out var at, out var turned);
                Coop.Spawn(Session.Config.PlayerPrefab, at, turned, s);
            }
            Coop.RaiseEntered(s);
        }

        void OnPlayerOut(Seat s)
        {
            waiting.Remove(s);
            Party?.Remove(s.Id);
            if (ready) Coop.RaiseLeft(s);
        }

        void OnLobbyOpened()
        {
            StopAllCoroutines();
            ready = false;
            waiting.Clear();
            Party = null;
            View.Clear();
            Devices.OnePlayer = false;
            string scene = Session.Config.LobbyScene;
            if (scene.Length > 0) SceneManager.LoadSceneAsync(scene);
            Coop.RaiseLobby();
        }

        void OnPauseChanged(bool paused)
        {
            // Everyone's clock stops together: the host pauses for all, and nobody can for themselves.
            if (paused) { timeScale = Time.timeScale; Time.timeScale = 0f; }
            else Time.timeScale = timeScale > 0f ? timeScale : 1f;
        }

        // ---------- Phones and LAN ----------

        /// <summary>Can this build open sockets of its own? A browser can't.</summary>
        public static bool HasSockets => Application.platform != RuntimePlatform.WebGLPlayer;

        public bool OpenPhones()
        {
            if (!HasSockets || !Session.IsHost) return false;
            // StreamingAssets is a plain folder on desktop. On Android it's inside the app file, so an Android device can't host phones.
            string page = Path.Combine(Application.streamingAssetsPath, PhoneFolder);
            if (Session.OpenCouch(page)) return true;
            Notice = "THE PHONE PAGE WON'T START";
            return false;
        }

        public bool HostLan(out string error)
        {
            error = "";
            if (!HasSockets) { error = "NOT IN A BROWSER"; return false; }
            var t = TcpTransport.Host();
            if (!Session.HostOnline(t, out error)) return false;
            ListenForLan(false);
            announcing = LanDiscovery.Announce(Session.Config, t.Port, () => announcement);
            return true;
        }

        public bool JoinLan(string address, out string error)
        {
            error = "";
            if (!HasSockets) { error = "NOT IN A BROWSER"; return false; }
            ListenForLan(false);
            return Session.JoinOnline(TcpTransport.Join(address), out error);
        }

        public void ListenForLan(bool on)
        {
            if (on && LanGames == null && HasSockets) LanGames = LanDiscovery.Listen(Session.Config);
            if (on || LanGames == null) return;
            LanGames.Dispose();
            LanGames = null;
        }

        public void LeaveOnline()
        {
            StopLan();
            Coop.OnlineService?.Leave();
            Session.LeaveOnline();
        }

        void StopLan()
        {
            announcing?.Dispose();
            announcing = null;
        }

        void OnDestroy() // quitting, or leaving play mode
        {
            if (Session == null) return;
            StopLan();
            ListenForLan(false);
            Session.Dispose();
            Coop.OnlineService?.Leave();
            Devices.Dispose();
            if (Session.Paused) Time.timeScale = 1f;
            if (Coop.Manager == this) Coop.Manager = null;
        }
    }
}
