using System;
using System.Collections.Generic;
using System.IO;

namespace EasyCoop
{
    public enum CoopPhase : byte { Lobby, Playing, Ended }

    /// <summary>
    /// The whole co-op session: who's in, whose controls are whose, what phase it's in, and the link to other PCs. It has no
    /// engine in it. The engine calls Tick once a frame and feeds it the local devices; the game reads seats and calls the host
    /// methods. Solo, couch, LAN and Steam all run through the same calls.
    ///
    /// One PC is the host (peer 0) and decides everything. Phones, pads and bots are seats at the host with no network of their
    /// own, which is why they mix freely with players on other PCs.
    /// </summary>
    public sealed partial class CoopSession : IDisposable
    {
        const double LobbyGraceSeconds = 30, InputEvery = 1.0 / 30, PoseEvery = 1.0 / 30, PingEvery = 0.5, PeerTimeout = 10;

        public readonly CoopConfig Config;
        public readonly SeatRoster Seats = new SeatRoster();
        public readonly CommandStream Commands = new CommandStream();
        public readonly CoopWorld World;
        public Couch.CouchHost Couch { get; private set; }

        public CoopPhase Phase { get; private set; } = CoopPhase.Lobby;
        public bool Paused { get; private set; }
        /// <summary>The same on every PC for this game. Seed the rules' CoopRandom with it.</summary>
        public uint Seed { get; private set; }
        /// <summary>Counts the games in this session, from 1.</summary>
        public int GameNumber { get; private set; }
        /// <summary>Who was in at the start of this game, in turn order. Anyone since came or went by a "$join" or "$leave" move.</summary>
        public int[] StartSeats { get; private set; } = Array.Empty<int>();
        /// <summary>What EndGame said ("VICTORY!").</summary>
        public string Result { get; private set; } = "";
        public CoopVote Vote { get; private set; }

        /// <summary>This PC decides: alone, on the couch, or as the online host.</summary>
        public bool IsHost => transport == null || transport.IsHost;
        public bool IsOnline => transport != null;
        /// <summary>A client that the host has let in (always true for a host).</summary>
        public bool Joined => IsHost || welcomed;
        public int LocalPeer { get; private set; }
        /// <summary>The host's clock, the same on every PC to within a few milliseconds.</summary>
        public double HostTime => now + clockOffset;

        // Runs on every PC
        public event Action GameStarted, GameEnded, LobbyOpened;
        public event Action<bool> PauseChanged;
        public event Action SeatsChanged;
        /// <summary>Someone's in the game, at the start or by dropping in. The host spawns their character here.</summary>
        public event Action<Seat> PlayerIn;
        /// <summary>Someone's out of the game for good. Things they controlled are despawned right after.</summary>
        public event Action<Seat> PlayerOut;
        public event Action<Seat, int> Emoted;
        /// <summary>The link to the host is gone (or never came up). The session is back to an empty local lobby.</summary>
        public event Action<string> Disconnected;

        /// <summary>Real-time bots: this tick's controls for a bot's seat. Without one they stand still.</summary>
        public Func<Seat, CoopInput> BotInput;
        /// <summary>Turn-based bots: which of the seat's choices to press, -1 to wait. Without one they pick at random.</summary>
        public Func<Seat, int> BotChoice;

        ICoopTransport transport;
        double now, clockOffset, nextInput, nextPose, nextPing;
        double bestTrip = double.MaxValue;
        bool welcomed, started;
        double lastHeardHost;
        readonly string peerToken;
        readonly CoopRandom luck = new CoopRandom((uint)Environment.TickCount ^ (uint)Guid.NewGuid().GetHashCode());
        readonly Dictionary<int, double> botActsAt = new Dictionary<int, double>();
        Action<int> voteDone;
        bool voteDirty;

        /// <param name="peerToken">Kept by the engine between runs of the game, so a crashed player gets their seat back.</param>
        public CoopSession(CoopConfig config, string peerToken = null)
        {
            Config = config;
            this.peerToken = string.IsNullOrEmpty(peerToken) ? Guid.NewGuid().ToString("N") : peerToken;
            World = new CoopWorld { Session = this };
        }

