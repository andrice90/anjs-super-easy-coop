using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>
    /// SLAP SCHOOL before a lobby's first match (phase HowTo), and before the first BOT MATCH on this PC: the three how-to-play
    /// cards (HowToCards), and nobody plays until every human has pressed GOT IT. Bots don't, nor does a host that only watches
    /// (a couch TV). Someone who leaves stops counting. After ForceAfter seconds the host (or the couch captain) can START ANYWAY.
    /// Once everyone's in, the cards get slapped off and the match goes on to the team vote or the kickoff.
    /// The server decides; every peer draws it from the start time, the ready list and the moment everyone was ready.
    /// </summary>
    public class HowToPlay : NetworkBehaviour
    {
        public static HowToPlay Instance { get; private set; }

        public const float ForceAfter = 30f;
        /// <summary>Everyone's ready: the cards leave, then the transition. A beat for the READY! stamp first.</summary>
        const float ExitDelay = 0.35f;
        const string SeenSoloKey = "slap.seenSlapSchool";

        [Header("Audio")]
        public AudioClip SlapClip;
        public AudioClip WooshClip;
        public AudioClip CheerClip;

        /// <summary>When the cards opened on the shared clock, or below 0 when they're not up.</summary>
        readonly NetworkVariable<double> openedAt = new NetworkVariable<double>(-1);
        /// <summary>When everyone was ready (or the host started anyway), or below 0.</summary>
        readonly NetworkVariable<double> doneAt = new NetworkVariable<double>(-1);
        NetworkList<ulong> ready;

        // Server.
        readonly HashSet<ulong> acks = new HashSet<ulong>();
        bool firstMatchDone;

        // Every peer.
        bool sentAck;
        float stampAt = -1f;
        SfxVoices voices;
        readonly List<LobbyPlayer> scratch = new List<LobbyPlayer>();

        public bool Running => IsSpawned && openedAt.Value >= 0;
        float Elapsed => (float)(NetAuthority.Now - openedAt.Value);
        public bool CanForce => Running && doneAt.Value < 0 && Elapsed >= ForceAfter;

        /// <summary>This PC's own player has been through SLAP SCHOOL (pressed GOT IT) at least once: BOT MATCH skips it after that.</summary>
        public static bool SeenSolo
        {
            get => PlayerPrefs.GetInt(SeenSoloKey, 0) == 1;
            set { PlayerPrefs.SetInt(SeenSoloKey, value ? 1 : 0); PlayerPrefs.Save(); }
        }

        /// <summary>Automated runs (the netcode smoke test, batch mode) don't stop for it.</summary>
        static bool Automated => Application.isBatchMode || System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-slaptest") >= 0;

        void Awake()
        {
            Instance = this;
            ready = new NetworkList<ulong>();
        }

        public override void OnNetworkSpawn()
        {
            openedAt.OnValueChanged += OnOpened;
            doneAt.OnValueChanged += OnDone;
            if (IsServer)
            {
                // In-scene NetworkVariables keep their values across Shutdown -> StartHost: start clean. A new lobby, a new first match.
                openedAt.Value = doneAt.Value = -1;
                ready.Clear();
                acks.Clear();
                firstMatchDone = false;
            }
            sentAck = false;
            stampAt = -1f;
        }

        public override void OnNetworkDespawn()
        {
            openedAt.OnValueChanged -= OnOpened;
            doneAt.OnValueChanged -= OnDone;
        }

        void OnOpened(double _, double now)
        {
            if (now < 0) return;
            sentAck = false;
            stampAt = -1f;
            Sound("open");
        }

        void OnDone(double _, double now)
        {
            if (now >= 0) Sound("done");
        }

        // ---------- Server ----------

        /// <summary>Developer (DEV menu > SLAP SCHOOL > BOT MATCH): the next match starts with the cards, seen them or not.</summary>
        public static bool ForceNext;

        /// <summary>Server, at START MATCH: show the cards? A BOT MATCH until this PC has seen them; any other lobby on its first match.</summary>
        public bool Due(bool botMatch)
        {
            if (!IsServer) return false;
            if (ForceNext) return true;
            if (Automated) return false;
            return botMatch ? !SeenSolo : !firstMatchDone;
        }

        /// <summary>Server: the players are spawned and frozen; open the cards.</summary>
        public void Begin()
        {
            if (!IsServer) return;
            ForceNext = false;
            firstMatchDone = true;
            acks.Clear();
            ready.Clear();
            doneAt.Value = -1;
            openedAt.Value = NetAuthority.Now;
        }

        /// <summary>Server: the match went on, or back to the lobby.</summary>
        public void Finish()
        {
            if (!IsServer) return;
            openedAt.Value = doneAt.Value = -1;
            acks.Clear();
            ready.Clear();
        }

        [Rpc(SendTo.Server)]
        void AckRpc(RpcParams rpc = default) => ServerAck(rpc.Receive.SenderClientId);

        /// <summary>Server: a player (over netcode or from a phone) pressed GOT IT.</summary>
        public void ServerAck(ulong player)
        {
            if (!IsServer || !Running) return;
            if (acks.Add(player)) ready.Add(player);
        }

        /// <summary>Server: the host's (or the captain's) START ANYWAY, once it's been up ForceAfter seconds.</summary>
        public void ServerForce()
        {
            if (IsServer && CanForce) doneAt.Value = NetAuthority.Now;
        }

        void Update()
        {
            if (!IsSpawned || !IsServer || !Running) return;
            var lobby = LobbyManager.Instance;
            if (lobby == null || lobby.Phase.Value != GamePhase.HowTo) return;
            if (doneAt.Value < 0)
            {
                if (Waiting(lobby, null) == 0) doneAt.Value = NetAuthority.Now;
                return;
            }
            // After the cards have gone. TransitionThen ignores this while one's already on its way, so it's safe every frame.
            if (NetAuthority.Now - doneAt.Value >= ExitDelay + HowToCards.ExitSeconds) lobby.TransitionThen(lobby.ContinueFromHowTo);
        }

        /// <summary>Everyone who has to press GOT IT. On the server, only those still here.</summary>
        bool Required(LobbyManager lobby, LobbyPlayer p)
        {
            if (p.IsBot) return false;
            if (!IsServer) return true;
            if (lobby.HostWatches && p.ClientId == NetworkManager.ServerClientId) return false;
            return lobby.IsPresent(p.ClientId);
        }

        /// <summary>How many still have to press GOT IT (and who, into into if it's given).</summary>
        int Waiting(LobbyManager lobby, List<LobbyPlayer> into)
        {
            into?.Clear();
            int n = 0;
            foreach (var p in lobby.Players)
            {
                if (!Required(lobby, p) || IsReady(p.ClientId)) continue;
                n++;
                into?.Add(p);
            }
            return n;
        }

        public bool IsReady(ulong player)
        {
            foreach (var id in ready) if (id == player) return true;
            return false;
        }

        /// <summary>For the phones (CouchDirector): how many still have to press GOT IT.</summary>
        public int WaitingCount => LobbyManager.Instance != null ? Waiting(LobbyManager.Instance, null) : 0;

        // ---------- This peer ----------

        void Acknowledge()
        {
            if (sentAck || !Running || doneAt.Value >= 0) return;
            sentAck = true;
            stampAt = Time.unscaledTime;
            SeenSolo = true;
            Sound("stamp");
            if (IsServer) ServerAck(NetworkManager.LocalClientId);
            else AckRpc();
        }

        /// <summary>
        /// The cards, GOT IT (click, Enter or Space), the ready row and the host's START ANYWAY. Drawn by SlapNetworkSession.
        /// tvOnly: this PC is only the couch's screen, so the phones press GOT IT.
        /// </summary>
        public void Draw(bool tvOnly)
        {
            if (!Running) return;
            var lobby = LobbyManager.Instance;
            if (lobby == null) return;
            float age = Mathf.Max(0f, Elapsed);
            float exitAge = doneAt.Value >= 0 ? (float)(NetAuthority.Now - doneAt.Value) - ExitDelay : -1f;
            if (exitAge < 0f) exitAge = -1f; // the READY! beat: the cards stay a moment
            bool done = doneAt.Value >= 0;
            // GOT IT and the ready row wait until this screen has shown all three cards in turn.
            bool introDone = HowToCards.Draw(age, exitAge, SlapNetworkSession.IsCouch ? HowToCards.Controls.Phone : HowToCards.Controls.Mouse, Sound);

            float W = SlapUI.Width, H = SlapUI.Height, cx = W / 2f, y = HowToCards.BottomY;
            int waiting = Waiting(lobby, scratch);
            int humans = 0;
            foreach (var p in lobby.Players) if (Required(lobby, p)) humans++;
            bool me = !tvOnly && lobby.TryGetPlayer(NetworkManager.LocalClientId, out var mine) && !mine.IsBot;
            bool iAmReady = sentAck || IsReady(NetworkManager.LocalClientId);
            var e = Event.current;

            if (!done && introDone)
            {
                if (me && !iAmReady)
                {
                    float bob = Mathf.Sin(Time.unscaledTime * 4f) * 4f;
                    if (SlapUI.Button(new Rect(cx - 210, y + bob, 420, 92), "GOT IT!", SlapUI.Leaf, 48)) Acknowledge();
                    if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter || e.keyCode == KeyCode.Space))
                    {
                        Acknowledge();
                        e.Use();
                    }
                }
                else if (me)
                {
                    SlapUI.Pill(new Rect(cx - 150, y + 12, 300, 70), "READY!", SlapUI.Sun, 38, SlapUI.Ink);
                }
                else if (tvOnly) SlapUI.Text(new Rect(0, y + 10, W, 70), "PRESS GOT IT ON YOUR PHONES!", 44, SlapUI.Sun, TextAnchor.MiddleCenter, 5);

                if (humans > 1 || tvOnly) DrawReadyRow(lobby, y + 124f, waiting, me && !iAmReady);

                if (IsServer && !tvOnly && CanForce && waiting > 0)
                {
                    if (SlapUI.Button(new Rect(W - 340, H - 104, 300, 70), "START ANYWAY", SlapUI.Tomato, 26)) ServerForce();
                }
            }

            // Your READY! stamp, across the screen.
            if (stampAt >= 0f)
            {
                float t = Time.unscaledTime - stampAt;
                if (t < 1.1f)
                {
                    var c = SlapUI.Leaf;
                    c.a = 1f - Mathf.Clamp01((t - 0.8f) / 0.3f);
                    UltimateSlapper.Slam(new Rect(cx - 600, H / 2f - 120, 1200, 240), "READY!", 190, c, t, -9f, 12, SlapUI.Fonts("Kamikaze3DGradient"));
                    if (t < 0.25f) IsoCameraFollow.Shake(0.4f * (1f - t / 0.25f));
                }
            }
        }

        static Color TeamColor(int team) => team == 0 ? SlapUI.Blue : team == 1 ? SlapUI.Red : SlapUI.Grey;

        /// <summary>A pill per human, lit once they're ready, and a line ribbing whoever's left.</summary>
        void DrawReadyRow(LobbyManager lobby, float y, int waiting, bool meWaiting)
        {
            float W = SlapUI.Width;
            const float pillH = 44f, gap = 12f;
            var row = new List<(string name, Color color, bool ready)>();
            foreach (var p in lobby.Players)
            {
                if (!Required(lobby, p)) continue;
                row.Add((MatchManager.ShortName(p.Name.ToString()), TeamColor(p.Team), IsReady(p.ClientId)));
            }
            float total = 0f;
            var widths = new float[row.Count];
            for (int i = 0; i < row.Count; i++) { widths[i] = SlapUI.Measure(row[i].name, 20, false).x + 40f; total += widths[i] + gap; }
            float scale = total > W - 120f ? (W - 120f) / total : 1f;
            float x = W / 2f - total * scale / 2f;
            for (int i = 0; i < row.Count; i++)
            {
                float w = widths[i] * scale;
                var fill = row[i].ready ? row[i].color : new Color(0.3f, 0.32f, 0.38f);
                float pop = row[i].ready ? 1f : 0.92f;
                var r = new Rect(x, y + (1f - pop) * pillH / 2f, w, pillH * pop);
                SlapUI.Pill(r, row[i].name, fill, Mathf.RoundToInt(20 * scale), row[i].ready ? Color.white : new Color(0.75f, 0.77f, 0.8f));
                x += w + gap * scale;
            }

            if (waiting == 0) return;
            string line = Taunt(waiting, meWaiting);
            SlapUI.Text(new Rect(0, y + 58f, W, 44f), line, SlapUI.FitSize(line, 30, W - 80f, true, 16), Color.white, TextAnchor.MiddleCenter, 3);
        }

        string Taunt(int waiting, bool meWaiting)
        {
            int beat = Mathf.FloorToInt(Mathf.Max(0f, Elapsed) / 4f);
            if (waiting == 1)
            {
                if (meWaiting) return beat % 2 == 0 ? "EVERYONE IS LOOKING AT YOU." : "IT'S THREE CARDS. YOU CAN DO THIS.";
                string who = scratch.Count > 0 ? MatchManager.ShortName(scratch[0].Name.ToString()).ToUpperInvariant() : "SOMEONE";
                switch (beat % 3)
                {
                    case 0: return $"WAITING ON {who}. {who} IS STILL READING.";
                    case 1: return $"EVERYONE IS LOOKING AT YOU, {who}.";
                    default: return $"COME ON, {who}. IT'S THREE CARDS.";
                }
            }
            if (waiting == 2 && scratch.Count == 2)
                return $"WAITING ON {MatchManager.ShortName(scratch[0].Name.ToString()).ToUpperInvariant()} AND {MatchManager.ShortName(scratch[1].Name.ToString()).ToUpperInvariant()}.";
            return $"WAITING ON {waiting} SLOWPOKES.";
        }

        // ---------- Sound ----------

        /// <summary>The cards' sounds: "open", "land", "stamp", "exit", "done". Also used by the menus' HOW TO PLAY.</summary>
        public static void Sound(string what)
        {
            var self = Instance;
            if (self == null) return;
            self.voices ??= new SfxVoices(self.gameObject);
            float sfx = Mix.Sfx;
            switch (what)
            {
                case "open": self.voices.Play(self.WooshClip, 0.7f * sfx); break;
                case "land": self.voices.Play(self.SlapClip, 0.45f * sfx, Random.Range(1.15f, 1.35f)); break;
                case "stamp": self.voices.Play(self.SlapClip, 0.9f * sfx, 0.8f); break;
                case "exit":
                    self.voices.Play(self.SlapClip, 0.7f * sfx, Random.Range(1.3f, 1.5f));
                    self.voices.Play(self.WooshClip, 0.35f * sfx, 1.3f);
                    break;
                case "done": self.voices.Play(self.CheerClip, 0.6f * Mix.Crowd); break;
            }
        }
    }
}
