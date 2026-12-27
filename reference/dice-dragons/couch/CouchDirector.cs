// Couch co-op is the desktop build only (COOP_PLAN §1): WebGL has no sockets.
#if UNITY_STANDALONE || UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using DiceDragons.Core;
using UnityEngine;

namespace DiceDragons.Couch
{
    /// <summary>
    /// Couch co-op with phones as controllers (COOP_PLAN §5), ported from Slap Soccer's CouchDirector. Runs the LAN
    /// server (CouchServer), turns joins and leaves into seats (CoopSession), takes the phones' taps into the
    /// fight's command stream, and keeps each phone told its hand, the pool, the enemies and the lobby. A phone is
    /// not a netcode client: it is an input source for a seat the host owns. The protocol is docs/COOP_PROTOCOL.md.
    ///
    /// Lives on a DontDestroyOnLoad object, so phones stay connected across the scene reload between runs.
    /// </summary>
    public sealed class CouchDirector : MonoBehaviour
    {
        public static CouchDirector Instance { get; private set; }

        const string WebFolder = "Phone";
        const float StateSeconds = 0.2f, HandSeconds = 0.05f;
        /// <summary>In the lobby, a phone gone this long gives up its seat. In a run it keeps it (a bot plays meanwhile).</summary>
        const float GraceSeconds = 30f;
        const int MaxNameLength = 12;

        [Serializable]
        class Message
        {
            public string t;
            public string token;
            public string name;
            public string cmd;
            public int v;
            public bool on;
            public bool debug;
        }

        class Phone
        {
            public string Token;
            public Seat Seat;
            public CouchConnection Connection;
            public float GoneSince = -1f;
            public string LastState, LastHand, LastPhase;
            public float BuzzUntil;
        }

        /// <summary>The address by IP: needs nothing from the network, so it's always the fallback.</summary>
        public string Url { get; private set; }
        /// <summary>The address the TV shows and the QR code holds: http://dice.local once the name is ours, else the IP.</summary>
        public string ShownUrl { get; private set; }
        /// <summary>The join code. Rebuilt (QrVersion counts up) when dice.local is claimed, a moment after the server starts.</summary>
        public Texture2D Qr { get; private set; }
        public int QrVersion { get; private set; }

        /// <summary>The big line on the join card: DICE.LOCAL (with its port if not 80), or the IP until the name is claimed.</summary>
        public string Address { get { return (ShownUrl ?? Url ?? "").Replace("http://", ""); } }

        /// <summary>The small line: the IP, for phones and networks that don't resolve .local names.</summary>
        public string FallbackAddress { get { return Url == ShownUrl ? "" : (Url ?? "").Replace("http://", ""); } }

        /// <summary>What to type on a phone: the friendly name once claimed, and the IP.</summary>
        public string TypedAddress
        {
            get { return string.IsNullOrEmpty(FallbackAddress) ? Address : Address + "  OR  " + FallbackAddress; }
        }

        /// <summary>The captain (or the TV) asked to start the run.</summary>
        public bool StartRequested { get; set; }

        CouchServer server;
        CouchNameResponder names;
        readonly List<Phone> phones = new List<Phone>();
        readonly Dictionary<int, Phone> byConnection = new Dictionary<int, Phone>();
        readonly Dictionary<int, Message> greeted = new Dictionary<int, Message>();
        readonly StringBuilder json = new StringBuilder(1024);
        float nextState, nextHand;

        /// <summary>Starts the server (once). False if no port would open or the page isn't there.</summary>
        public static bool Begin()
        {
            if (Instance != null) return true;
            string root = Path.Combine(Application.streamingAssetsPath, WebFolder);
            if (!File.Exists(Path.Combine(root, "index.html")))
            {
                Debug.LogError("DiceDragons: no phone page at " + root);
                return false;
            }
            var server = new CouchServer(root);
            if (!server.Start())
            {
                Debug.LogError("DiceDragons: the phone server found no free port");
                return false;
            }
            var host = new GameObject("CouchDirector");
            DontDestroyOnLoad(host);
            var director = host.AddComponent<CouchDirector>();
            director.server = server;
            string address = CouchServer.LanAddress();
            director.Url = server.Port == 80 ? "http://" + address : "http://" + address + ":" + server.Port;
            director.SetShownUrl(director.Url);
            director.names = CouchNameResponder.TryStart(address);
            Instance = director;
            Debug.Log("DiceDragons: phones join at " + director.Url);
            return true;
        }