        // ---------- Phones ----------

        /// <summary>Host only: serve the phone page and take phones as players. False if no port would open or the page isn't there.</summary>
        public bool OpenCouch(string webRoot, System.Net.IPAddress bind = null)
        {
            if (Couch != null) return true;
            Couch = EasyCoop.Couch.CouchHost.TryOpen(this, webRoot, bind);
            return Couch != null;
        }

        public void CloseCouch()
        {
            Couch?.Dispose();
            Couch = null;
            foreach (var s in new List<Seat>(Seats.All)) if (s.Source == SeatSource.Phone) RemoveSeat(s);
        }

        // ---------- Seats ----------

        /// <summary>
        /// A player sits down at this PC. Use one key per device ("keyboard", "pad:3"): the same key gets the same seat back.
        /// At a client the seat comes a moment later, when the host has said yes: look for it with LocalSeat.
        /// </summary>
        public Seat Join(SeatSource source, string deviceKey, string name = null)
        {
            var mine = LocalSeat(deviceKey);
            if (mine != null) { if (IsHost) Return(mine, 0); return mine; }
            if (IsHost) return Admit(source, 0, "0/" + deviceKey, deviceKey, name);
            Send(0, Begin(Msg.SeatRequest).U8((int)source).Str(deviceKey).Str(name ?? ""), true);
            return null;
        }

        public Seat LocalSeat(string deviceKey)
        {
            foreach (var s in Seats.All) if (s.Peer == LocalPeer && s.DeviceKey == deviceKey && deviceKey.Length > 0) return s;
            return null;
        }

        public bool IsLocal(Seat s) => s.Peer == LocalPeer;
        public bool IsFull => Seats.Count >= Config.MaxPlayers;

        /// <summary>Host: a seat for a new player, or their old one if the token's known. Null if there's no room.</summary>
        internal Seat Admit(SeatSource source, int peer, string token, string deviceKey, string name)
        {
            var seat = Seats.ByToken(token);
            if (seat != null)
            {
                if (seat.Here && seat.Peer != peer) seat = null; // two copies of the game on one PC share a token: not the same player
                else { Return(seat, peer); seat.DeviceKey = deviceKey; return seat; }
                token = "";
            }
            if (IsFull && !MakeRoom()) return null;
            seat = Seats.Add(source, peer, token, SeatRoster.CleanName(name, "PLAYER " + (Seats.Count + 1)));
            seat.DeviceKey = deviceKey;
            seat.Character = NextCharacter(seat);
            seat.Ready = source == SeatSource.Bot;
            RosterChanged();
            return seat;
        }

        /// <summary>A person beats a bot to the last seat, before the game starts.</summary>
        bool MakeRoom()
        {
            if (Phase == CoopPhase.Playing) return false;
            for (int i = Seats.Count - 1; i >= 0; i--)
                if (Seats.All[i].Source == SeatSource.Bot) { RemoveSeat(Seats.All[i]); return true; }
            return false;
        }

        void Return(Seat s, int peer)
        {
            if (s.Here && s.Peer == peer) return;
            s.Here = true;
            s.Peer = peer;
            s.BotTookOver = false;
            s.Controls.Clear();
            RosterChanged();
        }

        /// <summary>Host: the device or the PC went away. The seat waits for it, and the host moves its things meanwhile.</summary>
        public void Away(Seat s)
        {
            if (!IsHost || !s.Here) return;
            s.Here = false;
            s.AwaySince = now;
            s.Peer = 0;
            s.Controls.Clear();
            RosterChanged();
        }

        /// <summary>The device is back (a pad plugged in again).</summary>
        public void Back(Seat s) { if (IsHost) Return(s, 0); }

        public void SetName(Seat s, string name) => Edit(s, SeatField.Name, 0, name);
        public void SetColor(Seat s, int color) => Edit(s, SeatField.Color, color);
        public void SetCharacter(Seat s, int character) => Edit(s, SeatField.Character, character);
        public void SetReady(Seat s, bool ready) => Edit(s, SeatField.Ready, ready ? 1 : 0);
        /// <summary>Give up the seat (yours, or as the host anyone's).</summary>
        public void Leave(Seat s) => Edit(s, SeatField.Leave, 0);

