using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>
    /// The main thread's side of the phones: runs CouchServer for this session, turns joins and leaves into lobby players, and
    /// keeps each phone told what's going on. The first phone in is the captain, who can run the match from the sofa through the
    /// same server calls as the host's buttons. Exists only while phones may join.
    /// </summary>
    public class CouchDirector : MonoBehaviour
    {
        public static CouchDirector Instance { get; private set; }

        const string WebFolder = "Phone";
        const float StateSeconds = 0.2f;
        /// <summary>In the lobby, a phone gone this long gives up its player. Mid-match it keeps it until back in the lobby: a lock screen or a dropped tab comes back.</summary>
        const float GraceSeconds = 30f;
        /// <summary>A captain gone this long hands over to the next phone by join order.</summary>
        const float CaptainGraceSeconds = 10f;
        const int MaxNameLength = 14, MaxShownTeamName = 30, MaxShownOption = 60;
        /// <summary>Longest a duel tap can believably have been on its way.</summary>
        const double MaxTapAgeSeconds = 1d;

        [Serializable]
        class Message
        {
            public string t;
            public string token;
            public string name;
            public int hat;
            public int face;
            public int team;
            public bool debug;
            public string cmd;
            public int v;
            public bool on;
            public double at;
        }

        class Phone
        {
            public string Token;
            public ulong PlayerId;
            public string Name;
            public int Hat, Face;
            public bool Debug;
            public PhoneControl Control = new PhoneControl();
            public PhoneInput Input;
            public CouchConnection Connection;
            public float GoneSince = -1f;
            public string LastState;
            /// <summary>The buzz playing now: until when, and how much it matters (a smaller one doesn't cut it off).</summary>
            public float BuzzUntil;
            public int BuzzRank;
        }

        /// <summary>The address by IP, which needs nothing from the network or the phone.</summary>
        public string Url { get; private set; }
        /// <summary>The address, ready to scan. One pixel per module.</summary>
        public Texture2D Qr { get; private set; }
        /// <summary>What to type on a phone: the friendly name once it's claimed, then the IP for phones that can't resolve it.</summary>
        public string TypedAddress
        {
            get
            {
                string ip = Url.Replace("http://", "");
                string friendly = names != null ? names.Name : null;
                if (friendly == null) return ip;
                return server.Port == 80 ? $"{friendly} or {ip}" : $"{friendly}:{server.Port} or {ip}";
            }
        }

        LobbyManager lobby;
        CouchServer server;
        CouchNameResponder names;
        /// <summary>In join order: the captain is the earliest one who's here.</summary>
        readonly List<Phone> phones = new List<Phone>();
        readonly Dictionary<int, Phone> byConnection = new Dictionary<int, Phone>();
        /// <summary>Sockets that said hello: their tokens, until they join.</summary>
        readonly Dictionary<int, Message> greeted = new Dictionary<int, Message>();
        readonly List<Phone> expired = new List<Phone>();
        readonly StringBuilder json = new StringBuilder(1024);
        Phone captain;
        float nextState;

        /// <summary>False if no port would open or the page isn't there.</summary>
        public static bool Begin(GameObject host, LobbyManager lobby)
        {
            End();
            string root = Path.Combine(Application.streamingAssetsPath, WebFolder);
            if (!File.Exists(Path.Combine(root, "index.html"))) { Debug.LogError($"SlapSoccer: no phone page at {root}"); return false; }
            var server = new CouchServer(root);
            if (!server.Start()) { Debug.LogError("SlapSoccer: the phone server found no free port"); return false; }
            var director = host.AddComponent<CouchDirector>();
            director.lobby = lobby;
            director.server = server;
            string address = CouchServer.LanAddress();
            director.Url = server.Port == 80 ? $"http://{address}" : $"http://{address}:{server.Port}";
            director.Qr = QrCode.EncodeTexture(director.Url);
            director.names = CouchNameResponder.TryStart(address);
            Instance = director;
            Debug.Log($"SlapSoccer: phones join at {director.Url}");
            return true;
        }

        public static void End()
        {
            if (Instance == null) return;
            Instance.SayGoodbye();
            Destroy(Instance);
            Instance = null;
        }

        void SayGoodbye()
        {
            if (server == null) return;
            foreach (var phone in phones)
                if (phone.Connection != null) server.SendText(phone.Connection, "{\"t\":\"closed\"}");
        }

        // ---------- Haptics ----------

        /// <summary>What a phone's buzz is for, least to most important.</summary>
        public enum Pulse { Touch, Shot, Clash, Slap, Slapped }

        /// <summary>navigator.vibrate patterns (ms on, off, on...), by Pulse.</summary>
        static readonly string[] Patterns = { "[12]", "[28]", "[20,30,20]", "[40,30,45]", "[90,40,70]" };

        void OnEnable() => SlapArm.OnSlapEvent += OnSlapEvent;
        void OnDisable() => SlapArm.OnSlapEvent -= OnSlapEvent;

        void OnSlapEvent(SlapEvent e)
        {
            if (!NetAuthority.IsAuthority) return;
            if (e.Type == SlapEventType.Slap)
            {
                Buzz(e.Attacker, Pulse.Slap);
                Buzz(e.Victim, Pulse.Slapped);
            }
            else
            {
                Buzz(e.Attacker, Pulse.Clash);
                Buzz(e.Victim, Pulse.Clash);
            }
        }

        /// <summary>Host: buzz the phone that plays this character (or its clone's leader), if HAPTICS is on. Anyone else: nothing.</summary>
        public static void Buzz(SlapCharacter character, Pulse pulse)
        {
            if (Instance == null || character == null || !SlapTuning.V.PhoneHaptics) return;
            var player = character.SquadLeader != null ? character.SquadLeader : character;
            if (player.NetLink == null || !(player.NetLink.ServerInput is PhoneInput pad)) return;
            Instance.BuzzPlayer(pad.PlayerId, pulse);
        }

        void BuzzPlayer(ulong playerId, Pulse pulse)
        {
            if (server == null) return;
            foreach (var phone in phones)
            {
                if (phone.PlayerId != playerId || phone.Connection == null) continue;
                int rank = (int)pulse;
                // Shots and touches come in bursts; one buzz at a time, unless this one matters more.
                if (Time.unscaledTime < phone.BuzzUntil && rank <= phone.BuzzRank) return;
                phone.BuzzRank = rank;
                phone.BuzzUntil = Time.unscaledTime + 0.12f;
                server.SendText(phone.Connection, "{\"t\":\"buzz\",\"p\":" + Patterns[rank] + "}");
                return;
            }
        }

        void OnDestroy()
        {
            server?.Dispose();
            server = null;
            names?.Dispose();
            names = null;
            if (Qr != null) Destroy(Qr);
            if (Instance == this) Instance = null;
        }

        void Update()
        {
            if (server == null || lobby == null || !lobby.IsSpawned) return;
            while (server.Events.TryDequeue(out var e))
            {
                if (e.Kind == CouchServer.EventKind.Text) OnText(e.Connection, e.Text);
                else OnClosed(e.Connection);
            }
            DropExpired();
            UpdateCaptain();
            FeedSwings();
            if (Time.unscaledTime >= nextState)
            {
                nextState = Time.unscaledTime + StateSeconds;
                SendState();
            }
        }

        // ---------- From the phones ----------

        void OnText(CouchConnection connection, string text)
        {
            Message message;
            try { message = JsonUtility.FromJson<Message>(text); }
            catch (ArgumentException) { return; }
            if (message == null) return;
            if (message.t == "hello") { Hello(connection, message); return; }
            if (!greeted.ContainsKey(connection.Id)) return;
            if (message.t == "profile") { Profile(connection, message); return; }

            if (!byConnection.TryGetValue(connection.Id, out var phone)) return;
            switch (message.t)
            {
                case "team":
                    if (lobby.Phase.Value == GamePhase.Lobby) lobby.ServerPickTeam(phone.PlayerId, message.team);
                    break;
                case "leave":
                    Forget(phone);
                    break;
                case "teamName":
                    if (TeamNaming.Instance != null) TeamNaming.Instance.ServerSubmit(phone.PlayerId, message.name ?? "");
                    break;
                case "vote":
                    if (TeamNaming.Instance != null) TeamNaming.Instance.ServerVote(phone.PlayerId, message.v);
                    break;
                case "howto":
                    if (HowToPlay.Instance != null) HowToPlay.Instance.ServerAck(phone.PlayerId);
                    break;
                case "cap":
                    if (phone == captain) CaptainCommand(message);
                    break;
                case "pickMode":
                    if (UltimateSlapper.Instance != null) UltimateSlapper.Instance.ServerVote(phone.PlayerId, (byte)Mathf.Clamp(message.v, 0, byte.MaxValue));
                    break;
                case "draw":
                    PhoneDraw(phone, message.at);
                    break;
                case "emote":
                    if (UltimateSlapper.Instance != null && message.v >= 0 && message.v <= byte.MaxValue) UltimateSlapper.Instance.ServerEmote(phone.PlayerId, (byte)message.v);
                    break;
                case "peasants":
                    if (UltimateSlapper.Instance != null) UltimateSlapper.Instance.ServerMorePeasants(phone.PlayerId);
                    break;
                case "weed":
                    if (UltimateSlapper.Instance != null) UltimateSlapper.Instance.ServerTumbleweed(phone.PlayerId);
                    break;
                case "toss":
                    if (UltimateSlapper.Instance != null) UltimateSlapper.Instance.PhoneToss(phone.PlayerId, message.v);
                    break;
            }
        }

        /// <summary>A duel tap, stamped by the phone with this server's clock. No stamp yet (it hasn't synced), or a silly one: now will do.</summary>
        void PhoneDraw(Phone phone, double at)
        {
            var showdown = UltimateSlapper.Instance;
            if (showdown == null) return;
            double ago = server.ClockNow - at;
            double tappedAt = NetAuthority.Now - (at > 0d && ago >= 0d && ago < MaxTapAgeSeconds ? ago : 0d);
            showdown.PhoneDraw(showdown.FighterOf(phone.PlayerId), tappedAt);
        }

        /// <summary>Sideways swiping into the minigames. Taken every frame either way, so a swipe from before can't land in the next one.</summary>
        void FeedSwings()
        {
            var showdown = UltimateSlapper.Instance;
            bool fighting = showdown != null && showdown.IsRunning;
            foreach (var phone in phones)
            {
                phone.Control.TakeSwings(swings);
                if (!fighting) continue;
                // Each stroke on its own, in order: a burst that arrived together still swings back and forth.
                foreach (float swing in swings)
                    showdown.PhoneSwing(showdown.FighterOf(phone.PlayerId), swing / SlapTuning.V.PadSwingPixels * 2f);
            }
        }

        readonly List<float> swings = new List<float>();

        void Hello(CouchConnection connection, Message message)
        {
            if (string.IsNullOrEmpty(message.token)) return;
            greeted[connection.Id] = message;
            var phone = phones.Find(p => p.Token == message.token);
            bool known = phone != null;
            if (known) Bind(phone, connection);

            json.Clear();
            json.Append("{\"t\":\"hello\",\"known\":").Append(known ? "true" : "false");
            if (known)
            {
                json.Append(",\"name\":");
                Quote(phone.Name);
                json.Append(",\"hat\":").Append(phone.Hat).Append(",\"face\":").Append(phone.Face);
            }
            var catalog = HatCatalog.Instance;
            var events = MatchEventDirector.Instance;
            json.Append(",\"hats\":");
            Names(catalog != null ? catalog.Count : 1, i => catalog != null ? catalog.NameOf(i) : "NO HAT");
            json.Append(",\"faces\":");
            Names(catalog != null ? catalog.FaceCount : 1, i => catalog != null ? catalog.FaceNameOf(i) : "NOTHING");
            json.Append(",\"maps\":");
            Names(MapDirector.MapCount, MapDirector.MapName);
            json.Append(",\"events\":");
            Names(events != null ? events.Events.Length : 0, i => events.Events[i].Title);
            json.Append(",\"frequencies\":");
            Names(MatchEventDirector.Frequencies.Length, i => MatchEventDirector.Frequencies[i].Label);
            json.Append('}');
            server.SendText(connection, json.ToString());
        }

        /// <summary>The phone's name and look: its first one joins the game, later ones change them.</summary>
        void Profile(CouchConnection connection, Message message)
        {
            string name = CleanName(message.name);
            var catalog = HatCatalog.Instance;
            int hat = catalog != null ? catalog.Clamp(message.hat) : 0;
            int face = catalog != null ? catalog.ClampFace(message.face) : 0;

            string token = greeted[connection.Id].token;
            var phone = phones.Find(p => p.Token == token);
            if (phone == null)
            {
                phone = new Phone { Token = token, PlayerId = lobby.AddPhone(name), Name = name, Hat = hat, Face = face };
                phones.Add(phone);
                Bind(phone, connection);
                lobby.PlacePhone(phone.PlayerId);
                return;
            }
            phone.Hat = hat;
            phone.Face = face;
            if (phone.Name != name)
            {
                phone.Name = name;
                lobby.RenamePhone(phone.PlayerId, name);
            }
            if (phone.Input != null) ApplyLook(phone, phone.Input.GetComponent<NetworkSlapCharacter>());
        }

        void Bind(Phone phone, CouchConnection connection)
        {
            // The same phone back on a new socket: it takes over from the old one, if that hasn't noticed yet.
            if (phone.Connection != null && phone.Connection != connection)
            {
                byConnection.Remove(phone.Connection.Id);
                phone.Connection.Close();
            }
            phone.Connection = connection;
            phone.GoneSince = -1f;
            phone.LastState = null;
            phone.Debug = greeted.TryGetValue(connection.Id, out var hello) && hello.debug;
            connection.Control = phone.Control;
            byConnection[connection.Id] = phone;
        }

        void OnClosed(CouchConnection connection)
        {
            greeted.Remove(connection.Id);
            if (!byConnection.TryGetValue(connection.Id, out var phone)) return;
            byConnection.Remove(connection.Id);
            phone.Connection = null;
            phone.GoneSince = Time.unscaledTime;
        }

        void DropExpired()
        {
            // Back in the lobby, anyone who dropped out during the match has had their chance.
            if (lobby.Phase.Value != GamePhase.Lobby) return;
            expired.Clear();
            foreach (var phone in phones)
                if (phone.Connection == null && phone.GoneSince >= 0f && Time.unscaledTime - phone.GoneSince > GraceSeconds) expired.Add(phone);
            foreach (var phone in expired) Forget(phone);
        }

        /// <summary>This phone isn't playing any more. If it's still connected, it can join again.</summary>
        void Forget(Phone phone)
        {
            phones.Remove(phone);
            if (phone.Connection != null)
            {
                byConnection.Remove(phone.Connection.Id);
                phone.Connection.Control = null;
            }
            if (captain == phone) captain = null;
            lobby.RemovePhone(phone.PlayerId);
        }

        /// <summary>The host removes a phone from the game.</summary>
        public void Kick(ulong playerId)
        {
            var phone = phones.Find(p => p.PlayerId == playerId);
            if (phone == null) return;
            if (phone.Connection != null) server.SendText(phone.Connection, "{\"t\":\"kicked\"}");
            Forget(phone);
        }

        // ---------- The captain ----------

        public bool IsCaptain(ulong playerId) => captain != null && captain.PlayerId == playerId;

        /// <summary>This phone has its socket open.</summary>
        public bool IsHere(ulong playerId)
        {
            var phone = phones.Find(p => p.PlayerId == playerId);
            return phone != null && phone.Connection != null;
        }

        /// <summary>The host hands the captaincy to this phone.</summary>
        public void MakeCaptain(ulong playerId)
        {
            var phone = phones.Find(p => p.PlayerId == playerId);
            if (phone != null) SetCaptain(phone);
        }

        void SetCaptain(Phone phone)
        {
            if (captain == phone) return;
            captain = phone;
            if (phone != null && phones.Count > 1 && MatchManager.Instance != null && MatchManager.Instance.Sync != null)
                MatchManager.Instance.Sync.BroadcastToast($"{phone.Name} is captain");
        }

        void UpdateCaptain()
        {
            if (captain != null && (captain.Connection != null || Time.unscaledTime - captain.GoneSince <= CaptainGraceSeconds)) return;
            // A captain who comes back later doesn't take it back: whoever has it now keeps it.
            SetCaptain(phones.Find(p => p.Connection != null));
        }

        /// <summary>Everything here is what a host's button does, so the rules live in one place: LobbyManager's own phase checks.</summary>
        void CaptainCommand(Message message)
        {
            var phase = lobby.Phase.Value;
            bool betweenMatches = phase == GamePhase.Lobby || phase == GamePhase.Ended;
            var events = MatchEventDirector.Instance;
            switch (message.cmd)
            {
                case "start":
                    if (phase == GamePhase.Lobby && lobby.CountTeam(0) + lobby.CountTeam(1) > 0) lobby.TransitionThen(() => lobby.StartMatch());
                    break;
                case "end":
                    if (phase == GamePhase.Playing || phase == GamePhase.TeamVote || phase == GamePhase.HowTo) lobby.TransitionThen(lobby.EndMatch);
                    break;
                case "skipVote":
                    if (phase == GamePhase.TeamVote && TeamNaming.Instance != null) TeamNaming.Instance.Skip();
                    break;
                case "startAnyway":
                    if (phase == GamePhase.HowTo && HowToPlay.Instance != null) HowToPlay.Instance.ServerForce();
                    break;
                case "rematch":
                    if (phase == GamePhase.Ended) lobby.TransitionThen(lobby.Rematch);
                    break;
                case "lobby":
                    if (phase == GamePhase.Ended) lobby.TransitionThen(lobby.EndMatch);
                    break;
                case "map":
                    if (betweenMatches) lobby.ChooseMap(message.v);
                    break;
                case "goal":
                    if (betweenMatches) lobby.StepGoalTarget(message.v);
                    break;
                case "addBot":
                    if (betweenMatches) lobby.AddBot();
                    break;
                case "clearBots":
                    if (betweenMatches) lobby.RemoveBots();
                    break;
                case "friendlyFire":
                    if (betweenMatches) lobby.ToggleFriendlyFire();
                    break;
                case "voteNames":
                    if (betweenMatches) lobby.ToggleVoteTeamNames();
                    break;
                case "slapBattle":
                    if (betweenMatches) lobby.ToggleSlapBattle();
                    break;
                case "skipShowdown":
                    if (phase == GamePhase.Showdown) lobby.FinishShowdown();
                    break;
                case "event":
                    if (betweenMatches && events != null && message.v >= 0 && message.v < events.Events.Length) events.SetIncluded(message.v, message.on);
                    break;
                case "allEvents":
                    if (betweenMatches && events != null)
                        for (int i = 0; i < events.Events.Length; i++) events.SetIncluded(i, message.on);
                    break;
                case "frequency":
                    if (betweenMatches && events != null) events.Frequency = message.v;
                    break;
            }
        }

        // ---------- For LobbyManager ----------

        /// <summary>A phone's character is being made: gives it the phone's input. Call before the NetworkObject spawns.</summary>
        public void AttachInput(GameObject character, ulong playerId)
        {
            var phone = phones.Find(p => p.PlayerId == playerId);
            if (phone == null) return;
            var input = character.AddComponent<PhoneInput>();
            input.Control = phone.Control;
            input.PlayerId = playerId;
            character.GetComponent<NetworkSlapCharacter>().ServerInput = input;
            phone.Input = input;
        }

        /// <summary>A phone's character has spawned: dress it. Hat and face can only be written after the spawn.</summary>
        public void ApplyLook(ulong playerId, NetworkSlapCharacter character)
        {
            var phone = phones.Find(p => p.PlayerId == playerId);
            if (phone != null) ApplyLook(phone, character);
        }

        static void ApplyLook(Phone phone, NetworkSlapCharacter character)
        {
            if (character == null || !character.IsSpawned) return;
            character.Hat.Value = phone.Hat;
            character.Face.Value = phone.Face;
        }

        /// <summary>Names are drawn in every font the game has, so keep them to plain characters.</summary>
        static string CleanName(string raw)
        {
            var name = new StringBuilder(MaxNameLength);
            if (raw != null)
                foreach (char c in raw)
                {
                    if (name.Length == MaxNameLength) break;
                    if (char.IsLetterOrDigit(c) || c == ' ') name.Append(c);
                }
            string clean = name.ToString().Trim();
            return clean.Length > 0 ? clean : "Phone";
        }

        // ---------- To the phones ----------

        void SendState()
        {
            string shared = SharedState();
            foreach (var phone in phones)
            {
                if (phone.Connection == null) continue;
                lobby.TryGetPlayer(phone.PlayerId, out var me);
                bool playing = phone.Input != null;

                json.Clear();
                json.Append("{\"t\":\"state\",\"you\":").Append(phone.PlayerId).Append(",\"team\":").Append(me.Team);
                Flag("playing", playing);
                Flag("captain", phone == captain);
                json.Append(",\"name\":");
                Quote(phone.Name);
                AppendVote(phone, me.Team);
                AppendHowTo(phone);
                AppendShowdown(phone);
                json.Append(shared).Append('}');
                string state = json.ToString();
                if (state != phone.LastState)
                {
                    phone.LastState = state;
                    server.SendText(phone.Connection, state);
                }
                if (phone.Debug) SendDebug(phone, playing);
            }
        }

        /// <summary>SLAP SCHOOL: whether this phone has pressed GOT IT, how many haven't, and whether START ANYWAY is allowed yet.</summary>
        void AppendHowTo(Phone phone)
        {
            var howTo = HowToPlay.Instance;
            if (howTo == null || !howTo.Running) return;
            json.Append(",\"howto\":{\"waiting\":").Append(howTo.WaitingCount);
            Flag("ready", howTo.IsReady(phone.PlayerId));
            Flag("canForce", howTo.CanForce);
            json.Append('}');
        }

        void AppendVote(Phone phone, int team)
        {
            var naming = TeamNaming.Instance;
            if (naming == null || naming.Stage == TeamVoteStage.None) return;
            json.Append(",\"vote\":{\"stage\":\"").Append(naming.Stage).Append("\",\"left\":").Append(Mathf.CeilToInt(naming.SecondsLeft));
            Flag("sent", naming.HasSubmitted(phone.PlayerId));
            json.Append(",\"chosen\":").Append(naming.VoteOf(phone.PlayerId)).Append(",\"max\":").Append(TeamNaming.MaxNameLength).Append(",\"options\":[");
            bool first = true;
            for (int i = 0; i < naming.OptionCount; i++)
            {
                var option = naming.Option(i);
                if (option.Team != team) continue;
                if (!first) json.Append(',');
                first = false;
                json.Append("{\"i\":").Append(i).Append(",\"votes\":").Append(option.Votes).Append(",\"name\":");
                Quote(MatchManager.Shorten(option.Name.ToString(), MaxShownOption));
                json.Append('}');
            }
            json.Append("]}");
        }

        void AppendShowdown(Phone phone)
        {
            var showdown = UltimateSlapper.Instance;
            if (showdown == null || lobby.Phase.Value != GamePhase.Showdown) return;
            var screen = showdown.PhoneScreenFor(phone.PlayerId);
            json.Append(",\"showdown\":{\"screen\":\"").Append(screen).Append("\",\"mine\":").Append(showdown.VoteOf(phone.PlayerId));
            json.Append(",\"weedCooldown\":").Append(showdown.TumbleweedCooldown.ToString("0.0", CultureInfo.InvariantCulture));
            json.Append(",\"peasantCooldown\":").Append(showdown.PeasantCooldown.ToString("0.00", CultureInfo.InvariantCulture));
            if (screen == UltimateSlapper.PhoneScreen.Toss)
            {
                json.Append(",\"cooldown\":").Append(showdown.TossCooldown.ToString("0.00", CultureInfo.InvariantCulture)).Append(",\"cards\":[");
                var cards = showdown.TossCards(phone.PlayerId);
                for (int i = 0; i < cards.Length; i++)
                {
                    if (i > 0) json.Append(',');
                    json.Append("{\"tier\":").Append(showdown.TossTier(cards[i])).Append(",\"name\":");
                    Quote(showdown.TossName(cards[i]));
                    // The same rodeo poster as the mouse's card (Tools/UnityScripts/BakeRaceItemPosters.cs writes both).
                    json.Append(",\"poster\":");
                    Quote("posters/" + RaceArena.PosterSlug(showdown.TossName(cards[i])) + ".png");
                    // Seconds until it's charged (0 = it can go now).
                    json.Append(",\"wait\":").Append(showdown.TossWait(phone.PlayerId, i).ToString("0.00", CultureInfo.InvariantCulture));
                    json.Append('}');
                }
                json.Append(']');
            }
            // The vote's cards, in order: what a button sends (v), what it says, and its color class. The page builds its buttons from this.
            json.Append(",\"modes\":[");
            var battles = UltimateSlapper.Battles;
            for (int i = 0; i < battles.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append("{\"v\":").Append((int)battles[i].Mode).Append(",\"name\":");
                Quote(battles[i].PhoneLabel);
                json.Append(",\"style\":");
                Quote(battles[i].PhoneStyle ?? "");
                json.Append(",\"votes\":").Append(showdown.VoteCountOf((int)battles[i].Mode)).Append('}');
            }
            json.Append("]}");
        }

        /// <summary>The part that's the same for everyone, starting with a comma.</summary>
        string SharedState()
        {
            json.Clear();
            json.Append(",\"phase\":\"").Append(lobby.Phase.Value).Append("\",\"teamNames\":[");
            Quote(MatchManager.Shorten(MatchManager.TeamName(0), MaxShownTeamName));
            json.Append(',');
            Quote(MatchManager.Shorten(MatchManager.TeamName(1), MaxShownTeamName));
            json.Append("],\"canJoin\":[").Append(lobby.CanJoin(0) ? "true" : "false").Append(',').Append(lobby.CanJoin(1) ? "true" : "false").Append("],\"roster\":[");
            bool first = true;
            int bots = 0;
            foreach (var p in lobby.Players)
            {
                if (p.IsBot) bots++;
                if (p.Team == LobbyPlayer.NoTeam) continue;
                if (!first) json.Append(',');
                first = false;
                json.Append("{\"id\":").Append(p.ClientId).Append(",\"team\":").Append(p.Team);
                Flag("bot", p.IsBot);
                Flag("captain", IsCaptain(p.ClientId));
                json.Append(",\"name\":");
                Quote(MatchManager.ShortName(p.Name.ToString()));
                json.Append('}');
            }
            json.Append("],\"settings\":{\"map\":").Append(lobby.MapChoice.Value).Append(",\"goal\":").Append(lobby.GoalTarget.Value).Append(",\"bots\":").Append(bots);
            Flag("friendlyFire", lobby.FriendlyFire.Value);
            Flag("voteNames", lobby.VoteTeamNames.Value);
            Flag("slapBattle", lobby.SlapBattle.Value);
            var events = MatchEventDirector.Instance;
            if (events != null)
            {
                json.Append(",\"frequency\":").Append(events.Frequency).Append(",\"eventsOn\":[");
                for (int i = 0; i < events.Events.Length; i++)
                {
                    if (i > 0) json.Append(',');
                    json.Append(events.IsIncluded(i) ? "true" : "false");
                }
                json.Append(']');
            }
            json.Append('}');
            return json.ToString();
        }

        void SendDebug(Phone phone, bool playing)
        {
            phone.Connection.TakeInputStats(out float gap, out int count);
            json.Clear();
            json.Append("{\"t\":\"dbg\"");
            Flag("playing", playing);
            Number("gap", gap * 1000f);
            Number("rate", count / StateSeconds);
            if (playing)
            {
                Number("peak", phone.Input.TakePeakSwing());
                Number("need", SlapTuning.V.PhoneSwingToSlap);
            }
            json.Append('}');
            server.SendText(phone.Connection, json.ToString());
        }

        void Flag(string key, bool value) =>
            json.Append(",\"").Append(key).Append("\":").Append(value ? "true" : "false");

        void Number(string key, float value) =>
            json.Append(",\"").Append(key).Append("\":").Append(value.ToString("0.0", CultureInfo.InvariantCulture));

        void Names(int count, Func<int, string> nameOf)
        {
            json.Append('[');
            for (int i = 0; i < count; i++)
            {
                if (i > 0) json.Append(',');
                Quote(nameOf(i));
            }
            json.Append(']');
        }

        /// <summary>A JSON string. Names can come from anywhere: Steam personas, team votes.</summary>
        void Quote(string text)
        {
            json.Append('"');
            foreach (char c in text ?? "")
            {
                if (c == '"' || c == '\\') json.Append('\\').Append(c);
                else if (c < ' ') json.Append("\\u").Append(((int)c).ToString("x4"));
                else json.Append(c);
            }
            json.Append('"');
        }
    }
}