        public static void End()
        {
            if (Instance == null) return;
            Instance.SayGoodbye();
            Destroy(Instance.gameObject);
            Instance = null;
        }

        /// <summary>
        /// The phones are told the game is over here (back to the menu, or the game closing). "again": they go back to
        /// the connecting page and keep dialling, so the next couch game picks them up (Andrew, Nov 14: they were left
        /// on the gameplay page).
        /// </summary>
        void SayGoodbye()
        {
            if (server == null) return;
            foreach (var phone in phones)
                if (phone.Connection != null) server.SendText(phone.Connection, "{\"t\":\"closed\",\"again\":true}");
        }

        /// <summary>The game is closing: the goodbyes go out before the sockets die with the process.</summary>
        void OnApplicationQuit()
        {
            if (server == null) return;
            SayGoodbye();
            server.Dispose();
            server = null;
            System.Threading.Thread.Sleep(150);
        }

        void OnDestroy()
        {
            if (server != null) server.Dispose();
            server = null;
            if (names != null) names.Dispose();
            names = null;
            if (Qr != null) Destroy(Qr);
            if (Instance == this) Instance = null;
        }

        /// <summary>Phones seated with a hero and ready (the lobby's START needs all of them).</summary>
        public bool AllReady
        {
            get
            {
                bool any = false;
                foreach (Seat s in CoopSession.Seats)
                {
                    if (s.hero < 0) continue;
                    any = true;
                    if (s.source == SeatSource.Phone && (!s.ready || !s.here)) return false;
                }
                return any;
            }
        }

        public int PhoneCount { get { return phones.Count; } }

        void SetShownUrl(string url)
        {
            ShownUrl = url;
            if (Qr != null) Destroy(Qr);
            Qr = QrCode.EncodeTexture(url);
            if (Qr != null) Qr.filterMode = FilterMode.Point;
            QrVersion++;
        }

        void Update()
        {
            if (server == null) return;
            // Hosted as dice.local (Andrew): once the name is ours, the TV shows it and the QR code holds it.
            string friendly = names != null ? names.Name : null;
            if (friendly != null)
            {
                string url = server.Port == 80 ? "http://" + friendly : "http://" + friendly + ":" + server.Port;
                if (url != ShownUrl) SetShownUrl(url);
            }
            CouchServer.Event e;
            while (server.Events.TryDequeue(out e))
            {
                if (e.Kind == CouchServer.EventKind.Text) OnText(e.Connection, e.Text);
                else OnClosed(e.Connection);
            }
            DropExpired();
            float now = Time.unscaledTime;
            if (now >= nextState)
            {
                nextState = now + StateSeconds;
                SendState();
            }
            if (now >= nextHand)
            {
                nextHand = now + HandSeconds;
                SendHands();
            }
        }

        // ---------- From the phones ----------