        enum SeatField : byte { Name, Color, Character, Ready, Leave }

        void Edit(Seat s, SeatField field, int value, string text = "")
        {
            if (IsHost) Apply(s, field, value, text);
            else Send(0, Begin(Msg.SeatEdit).I32(s.Id).U8((int)field).I32(value).Str(text ?? ""), true);
        }

        void Apply(Seat s, SeatField field, int value, string text)
        {
            switch (field)
            {
                case SeatField.Name: s.Name = SeatRoster.CleanName(text, s.Name); break;
                case SeatField.Color:
                {
                    int n = CoopConfig.PlayerColors.Length, step = value - s.Color < 0 ? -1 : 1;
                    value = (value % n + n) % n;
                    for (int i = 0; i < n && ColorTaken(value, s); i++) value = ((value + step) % n + n) % n; // on to the next free one
                    s.Color = value;
                    break;
                }
                case SeatField.Character:
                    if (!s.Playing && CanPick(value, s)) s.Character = value;
                    break;
                case SeatField.Ready:
                    if (s.Playing && Phase == CoopPhase.Playing) return;
                    s.Ready = value != 0 && (Config.Characters.Count == 0 || s.Character >= 0);
                    if (s.Ready && Phase == CoopPhase.Playing && Config.DropIn) LetIn(s);
                    break;
                case SeatField.Leave: RemoveSeat(s); return;
            }
            RosterChanged();
        }

        bool ColorTaken(int color, Seat except)
        {
            if (Seats.Count > CoopConfig.PlayerColors.Length) return false;
            foreach (var s in Seats.All) if (s != except && s.Color == color) return true;
            return false;
        }

        public bool CanPick(int character, Seat seat)
        {
            if (character < 0 || character >= Config.Characters.Count) return false;
            if (Config.RepeatCharacters) return true;
            foreach (var s in Seats.All) if (s != seat && s.Character == character) return false;
            return true;
        }

        /// <summary>The character picked least so far.</summary>
        int NextCharacter(Seat seat)
        {
            int best = -1, fewest = int.MaxValue;
            for (int c = 0; c < Config.Characters.Count; c++)
            {
                if (!CanPick(c, seat)) continue;
                int n = 0;
                foreach (var s in Seats.All) if (s != seat && s.Character == c) n++;
                if (n < fewest) { best = c; fewest = n; }
            }
            return best;
        }

        public Seat AddBot()
        {
            if (!IsHost || IsFull) return null;
            int n = 1;
            foreach (var s in Seats.All) if (s.Source == SeatSource.Bot) n++;
            var bot = Admit(SeatSource.Bot, 0, "", "", "BOT " + n);
            if (bot != null && Phase == CoopPhase.Playing && Config.DropIn) LetIn(bot);
            return bot;
        }

        public bool RemoveBot()
        {
            if (!IsHost) return false;
            for (int i = Seats.Count - 1; i >= 0; i--)
                if (Seats.All[i].Source == SeatSource.Bot) { RemoveSeat(Seats.All[i]); return true; }
            return false;
        }

        /// <summary>Host only.</summary>
        public void Kick(Seat s)
        {
            if (!IsHost) return;
            if (s.Source == SeatSource.Phone) Couch?.SayKicked(s);
            int peer = s.Peer;
            RemoveSeat(s);
            if (peer == 0) return;
            foreach (var o in Seats.All) if (o.Peer == peer) return;
            Reject(peer, "YOU WERE REMOVED FROM THE GAME");
        }

        void RemoveSeat(Seat s)
        {
            if (Seats.Find(s.Id) != s) return;
            if (s.Playing && Phase == CoopPhase.Playing)
            {
                if (Config.Sync == "turns") Stamp(new CoopCommand(s.Id, LeaveMove));
                Out(s);
            }
            Seats.Remove(s);
            botActsAt.Remove(s.Id);
            Vote?.Cast.Remove(s.Id);
            RosterChanged();
        }