        void OnText(CouchConnection connection, string text)
        {
            Message m;
            try { m = JsonUtility.FromJson<Message>(text); }
            catch (ArgumentException) { return; }
            if (m == null) return;
            if (m.t == "hello") { Hello(connection, m); return; }
            if (!greeted.ContainsKey(connection.Id)) return;
            if (m.t == "profile") { Profile(connection, m); return; }

            Phone phone;
            if (!byConnection.TryGetValue(connection.Id, out phone)) return;
            Seat seat = phone.Seat;
            bool lobby = CoopSession.Phase == "lobby";
            // Drop in (Andrew, Nov 14): a phone that joined during a run picks and dresses its hero like in the lobby,
            // until its hero is in the band.
            bool picking = lobby || (seat.slot < 0 && !seat.gone);
            switch (m.t)
            {
                case "hero":
                    // The page sends the new hero straight away: the old one goes back in the pool.
                    if (!picking) break;
                    if (m.v < 0) seat.hero = -1;
                    else if (CoopSession.CanPick(m.v, seat))
                    {
                        seat.hero = m.v;
                        seat.look = 0;
                        CoopSession.RaiseLook(seat);
                    }
                    seat.ready = false;
                    break;
                case "look":
                    seat.look = Mathf.Clamp(m.v, 0, 3);
                    CoopSession.RaiseLook(seat);
                    break;
                case "ready":
                    if (!picking && !m.on) break; // in the band already: a run can't un-ready it
                    seat.ready = m.on && seat.hero >= 0;
                    break;
                case "cap":
                    if (IsCaptain(phone)) Captain(m, lobby);
                    break;
                case "tap":
                    // The captain runs the game (Andrew, Nov 13): only their tap is the TV's click.
                    if (IsCaptain(phone)) CoopSession.PhoneTap();
                    break;
                case "vote":
                    CoopVote.Cast(seat.id, m.v);
                    break;
                case "leave":
                    Forget(phone);
                    break;
                case "toggle":
                    if (GameClock.Paused) break; // taps while paused are dropped, not saved up
                    CoopSession.Submit(seat.id, CoopCommandKind.Toggle, m.v);
                    break;
                case "roll": if (!GameClock.Paused) CoopSession.Submit(seat.id, CoopCommandKind.Roll); break;
                case "bank": if (!GameClock.Paused) CoopSession.Submit(seat.id, CoopCommandKind.Bank); break;
                case "target": if (!GameClock.Paused) CoopSession.Submit(seat.id, CoopCommandKind.Target, m.v); break;
                case "item": if (!GameClock.Paused) CoopSession.Submit(seat.id, CoopCommandKind.Item); break;
                case "emote": if (!GameClock.Paused) CoopEmotes.Press(seat, m.v); break;
            }
            phone.LastState = null; // answer quickly
            nextState = 0f;
        }

        /// <summary>
        /// The party leader's phone runs the game from the sofa (Andrew, Nov 13): the same controls as the TV's lobby
        /// buttons and Esc, through the same calls.
        /// </summary>
        void Captain(Message m, bool lobby)
        {
            // The captain's pause menu has what the TV's has (Andrew, Nov 14): its LOBBY adds and removes bots and
            // players mid-run, so those work while the game is paused too.
            bool lobbyControls = lobby || (CoopPause.RunActive && GameClock.Paused);
            switch (m.cmd)
            {
                case "start":
                    if (lobby && AllReady) StartRequested = true;
                    break;
                case "addBot":
                    if (lobbyControls) CoopLobby.AddBot();
                    break;
                case "removeBot":
                    if (lobbyControls) CoopLobby.RemoveBot();
                    break;
                case "kick":
                {
                    Seat s = CoopSession.Find(m.v);
                    if (!lobbyControls || s == null) break;
                    Phone target = phones.Find(p => p.Seat == s);
                    if (target != null && IsCaptain(target)) break; // not yourself
                    if (target != null) Kick(s);
                    else CoopSession.Leave(s);
                    break;
                }
                case "pause":
                    CoopPause.Set(true);
                    break;
                case "resume":
                    CoopPause.Set(false);
                    break;
                case "mainMenu":
                    if (GameClock.Paused) CoopPause.ToMainMenu();
                    break;
                case "quit":
                    if (GameClock.Paused) GameMenus.Quit();
                    break;
                case "music":
                    GameSettings.MusicVolume = Mathf.Clamp01(m.v / 100f);
                    break;
                case "sfx":
                    GameSettings.SfxVolume = Mathf.Clamp01(m.v / 100f);
                    break;
            }
        }

        void Hello(CouchConnection connection, Message m)
        {
            // The token is the phone's seat key (kept in its localStorage): too short to be random is refused.
            if (string.IsNullOrEmpty(m.token) || m.token.Length < 16 || m.token.Length > 64) return;
            greeted[connection.Id] = m;
            Phone phone = phones.Find(p => p.Token == m.token);
            bool known = phone != null;
            if (known) Bind(phone, connection);

            json.Clear();
            json.Append("{\"t\":\"hello\",\"known\":").Append(known ? "true" : "false");
            if (known)
            {
                json.Append(",\"name\":");
                Quote(phone.Seat.name);
                json.Append(",\"hero\":").Append(phone.Seat.hero).Append(",\"look\":").Append(phone.Seat.look);
            }
            json.Append(",\"heroes\":[");
            GameContent content = GameContent.Instance;
            int count = content != null ? content.heroes.Count : 0;
            for (int i = 0; i < count; i++)
            {
                HeroDef hero = content.heroes[i];
                if (i > 0) json.Append(',');
                json.Append("{\"name\":");
                Quote(hero.displayName.ToUpperInvariant());
                json.Append(",\"color\":\"#").Append(ColorUtility.ToHtmlStringRGB(hero.cardColor)).Append("\",\"looks\":[");
                string[] schemes = hero.sheet != null && hero.sheet.schemes != null ? hero.sheet.schemes : new string[0];
                for (int k = 0; k < schemes.Length; k++)
                {
                    if (k > 0) json.Append(',');
                    Quote(schemes[k].ToUpperInvariant());
                }
                json.Append("],\"moves\":[");
                for (int k = 0; k < hero.bigMoves.Count; k++)
                {
                    if (k > 0) json.Append(',');
                    Quote(hero.bigMoves[k].rule.name.ToUpperInvariant());
                }
                json.Append("]}");
            }
            json.Append("]}");
            server.SendText(connection, json.ToString());
            if (known)
            {
                phone.LastState = phone.LastHand = null;
                nextState = nextHand = 0f;
            }
        }

        /// <summary>The phone's name: the first one joins (a seat with no hero yet); later ones rename.</summary>
        void Profile(CouchConnection connection, Message m)
        {
            string name = CleanName(m.name);
            string token = greeted[connection.Id].token;
            Phone phone = phones.Find(p => p.Token == token);
            if (phone == null)
            {
                // Drop in (Andrew, Nov 14): a phone may join a run under way; it picks a hero and falls in at the next
                // turn break. Only a full party turns it away.
                int seated = 0;
                foreach (Seat s in CoopSession.Seats) if (!s.gone) seated++;
                if (seated >= CoopSession.SeatCap)
                {
                    server.SendText(connection, "{\"t\":\"state\",\"phase\":\"" + CoopSession.Phase + "\",\"you\":0,\"name\":\"\",\"hero\":-1,\"banner\":\"THE GAME IS FULL\",\"taken\":[true,true,true],\"roster\":[],\"waitTap\":false}");
                    return;
                }
                phone = new Phone { Token = token, Seat = CoopSession.AddSeat(SeatSource.Phone, name) };
                phones.Add(phone);
                Bind(phone, connection);
                return;
            }
            phone.Seat.name = name;
        }

        void Bind(Phone phone, CouchConnection connection)
        {
            // The same phone back on a new socket takes over from the old one.
            if (phone.Connection != null && phone.Connection != connection)
            {
                byConnection.Remove(phone.Connection.Id);
                phone.Connection.Close();
            }
            phone.Connection = connection;
            phone.GoneSince = -1f;
            phone.LastState = phone.LastHand = null;
            phone.Seat.here = true;
            byConnection[connection.Id] = phone;
        }

        void OnClosed(CouchConnection connection)
        {
            greeted.Remove(connection.Id);
            Phone phone;
            if (!byConnection.TryGetValue(connection.Id, out phone)) return;
            byConnection.Remove(connection.Id);
            phone.Connection = null;
            phone.GoneSince = Time.unscaledTime;
            phone.Seat.here = false;
        }

        void DropExpired()
        {
            if (CoopSession.Phase != "lobby") return;
            for (int i = phones.Count - 1; i >= 0; i--)
            {
                Phone p = phones[i];
                if (p.Connection == null && p.GoneSince >= 0f && Time.unscaledTime - p.GoneSince > GraceSeconds) Forget(p);
            }
        }

        void Forget(Phone phone)
        {
            phones.Remove(phone);
            if (phone.Connection != null) byConnection.Remove(phone.Connection.Id);
            // In a run the hero ascends out first (drop out); in the lobby the seat simply goes.
            CoopSession.Leave(phone.Seat);
        }

        /// <summary>The TV removes a phone.</summary>
        public void Kick(Seat seat)
        {
            Phone phone = phones.Find(p => p.Seat == seat);
            if (phone == null) return;
            if (phone.Connection != null) server.SendText(phone.Connection, "{\"t\":\"kicked\"}");
            Forget(phone);
        }

        /// <summary>The earliest phone still here runs the lobby from the sofa.</summary>
        bool IsCaptain(Phone phone)
        {
            Phone captain = phones.Find(p => p.Connection != null);
            return captain == phone;
        }