        void Out(Seat s)
        {
            s.Playing = false;
            PlayerOut?.Invoke(s);
            if (!IsHost) return;
            foreach (var t in new List<CoopThing>(World.Things)) if (t.Seat == s.Id) World.Despawn(t);
        }

        void RosterChanged()
        {
            Seat captain = null;
            foreach (var s in Seats.All) if (captain == null && s.IsHuman && s.Here && s.Peer == 0) captain = s;
            foreach (var s in Seats.All) if (captain == null && s.IsHuman && s.Here) captain = s;
            foreach (var s in Seats.All) s.Captain = s == captain;
            World.ClaimAll();
            if (IsHost && transport != null) SendRosters();
            SeatsChanged?.Invoke();
        }

        // ---------- The game's course (host only) ----------

        /// <summary>Moves the session itself puts in a turn-based game's stream, for its rules to follow.</summary>
        public const string JoinMove = "$join", LeaveMove = "$leave";

        /// <summary>Why the game can't start yet, "" if it can.</summary>
        public string StartBlocker
        {
            get
            {
                if (Phase == CoopPhase.Playing) return "ALREADY PLAYING";
                if (Seats.Count < Config.MinPlayers) return Config.MinPlayers == 1 ? "NOBODY'S IN YET" : "NEEDS " + Config.MinPlayers + " PLAYERS";
                foreach (var s in Seats.All) if (s.Here && !s.Ready) return "WAITING FOR " + s.Name;
                return "";
            }
        }

        public bool StartGame()
        {
            if (!IsHost || StartBlocker.Length > 0) return false;
            foreach (var s in new List<Seat>(Seats.All)) if (!s.Here) RemoveSeat(s);
            if (Seats.Count == 0) return false;
            var ids = new List<int>();
            foreach (var s in Seats.All) { s.Playing = true; s.BotTookOver = false; ids.Add(s.Id); }
            World.Clear();
            Seed = (uint)luck.Next() | 1;
            GameNumber++;
            StartSeats = ids.ToArray();
            Phase = CoopPhase.Playing;
            Paused = false;
            Result = "";
            RosterChanged();
            SendAll(PhaseMessage());
            Begun();
            return true;
        }

        /// <summary>The same on the host and every client: rules reset, then everyone in.</summary>
        void Begun()
        {
            Commands.Restart(Seed);
            GameStarted?.Invoke();
            foreach (var s in Seats.Playing()) PlayerIn?.Invoke(s);
        }

        /// <summary>Bring a waiting player into the running game. Ready does this by itself when dropIn is on.</summary>
        public void LetIn(Seat s)
        {
            if (!IsHost || Phase != CoopPhase.Playing || s.Playing) return;
            s.Playing = true;
            s.Ready = true;
            RosterChanged(); // clients learn who they are before the move that adds them
            if (Config.Sync == "turns") Stamp(new CoopCommand(s.Id, JoinMove));
            PlayerIn?.Invoke(s);
        }

        public void EndGame(string result)
        {
            if (!IsHost || Phase != CoopPhase.Playing) return;
            Phase = CoopPhase.Ended;
            Result = result ?? "";
            SetPausedHere(false);
            SendAll(PhaseMessage());
            GameEnded?.Invoke();
        }

        public void ReturnToLobby()
        {
            if (!IsHost || Phase == CoopPhase.Lobby) return;
            CloseVote();
            SetPausedHere(false);
            Phase = CoopPhase.Lobby;
            foreach (var s in new List<Seat>(Seats.All))
            {
                s.Playing = false;
                if (!s.Here && s.Source != SeatSource.Bot) { RemoveSeat(s); continue; }
                s.Ready = s.Source == SeatSource.Bot;
                s.View.Clear();
            }
            World.Clear();
            RosterChanged();
            SendAll(PhaseMessage());
            LobbyOpened?.Invoke();
        }

        public void SetPaused(bool paused)
        {
            if (!IsHost || Phase != CoopPhase.Playing || paused == Paused) return;
            SetPausedHere(paused);
            SendAll(PhaseMessage());
        }