        static string CleanName(string raw)
        {
            var name = new StringBuilder(MaxNameLength);
            if (raw != null)
                foreach (char c in raw)
                {
                    if (name.Length == MaxNameLength) break;
                    // The game's fonts are upper case letters, digits and a space.
                    if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == ' ') name.Append(char.ToUpperInvariant(c));
                }
            string clean = name.ToString().Trim();
            return clean.Length > 0 ? clean : "HERO";
        }

        // ---------- Haptics ----------

        /// <summary>navigator.vibrate patterns for the hand's one-shot events (Android only).</summary>
        static string Pattern(string ev)
        {
            switch (ev)
            {
                case "farkle": return "[30]";
                case "hot": return "[20,30,20]";
                case "huge": return "[40,30,45]";
                case "hit": return "[60,30,40]";
                case "pinned": return "[80]";
                case "stolen": return "[90,40,90]";
                default: return null;
            }
        }

        void Buzz(Phone phone, string ev)
        {
            string p = Pattern(ev);
            if (p == null || phone.Connection == null || Time.unscaledTime < phone.BuzzUntil) return;
            phone.BuzzUntil = Time.unscaledTime + 0.15f;
            server.SendText(phone.Connection, "{\"t\":\"buzz\",\"p\":" + p + "}");
        }

        // ---------- To the phones ----------

        void SendState()
        {
            foreach (Phone phone in phones)
            {
                if (phone.Connection == null) continue;
                Seat me = phone.Seat;
                json.Clear();
                json.Append("{\"t\":\"state\",\"phase\":\"").Append(CoopSession.Phase).Append("\",\"you\":").Append(me.id).Append(",\"name\":");
                Quote(me.name);
                json.Append(",\"hero\":").Append(me.hero).Append(",\"look\":").Append(me.look);
                Flag("ready", me.ready);
                Flag("captain", IsCaptain(phone));
                json.Append(",\"taken\":[");
                // On the couch heroes repeat (Andrew, Nov 14): nothing shows TAKEN, two phones can both be the knight.
                for (int h = 0; h < CoopSession.HeroCount; h++)
                {
                    if (h > 0) json.Append(',');
                    json.Append(CoopSession.CanPick(h, me) ? "false" : "true");
                }
                json.Append("],\"roster\":[");
                bool first = true;
                foreach (Seat s in CoopSession.Seats)
                {
                    if (s.gone) continue;
                    if (!first) json.Append(',');
                    first = false;
                    json.Append("{\"id\":").Append(s.id).Append(",\"name\":");
                    Quote(s.name);
                    json.Append(",\"hero\":").Append(s.hero).Append(",\"look\":").Append(s.look);
                    Flag("here", s.here);
                    Flag("ready", s.ready || s.source != SeatSource.Phone);
                    Flag("captain", phones.Find(p => p.Seat == s) != null && IsCaptain(phones.Find(p => p.Seat == s)));
                    Flag("bot", s.source == SeatSource.Bot);
                    Flag("joining", CoopPause.RunActive && s.slot < 0 && s.hero >= 0);
                    json.Append('}');
                }
                json.Append(']');
                bool captain = IsCaptain(phone), inLobby = CoopSession.Phase == "lobby";
                bool lobbyControls = inLobby || (CoopPause.RunActive && GameClock.Paused);
                Flag("canStart", inLobby && captain && AllReady);
                Flag("canAddBot", lobbyControls && captain && CoopLobby.CanAddBot());
                bool anyBot = false;
                foreach (Seat s in CoopSession.Seats) if (s.source == SeatSource.Bot && !s.gone) anyBot = true;
                Flag("canRemoveBot", lobbyControls && captain && anyBot);
                Flag("paused", GameClock.Paused);
                // Drop in: a seat in a run whose hero isn't in the band yet picks one (and waits for the next turn break).
                Flag("inBand", me.slot >= 0);
                Flag("running", CoopPause.RunActive);
                Flag("canQuit", GameMenus.CanQuit);
                json.Append(",\"music\":").Append(Mathf.RoundToInt(GameSettings.MusicVolume * 100f));
                json.Append(",\"sfx\":").Append(Mathf.RoundToInt(GameSettings.SfxVolume * 100f));
                bool waiting = CoopSession.WaitingForTap;
                Flag("waitTap", waiting && captain);
                Phone lead = phones.Find(p => p.Connection != null);
                json.Append(",\"waitWho\":");
                Quote(waiting && !captain && lead != null ? lead.Seat.name : "");
                AppendVote(me);
                json.Append(",\"banner\":");
                Quote(CoopSession.Banner);
                json.Append(",\"result\":");
                Quote(CoopSession.Result);
                json.Append('}');
                string state = json.ToString();
                if (phone.LastPhase != CoopSession.Phase)
                {
                    phone.LastPhase = CoopSession.Phase;
                    phone.LastHand = null;
                    nextHand = 0f;
                }
                if (state == phone.LastState) continue;
                phone.LastState = state;
                server.SendText(phone.Connection, state);
            }
        }