        void SetPausedHere(bool paused)
        {
            if (paused == Paused) return;
            Paused = paused;
            PauseChanged?.Invoke(paused);
        }

        // ---------- Moves ----------

        /// <summary>A player's move. It counts once the host has checked it, and then runs on every PC through Commands.Apply.</summary>
        public void Submit(Seat s, string kind, int a = 0, int b = 0)
        {
            if (Paused || Phase != CoopPhase.Playing) return;
            if (IsHost) Judge(s, new CoopCommand(s.Id, kind, a, b));
            else Send(0, Begin(Msg.Move).I32(s.Id).Str(kind).I32(a).I32(b), true);
        }

        /// <summary>Host only: a move of the game's own (an enemy acts, time's up). Not checked.</summary>
        public void SubmitHost(string kind, int a = 0, int b = 0)
        {
            if (IsHost && Phase == CoopPhase.Playing) Stamp(new CoopCommand(0, kind, a, b));
        }

        void Judge(Seat s, CoopCommand c)
        {
            if (!s.Playing || string.IsNullOrEmpty(c.Kind) || c.Kind[0] == '$') return;
            // Moves made earlier this tick come first: this one must fit the state they leave.
            RunMoves();
            bool ok = Commands.Validate != null ? Commands.Validate(c) : s.View.Offers(c.Kind, c.A, c.B);
            if (ok) Stamp(c);
        }

        void Stamp(CoopCommand c)
        {
            c = Commands.Stamp(c);
            SendAll(WriteMove(Begin(Msg.Stamped).Bool(false), c));
            Commands.Arrive(c);
        }

        bool runningMoves;

        void RunMoves()
        {
            if (runningMoves) return; // a move that makes a move: it's next in the queue
            runningMoves = true;
            try
            {
                while (Phase == CoopPhase.Playing && Commands.Next(out var c, out bool gap))
                {
                    Commands.Run(c);
                    if (IsHost) { if (Commands.StateHash != null && transport != null) SendAll(Begin(Msg.Hash).I32(c.Seq).U32(Commands.StateHash())); }
                    else CheckHash();
                    if (gap) break;
                }
            }
            finally { runningMoves = false; }
        }

        // ---------- Votes ----------

        /// <summary>Host only. Ask every human player. Done gets the winning option, on the host.</summary>
        public void OpenVote(string title, IEnumerable<string> options, double seconds, Action<int> done)
        {
            if (!IsHost) return;
            CloseVote();
            Vote = new CoopVote { Title = title, EndsAt = HostTime + seconds };
            Vote.Options.AddRange(options);
            voteDone = done;
            voteDirty = true;
        }

        public void CastVote(Seat s, int option)
        {
            if (Vote == null) return;
            if (!IsHost) { Send(0, Begin(Msg.Vote).I32(s.Id).I32(option), true); return; }
            if (!s.IsHuman || option < 0 || option >= Vote.Options.Count) return;
            Vote.Cast[s.Id] = option;
            voteDirty = true;
        }

        void CloseVote()
        {
            if (Vote == null) return;
            Vote = null;
            voteDone = null;
            voteDirty = true;
        }

        void TickVote()
        {
            if (Vote != null && !Paused)
            {
                int voters = 0, voted = 0;
                foreach (var s in Seats.All)
                    if (s.IsHuman && s.Here) { voters++; if (Vote.Cast.ContainsKey(s.Id)) voted++; }
                if (HostTime >= Vote.EndsAt || (voters > 0 && voted >= voters))
                {
                    int winner = Vote.Winner(luck);
                    var done = voteDone;
                    CloseVote();
                    done?.Invoke(winner);
                }
            }
            if (!voteDirty) return;
            voteDirty = false;
            SendAll(VoteMessage());
        }

        // ---------- Emotes, and the game's own messages ----------

        public void Emote(Seat s, int emote)
        {
            if (emote < 0 || emote >= Config.Emotes.Count) return;
            if (!IsHost) { Send(0, Begin(Msg.Emote).I32(s.Id).U8(emote), true); return; }
            SendAll(Begin(Msg.Emote).I32(s.Id).U8(emote));
            Emoted?.Invoke(s, emote);
        }

        readonly Dictionary<string, Action<int, WireReader>> handlers = new Dictionary<string, Action<int, WireReader>>();

        /// <summary>
        /// Listen for a message. Told messages run on the host, with the PC that sent them (check it: Seats.Find(id).Peer == from).
        /// Announced ones run on every PC, from 0.
        /// </summary>
        public void On(string message, Action<int, WireReader> run) => handlers[message] = run;

        /// <summary>To the host ("I hit thing 12"). At the host it runs straight away.</summary>
        public void Tell(string message, WireWriter body = null) => Post(message, body, false);
        /// <summary>Host only: to every PC, this one included ("boom at 3, 4").</summary>
        public void Announce(string message, WireWriter body = null) => Post(message, body, true);

        void Post(string message, WireWriter body, bool all)
        {
            var data = body != null ? body.ToArray() : Array.Empty<byte>();
            if (all && !IsHost) throw new InvalidOperationException("CoopSession.Announce is the host's job. Use Tell.");
            if (all) SendAll(Begin(Msg.Game).Str(message).Raw(data, 0, data.Length));
            else if (!IsHost) { Send(0, Begin(Msg.Game).Str(message).Raw(data, 0, data.Length), true); return; }
            Hear(message, LocalPeer, new WireReader(data));
        }

        void Hear(string message, int from, WireReader r)
        {
            if (handlers.TryGetValue(message, out var run)) run(from, r);
            else CoopLog.Warn("Nobody listens for the message \"" + message + "\"");
        }

        // ---------- Every frame ----------

        /// <param name="time">Real seconds that never stop or go back (not the game's scaled time).</param>
        public void Tick(double time)
        {
            now = time;
            if (!started) { started = true; nextPing = lastHeardHost = time; }
            Receive();
            Couch?.Tick(time);
            foreach (var s in Seats.All)
            {
                if (IsHost && s.BotDriven && s.Playing && BotInput != null) s.Controls.Feed(BotInput(s));
                s.Controls.Sample(time);
            }
            if (IsHost)
            {
                TickAway();
                TickBots();
            }
            RunMoves();
            if (IsHost) TickVote();
            SendSteady();
        }

        void TickAway()
        {
            for (int i = Seats.Count - 1; i >= 0; i--)
            {
                var s = Seats.All[i];
                if (s.Here || s.Source == SeatSource.Bot) continue;
                double gone = now - s.AwaySince;
                if (!s.Playing || Phase != CoopPhase.Playing) { if (gone > LobbyGraceSeconds) RemoveSeat(s); }
                else if (!s.BotTookOver && Config.BotsFillAway && gone > Config.AwaySeconds) { s.BotTookOver = true; RosterChanged(); }
            }
        }

        /// <summary>Bots press one of the choices on their screen, after a moment's thought.</summary>
        void TickBots()
        {
            if (Phase != CoopPhase.Playing || Paused) return;
            foreach (var s in Seats.Playing())
            {
                if (!s.BotDriven || s.View.Choices.Count == 0) { botActsAt.Remove(s.Id); continue; }
                if (!botActsAt.TryGetValue(s.Id, out double at)) { botActsAt[s.Id] = now + 0.6 + luck.Value() * 0.6; continue; }
                if (now < at) continue;
                botActsAt.Remove(s.Id);
                int pick = BotChoice != null ? BotChoice(s) : RandomChoice(s);
                if (pick < 0 || pick >= s.View.Choices.Count || s.View.Choices[pick].Disabled) continue;
                var c = s.View.Choices[pick];
                Submit(s, c.Kind, c.A, c.B);
            }
        }

        int RandomChoice(Seat s)
        {
            var open = new List<int>();
            for (int i = 0; i < s.View.Choices.Count; i++) if (!s.View.Choices[i].Disabled) open.Add(i);
            return open.Count == 0 ? -1 : open[luck.Range(0, open.Count)];
        }

        public void Dispose()
        {
            CloseCouch();
            CloseLink("");
        }
    }
}