        /// <summary>The open vote (difficulty, shop) for this phone: options with live counts and its own pick.</summary>
        void AppendVote(Seat me)
        {
            json.Append(",\"vote\":");
            if (!CoopVote.Open)
            {
                json.Append("null");
                return;
            }
            json.Append("{\"kind\":");
            Quote(CoopVote.Kind);
            json.Append(",\"title\":");
            Quote(CoopVote.Title);
            json.Append(",\"options\":[");
            for (int i = 0; i < CoopVote.Options.Count; i++)
            {
                CoopVote.Option o = CoopVote.Options[i];
                if (i > 0) json.Append(',');
                json.Append("{\"name\":");
                Quote(o.name);
                json.Append(",\"blurb\":");
                Quote(o.blurb ?? "");
                json.Append(",\"color\":\"#").Append(ColorUtility.ToHtmlStringRGB(o.color)).Append('"');
                json.Append(",\"votes\":").Append(CoopVote.Count(i));
                Flag("off", o.off);
                json.Append('}');
            }
            json.Append("],\"mine\":").Append(CoopVote.VoteOf(me.id));
            json.Append(",\"voted\":").Append(CoopVote.Voted).Append(",\"voters\":").Append(CoopVote.Voters).Append('}');
        }

        void SendHands()
        {
            CoopFightView view = CoopFightView.Current;
            if (view == null || view.combat == null) return;
            Combat combat = view.combat;
            foreach (Phone phone in phones)
            {
                if (phone.Connection == null) continue;
                int h = view.PartyIndexOfSeat(phone.Seat.id);
                if (h < 0) continue;
                string hand = Hand(view, combat, h);
                if (hand == phone.LastHand) continue;
                // A new one-shot event buzzes the phone.
                string ev = view.lastEvent[h];
                if (phone.LastHand != null && ev != null && !phone.LastHand.Contains("\"eventId\":" + view.eventId[h] + "}")) Buzz(phone, ev);
                phone.LastHand = hand;
                server.SendText(phone.Connection, hand);
            }
        }

        string Hand(CoopFightView view, Combat combat, int h)
        {
            HeroState hero = combat.Party[h];
            TurnHand hand = hero.Hand;
            HandPhase phase = hand.Phase;
            // Turn-based: only the player whose turn the TV has announced can play.
            bool mine = view.turnShown == h && view.turnIdShown == view.match.TurnId;
            bool planning = mine && combat.Phase == CombatPhase.Planning && hero.Alive && !hero.HasPlanned;
            bool[] mask = hand.ScoringMask();
            json.Clear();
            json.Append("{\"t\":\"hand\",\"faces\":[");
            for (int i = 0; i < TurnHand.DiceCount; i++) json.Append(i > 0 ? "," : "").Append(hand.Faces[i]);
            json.Append("],\"kept\":");
            Bools(i => hand.Kept[i]);
            json.Append(",\"sel\":");
            Bools(i => hand.Selected[i]);
            json.Append(",\"pick\":");
            // Selected dice stay tappable so they can be put back.
            Bools(i => planning && phase == HandPhase.Choosing && (mask[i] || hand.Selected[i]) && !hand.Kept[i]);
            json.Append(",\"pinned\":");
            Bools(i => hand.IsPinned(i));
            Flag("stolen", view.diceStolen);
            json.Append(",\"phase\":\"").Append(PhaseName(phase)).Append('"');
            int points = hand.Points;
            json.Append(",\"points\":").Append(points).Append(",\"combo\":");
            Quote(phase == HandPhase.Choosing ? hand.Selection.BestLabel ?? "" : "");
            json.Append(",\"tier\":").Append((int)hand.Tier);
            bool hot = hand.WouldBeHotDice || hand.HotDice;
            bool huge = planning && combat.HugePlayReady(h);
            // A bust passes the turn and a Lucky Strike fires by itself: neither is rolled on.
            bool canRoll = planning && hand.CanRoll && !hot && phase != HandPhase.LuckyStrike;
            bool canBank = planning && (huge || combat.Unlocked(h).Contains(ActionKind.Attack));
            Flag("canRoll", canRoll);
            Flag("canBank", canBank);
            int odds = phase == HandPhase.Choosing && hand.Selection.valid && !hot ? Mathf.RoundToInt((float)(hand.NextRollFarkleChance * 100.0)) : -1;
            json.Append(",\"odds\":").Append(odds);
            Flag("huge", huge);
            BigMove next = phase == HandPhase.LuckyStrike ? null : view.match.NextMove(h);
            json.Append(",\"hugeName\":");
            Quote(phase == HandPhase.LuckyStrike ? "LUCKY STRIKE" : next != null ? next.name.ToUpperInvariant() : "");
            json.Append(",\"attack\":").Append(points > 0 ? combat.AttackDamage(h, points) : 0);
            json.Append(",\"meter\":").Append(combat.ChargeOf(h)).Append(",\"meterMax\":").Append(combat.ChargeMax);
            // The pool as the TV shows it is the queue's, but the phone wants the truth now.
            json.Append(",\"pool\":").Append(combat.PartyHp).Append(",\"poolMax\":").Append(combat.PartyMaxHp);
            json.Append(",\"target\":").Append(view.match.Target(h)).Append(",\"enemies\":[");
            for (int e = 0; e < combat.Enemies.Count; e++)
            {
                EnemyState en = combat.Enemies[e];
                if (e > 0) json.Append(',');
                json.Append("{\"name\":");
                Quote(en.Name.ToUpperInvariant());
                json.Append(",\"hp\":").Append(en.Hp).Append(",\"max\":").Append(en.MaxHp);
                Flag("alive", en.Alive);
                Flag("big", en.Intent != null && (en.Intent.intent == IntentKind.BigAttack || en.Intent.intent == IntentKind.Windup));
                json.Append('}');
            }
            json.Append("],\"items\":").Append(combat.LuckyDice);
            json.Append(",\"roll\":").Append(view.rolls[h]).Append(",\"rolled\":");
            Bools(i => hand.LastRolled[i]);
            json.Append(",\"busy\":");
            Quote(view.busy);
            Flag("turn", mine);
            int turnSeat = view.turnShown >= 0 && view.turnShown < view.seats.Count ? view.turnShown : -1;
            json.Append(",\"turnName\":");
            Seat ts = turnSeat >= 0 ? view.seats[turnSeat] : null;
            GameContent gc = GameContent.Instance;
            Quote(ts == null ? "" : ts.source == SeatSource.Bot && gc != null && ts.hero >= 0 && ts.hero < gc.heroes.Count ? gc.heroes[ts.hero].displayName.ToUpperInvariant() : ts.name);
            json.Append(",\"turnHero\":").Append(turnSeat >= 0 ? view.seats[turnSeat].hero : -1);
            json.Append(",\"turnId\":").Append(view.turnIdShown);
            json.Append(",\"event\":");
            Quote(view.lastEvent[h] ?? "");
            json.Append(",\"eventId\":").Append(view.eventId[h]).Append('}');
            return json.ToString();
        }

        static string PhaseName(HandPhase phase)
        {
            switch (phase)
            {
                case HandPhase.Ready: return "ready";
                case HandPhase.Choosing: return "choosing";
                case HandPhase.Farkled: return "farkled";
                case HandPhase.LuckyStrike: return "lucky";
                default: return "locked";
            }
        }

        void Bools(Func<int, bool> value)
        {
            json.Append('[');
            for (int i = 0; i < TurnHand.DiceCount; i++) json.Append(i > 0 ? "," : "").Append(value(i) ? "true" : "false");
            json.Append(']');
        }

        void Flag(string key, bool value)
        {
            json.Append(",\"").Append(key).Append("\":").Append(value ? "true" : "false");
        }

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
#endif
