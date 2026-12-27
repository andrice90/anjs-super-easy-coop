using System;
using System.Collections.Generic;
using System.IO;

namespace EasyCoop
{
    // The link to other PCs. The message formats are in docs/PROTOCOL.md.
    public sealed partial class CoopSession
    {
        const uint Magic = 0x434F4F50; // "COOP"
        /// <summary>The kit's own format. CoopConfig.Protocol is the game's.</summary>
        const int WireVersion = 1;
        const int MaxPoseBytes = 1000;

        enum Msg : byte
        {
            Hello = 1, Welcome, Reject, SeatRequest, SeatEdit, Roster, Phase, Input, Move, Stamped, Hash, Resync,
            Spawn, Despawn, Value, Teleport, Poses, Game, Emote, Vote, Ping, Pong, Arrived, Ask, Shout,
        }

        sealed class PeerState
        {
            public bool Greeted;
            public string Token = "";
            public double Heard, LastResync = double.NegativeInfinity;
            public readonly HashSet<string> Arrived = new HashSet<string>();
        }

        readonly Dictionary<int, PeerState> peers = new Dictionary<int, PeerState>();
        readonly WireWriter writer = new WireWriter();
        readonly Dictionary<int, CoopInput> unsent = new Dictionary<int, CoopInput>();
        int hashSeq = -1;
        uint hashWant;

        /// <summary>How many other PCs are connected (host).</summary>
        public int PeerCount
        {
            get
            {
                int n = 0;
                foreach (var p in peers.Values) if (p.Greeted) n++;
                return n;
            }
        }

        // ---------- Opening and closing ----------

        /// <summary>Open this session to other PCs. The seats already here stay.</summary>
        public bool HostOnline(ICoopTransport t, out string error)
        {
            if (!IsHost || transport != null) { error = "ALREADY ONLINE"; t.Dispose(); return false; }
            if (!t.Start()) { error = t.Error; t.Dispose(); return false; }
            transport = t;
            error = "";
            return true;
        }

        /// <summary>Leave whatever's going on here and join another PC's game. Watch Joined, or Disconnected for a no.</summary>
        public bool JoinOnline(ICoopTransport t, out string error)
        {
            CloseCouch();
            CloseLink("");
            EmptyLobby();
            if (!t.Start()) { error = t.Error; t.Dispose(); return false; }
            transport = t;
            LocalPeer = -1; // until the host says
            lastHeardHost = now;
            error = "";
            return true;
        }

        /// <summary>Host: close the game to other PCs. Client: leave it.</summary>
        public void LeaveOnline()
        {
            if (transport == null) return;
            bool client = !IsHost;
            CloseLink("THE HOST CLOSED THE GAME");
            if (client) EmptyLobby();
        }

        void CloseLink(string goodbye)
        {
            if (transport == null) return;
            var t = transport;
            if (t.IsHost)
                foreach (int peer in new List<int>(peers.Keys))
                {
                    Reject(peer, goodbye);
                    PeerLeft(peer);
                }
            transport = null;
            peers.Clear();
            t.Dispose();
            welcomed = false;
            LocalPeer = 0;
            clockOffset = 0;
            bestTrip = double.MaxValue;
        }

        void EmptyLobby()
        {
            bool wasOut = Phase != CoopPhase.Lobby;
            World.Clear();
            Seats.Clear();
            Vote = null;
            SetPausedHere(false);
            Phase = CoopPhase.Lobby;
            hashSeq = -1;
            unsent.Clear();
            SeatsChanged?.Invoke();
            if (wasOut) LobbyOpened?.Invoke();
        }

        void LostHost(string reason)
        {
            CloseLink("");
            EmptyLobby();
            Disconnected?.Invoke(reason);
        }

        void PeerLeft(int peer)
        {
            peers.Remove(peer);
            foreach (var s in new List<Seat>(Seats.All))
            {
                if (s.Peer != peer) continue;
                if (s.Playing && Phase == CoopPhase.Playing) Away(s);
                else RemoveSeat(s);
            }
        }

        void Reject(int peer, string reason)
        {
            if (!string.IsNullOrEmpty(reason)) Send(peer, Begin(Msg.Reject).Str(reason), true);
            transport?.Disconnect(peer);
        }

        // ---------- Sending ----------

        WireWriter Begin(Msg m) => writer.Reset().U8((int)m);

        void Send(int peer, WireWriter w, bool reliable) => transport?.Send(peer, w.Buffer, w.Length, reliable);

        void SendAll(WireWriter w, bool reliable = true)
        {
            if (transport == null || !IsHost) return;
            foreach (var p in peers) if (p.Value.Greeted) Send(p.Key, w, reliable);
        }

        void SendRosters()
        {
            foreach (var p in peers) if (p.Value.Greeted) SendRoster(p.Key);
        }

        void SendRoster(int peer)
        {
            var w = Begin(Msg.Roster).U8(Seats.Count);
            foreach (var s in Seats.All)
            {
                int flags = (s.Ready ? 1 : 0) | (s.Here ? 2 : 0) | (s.Playing ? 4 : 0) | (s.Captain ? 8 : 0) | (s.BotTookOver ? 16 : 0);
                // A PC hears which of its own devices each of its seats is for, and nobody else's.
                w.I32(s.Id).U8((int)s.Source).I32(s.Peer).Str(s.Name).U8(s.Color).I32(s.Character).U8(flags).Str(s.Peer == peer ? s.DeviceKey : "");
            }
            Send(peer, w, true);
        }

        WireWriter PhaseMessage(bool late = false)
        {
            var w = Begin(Msg.Phase).U8((int)Phase).Bool(late).Bool(Paused).U32(Seed).I32(GameNumber).Str(Result).U8(StartSeats.Length);
            foreach (int id in StartSeats) w.I32(id);
            return w;
        }

        static WireWriter WriteMove(WireWriter w, CoopCommand c) => w.I32(c.Seq).I32(c.Seat).Str(c.Kind).I32(c.A).I32(c.B);

        WireWriter VoteMessage()
        {
            var w = Begin(Msg.Vote).Bool(Vote != null);
            if (Vote == null) return w;
            w.Str(Vote.Title).F64(Vote.EndsAt).U8(Vote.Options.Count);
            foreach (string o in Vote.Options) w.Str(o);
            w.U8(Vote.Cast.Count);
            foreach (var c in Vote.Cast) w.I32(c.Key).U8(c.Value);
            return w;
        }

        internal void SendSpawn(CoopThing t, int only)
        {
            if (transport == null) return;
            WritePose(Begin(Msg.Spawn).I32(t.Id).Str(t.Kind).I32(t.Seat), t.Pose);
            if (only >= 0) Send(only, writer, true); else SendAll(writer);
        }

        internal void SendAsk(CoopThing t, string what, double value)
        {
            if (IsHost) t.RaiseAsked(what, value, 0);
            else Send(0, Begin(Msg.Ask).I32(t.Id).Str(what).F64(value), true);
        }

        internal void SendShout(CoopThing t, string what, double value)
        {
            if (!IsHost) { if (t.Mine) Send(0, Begin(Msg.Shout).I32(t.Id).Str(what).F64(value), true); else return; }
            else SendAll(Begin(Msg.Shout).I32(t.Id).Str(what).F64(value));
            t.RaiseHeard(what, value);
        }

        internal void SendDespawn(int id) => SendAll(Begin(Msg.Despawn).I32(id));
        internal void SendValue(int id, string key, Json v) => SendAll(Begin(Msg.Value).I32(id).Str(key).Str(v.ToString()));
        internal void SendTeleport(CoopThing t) => SendAll(WritePose(Begin(Msg.Teleport).I32(t.Id).F64(HostTime), t.Pose));

        static WireWriter WritePose(WireWriter w, in CoopPose p) => w.F32(p.X).F32(p.Y).F32(p.Z).F32(p.Qx).F32(p.Qy).F32(p.Qz).F32(p.Qw);

        static CoopPose ReadPose(WireReader r)
        {
            var p = new CoopPose { X = r.F32(), Y = r.F32(), Z = r.F32(), Qx = r.F32(), Qy = r.F32(), Qz = r.F32(), Qw = r.F32() };
            if (!p.IsFinite) throw new IOException("a pose that isn't a number");
            return p;
        }

        void SendSteady()
        {
            if (transport == null) return;
            if (!IsHost)
            {
                foreach (var s in Seats.All)
                {
                    if (!IsLocal(s)) continue;
                    var i = s.Input;
                    if (unsent.TryGetValue(s.Id, out var was)) { i.LookX += was.LookX; i.LookY += was.LookY; i.Pressed |= was.Pressed; }
                    unsent[s.Id] = i;
                }
                if (welcomed && now >= nextInput)
                {
                    nextInput = now + InputEvery;
                    foreach (var u in unsent) Send(0, Begin(Msg.Input).I32(u.Key).Input(u.Value), u.Value.Pressed != 0); // a press must not get lost
                    unsent.Clear();
                }
            }
            if (now >= nextPose && Joined)
            {
                nextPose = now + PoseEvery;
                if (IsHost) { foreach (var p in peers) if (p.Value.Greeted) SendPoses(p.Key); MarkSent(); }
                else { SendPoses(0); MarkSent(); }
            }
            if (now < nextPing) return;
            nextPing = now + PingEvery;
            if (!IsHost)
            {
                if (welcomed) Send(0, Begin(Msg.Ping).F64(now), false); // the host must hear hello first
                if (now - lastHeardHost > PeerTimeout) LostHost(welcomed ? "CONNECTION LOST" : "COULDN'T CONNECT");
                return;
            }
            foreach (int peer in new List<int>(peers.Keys))
                if (now - peers[peer].Heard > PeerTimeout) { transport.Disconnect(peer); PeerLeft(peer); }
        }

        /// <summary>Things that moved lately, plus everything once a second in case the last move got lost.</summary>
        static bool Due(CoopThing t, double at) => at - t.ChangedAt < 0.3 || at - t.SentAt > 1;

        void SendPoses(int to)
        {
            WireWriter w = null;
            foreach (var t in World.Things)
            {
                bool changed = !t.Pose.Near(t.SentPose) || !Same(t.Extras, t.SentExtras);
                if (changed) t.ChangedAt = now;
                if (!Due(t, now)) continue;
                if (IsHost ? OwnerPeer(t) == to : !t.Mine) continue;
                if (w == null) w = Begin(Msg.Poses);
                // The host passes on a client's pose with the time that client gave it.
                w.I32(t.Id).F64(t.Mine ? HostTime : t.PoseTime);
                WritePose(w, t.Pose).U8(t.Extras.Length);
                foreach (float e in t.Extras) w.F32(e);
                if (w.Length < MaxPoseBytes) continue;
                Send(to, w, false);
                w = null;
            }
            if (w != null) Send(to, w, false);
        }

        void MarkSent()
        {
            foreach (var t in World.Things)
            {
                if (!Due(t, now)) continue;
                t.SentPose = t.Pose;
                t.SentExtras = (float[])t.Extras.Clone();
                if (now - t.SentAt > 1) t.SentAt = now;
            }
        }

        static bool Same(float[] a, float[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) > 0.001f) return false;
            return true;
        }

        int OwnerPeer(CoopThing t)
        {
            var s = Seats.Find(t.Seat);
            return s != null ? s.Peer : 0;
        }

        // ---------- Waiting for each other ----------

        /// <summary>This PC has got somewhere (its scene is loaded, its cutscene is over).</summary>
        public void Arrive(string gate)
        {
            if (!IsHost) Send(0, Begin(Msg.Arrived).Str(gate), true);
        }

        /// <summary>Host: has every connected PC got there? Use a new name each time ("wave 3").</summary>
        public bool EveryoneArrived(string gate)
        {
            foreach (var p in peers.Values) if (p.Greeted && !p.Arrived.Contains(gate)) return false;
            return true;
        }

        // ---------- Receiving ----------

        void Receive()
        {
            var t = transport;
            while (t != null && transport == t && t.Poll(out var e))
            {
                if (e.Kind == TransportEventKind.Data)
                {
                    try { if (IsHost) FromClient(e.Peer, new WireReader(e.Data)); else FromHost(new WireReader(e.Data)); }
                    catch (IOException x)
                    {
                        CoopLog.Warn("Bad message from peer " + e.Peer + ": " + x.Message);
                        if (!IsHost) { LostHost("CONNECTION LOST"); return; }
                        transport.Disconnect(e.Peer);
                        PeerLeft(e.Peer);
                    }
                }
                else if (e.Kind == TransportEventKind.Connected)
                {
                    if (IsHost) peers[e.Peer] = new PeerState { Heard = now };
                    else Send(0, Begin(Msg.Hello).U32(Magic).U16(WireVersion).Str(Config.GameId).U16(Config.Protocol).Str(peerToken), true);
                }
                else if (IsHost) PeerLeft(e.Peer);
                else { LostHost(string.IsNullOrEmpty(e.Reason) ? "CONNECTION LOST" : e.Reason); return; }
            }
        }

        void FromClient(int peer, WireReader r)
        {
            if (!peers.TryGetValue(peer, out var p)) return;
            p.Heard = now;
            var m = (Msg)r.U8();
            if (m == Msg.Hello) { OnHello(peer, p, r); return; }
            if (!p.Greeted) throw new IOException("no hello");
            switch (m)
            {
                case Msg.SeatRequest:
                {
                    var source = (SeatSource)r.U8();
                    string key = r.Str(), name = r.Str();
                    if (source != SeatSource.Keyboard && source != SeatSource.Pad) break;
                    if (Admit(source, peer, p.Token + "/" + key, key, name) == null) Send(peer, Begin(Msg.Game).Str(FullMessage), true);
                    break;
                }
                case Msg.SeatEdit:
                {
                    var s = Theirs(peer, r.I32());
                    var field = (SeatField)r.U8();
                    int v = r.I32();
                    string text = r.Str();
                    if (s != null) Apply(s, field, v, text);
                    break;
                }
                case Msg.Input:
                {
                    var s = Theirs(peer, r.I32());
                    var input = r.Input();
                    s?.Controls.Feed(input);
                    break;
                }
                case Msg.Move:
                {
                    var s = Theirs(peer, r.I32());
                    var c = new CoopCommand(s != null ? s.Id : 0, r.Str(), r.I32(), r.I32());
                    if (s != null && Phase == CoopPhase.Playing && !Paused) Judge(s, c);
                    break;
                }
                case Msg.Resync:
                    if (now - p.LastResync < 5) break; // a build that can't agree shouldn't be sent the log for ever
                    p.LastResync = now;
                    SendGame(peer);
                    break;
                case Msg.Poses: ReadPoses(r, peer); break;
                case Msg.Game: Hear(r.Str(), peer, new WireReader(r.Rest())); break;
                case Msg.Emote:
                {
                    var s = Theirs(peer, r.I32());
                    int e = r.U8();
                    if (s != null) Emote(s, e);
                    break;
                }
                case Msg.Vote:
                {
                    var s = Theirs(peer, r.I32());
                    int v = r.I32();
                    if (s != null) CastVote(s, v);
                    break;
                }
                case Msg.Ask:
                {
                    var t = World.Find(r.I32());
                    t?.RaiseAsked(r.Str(), r.F64(), peer);
                    break;
                }
                case Msg.Shout:
                {
                    var t = World.Find(r.I32());
                    string what = r.Str();
                    double value = r.F64();
                    if (t == null || t.Id == 0 || OwnerPeer(t) != peer) break;
                    foreach (var o in peers) if (o.Value.Greeted && o.Key != peer) Send(o.Key, Begin(Msg.Shout).I32(t.Id).Str(what).F64(value), true);
                    t.RaiseHeard(what, value);
                    break;
                }
                case Msg.Arrived: if (p.Arrived.Count < 4096) p.Arrived.Add(r.Str()); break;
                case Msg.Ping: Send(peer, Begin(Msg.Pong).F64(r.F64()).F64(HostTime), false); break;
                default: throw new IOException("unknown message " + m);
            }
        }

        /// <summary>A PC only speaks for its own seats.</summary>
        Seat Theirs(int peer, int id)
        {
            var s = Seats.Find(id);
            return s != null && s.Peer == peer ? s : null;
        }

        void OnHello(int peer, PeerState p, WireReader r)
        {
            if (p.Greeted) return;
            if (r.U32() != Magic) throw new IOException("not this kit");
            int wire = r.U16();
            string game = r.Str();
            int protocol = r.U16();
            string token = r.Str();
            if (wire != WireVersion || protocol != Config.Protocol) { Reject(peer, "DIFFERENT VERSIONS OF THE GAME"); return; }
            if (game != Config.GameId) { Reject(peer, "THAT'S A DIFFERENT GAME"); return; }
            bool known = false;
            foreach (var s in Seats.All) known |= !s.Here && s.Token.StartsWith(token + "/", StringComparison.Ordinal);
            if (!known && IsFull && !HasBotToSpare()) { Reject(peer, "THE GAME IS FULL"); return; }
            if (!known && Phase == CoopPhase.Playing && !Config.DropIn) { Reject(peer, "THE GAME HAS STARTED"); return; }
            p.Greeted = true;
            p.Token = token.Length <= 64 ? token : "";
            Send(peer, Begin(Msg.Welcome).I32(peer).F64(HostTime), true);
            SendRoster(peer);
            if (Vote != null) Send(peer, VoteMessage(), true);
            SendGame(peer);
        }

        bool HasBotToSpare()
        {
            if (Phase == CoopPhase.Playing) return false;
            foreach (var s in Seats.All) if (s.Source == SeatSource.Bot) return true;
            return false;
        }

        /// <summary>The running game from the top, for someone who's new to it or has lost the thread.</summary>
        void SendGame(int peer)
        {
            Send(peer, PhaseMessage(true), true);
            foreach (var v in World.Game.Values) Send(peer, Begin(Msg.Value).I32(0).Str(v.Key).Str(v.Value.ToString()), true);
            foreach (var t in World.Things)
            {
                SendSpawn(t, peer);
                foreach (var v in t.Values) Send(peer, Begin(Msg.Value).I32(t.Id).Str(v.Key).Str(v.Value.ToString()), true);
            }
            if (Phase == CoopPhase.Lobby) return;
            foreach (var c in Commands.Log) Send(peer, WriteMove(Begin(Msg.Stamped).Bool(true), c), true);
        }

        const string FullMessage = "$full";

        void FromHost(WireReader r)
        {
            lastHeardHost = now;
            var m = (Msg)r.U8();
            switch (m)
            {
                case Msg.Welcome:
                    LocalPeer = r.I32();
                    clockOffset = r.F64() - now;
                    welcomed = true;
                    break;
                case Msg.Reject: LostHost(r.Str()); break;
                case Msg.Roster: OnRoster(r); break;
                case Msg.Phase: OnPhase(r); break;
                case Msg.Stamped:
                {
                    Commands.Replaying = r.Bool();
                    Commands.Arrive(new CoopCommand { Seq = r.I32(), Seat = r.I32(), Kind = r.Str(), A = r.I32(), B = r.I32() });
                    // Run now, not at the end of the tick: what follows may depend on it.
                    RunMoves();
                    Commands.Replaying = false;
                    break;
                }
                case Msg.Hash:
                    hashSeq = r.I32();
                    hashWant = r.U32();
                    CheckHash();
                    break;
                case Msg.Spawn:
                {
                    int id = r.I32();
                    string kind = r.Str();
                    int seat = r.I32();
                    World.RaiseSpawned(World.OnSpawn(id, kind, seat, ReadPose(r)));
                    break;
                }
                case Msg.Despawn: World.OnDespawn(r.I32()); break;
                case Msg.Value:
                {
                    int id = r.I32();
                    string key = r.Str();
                    if (Json.TryParse(r.Str(), out var v)) World.OnValue(id, key, v);
                    break;
                }
                case Msg.Teleport:
                {
                    int id = r.I32();
                    r.F64();
                    World.OnTeleport(id, ReadPose(r));
                    break;
                }
                case Msg.Poses: ReadPoses(r, 0); break;
                case Msg.Game:
                {
                    string name = r.Str();
                    if (name == FullMessage) Refused?.Invoke("THE GAME IS FULL");
                    else Hear(name, 0, new WireReader(r.Rest()));
                    break;
                }
                case Msg.Emote:
                {
                    var s = Seats.Find(r.I32());
                    int e = r.U8();
                    if (s != null) Emoted?.Invoke(s, e);
                    break;
                }
                case Msg.Shout:
                {
                    var t = World.Find(r.I32());
                    t?.RaiseHeard(r.Str(), r.F64());
                    break;
                }
                case Msg.Vote: OnVote(r); break;
                case Msg.Pong:
                {
                    double sent = r.F64(), host = r.F64(), trip = now - sent;
                    // The quickest trips say the most about the host's clock: the answer was stamped halfway through.
                    if (trip > bestTrip * 1.2 + 0.001) { bestTrip *= 1.02; break; }
                    bestTrip = Math.Min(bestTrip, trip);
                    clockOffset = host - (sent + now) / 2;
                    break;
                }
                default: throw new IOException("unknown message " + m);
            }
        }

        /// <summary>A client's seat request was turned down.</summary>
        public event Action<string> Refused;

        void OnRoster(WireReader r)
        {
            int n = r.U8();
            var list = new List<Seat>();
            for (int i = 0; i < n; i++)
            {
                int id = r.I32();
                var s = Seats.Find(id) ?? new Seat { Id = id }; // the same object, so what the game hung on it stays
                s.Source = (SeatSource)r.U8();
                s.Peer = r.I32();
                s.Name = SeatRoster.CleanName(r.Str(), "PLAYER");
                s.Color = r.U8();
                s.Character = r.I32();
                int flags = r.U8();
                s.Ready = (flags & 1) != 0;
                s.Here = (flags & 2) != 0;
                bool playing = (flags & 4) != 0;
                s.Captain = (flags & 8) != 0;
                s.BotTookOver = (flags & 16) != 0;
                s.DeviceKey = r.Str();
                bool joins = playing && !s.Playing && Phase == CoopPhase.Playing;
                s.Playing = playing;
                list.Add(s);
                if (joins) newcomers.Add(s);
            }
            var before = new List<Seat>(Seats.All);
            Seats.Mirror(list);
            World.ClaimAll();
            foreach (var s in before) if (s.Playing && !list.Contains(s) && Phase == CoopPhase.Playing) Out(s);
            foreach (var s in newcomers) PlayerIn?.Invoke(s);
            newcomers.Clear();
            SeatsChanged?.Invoke();
        }

        readonly List<Seat> newcomers = new List<Seat>();

        void OnPhase(WireReader r)
        {
            var phase = (CoopPhase)r.U8();
            bool late = r.Bool(), paused = r.Bool();
            uint seed = r.U32();
            int game = r.I32();
            string result = r.Str();
            var ids = new int[r.U8()];
            for (int i = 0; i < ids.Length; i++) ids[i] = r.I32();
            var was = Phase;
            bool sameGame = game == GameNumber && was != CoopPhase.Lobby;
            Phase = phase;
            Seed = seed;
            GameNumber = game;
            StartSeats = ids;
            Result = result;
            if (phase == CoopPhase.Lobby)
            {
                World.Clear();
                foreach (var s in Seats.All) s.View.Clear();
                if (was != CoopPhase.Lobby) LobbyOpened?.Invoke();
            }
            else if (late && sameGame)
            {
                // A resync: the world and the rules start over, but nobody has to come in again.
                World.Clear();
                hashSeq = -1;
                Commands.Replaying = true;
                Commands.Restart(seed);
                Commands.Replaying = false;
            }
            else if (!sameGame)
            {
                World.Clear();
                hashSeq = -1;
                Commands.Replaying = late;
                Begun();
                Commands.Replaying = false;
            }
            if (phase == CoopPhase.Ended && was != CoopPhase.Ended) GameEnded?.Invoke();
            SetPausedHere(paused);
        }

        /// <summary>Another PC's state is different: a rule that isn't the same everywhere. See docs/TURN_BASED.md.</summary>
        public event Action<int> DriftFound;
        double lastResync = double.NegativeInfinity;

        void CheckHash()
        {
            if (hashSeq < 0 || Commands.StateHash == null || Commands.LastSeq < hashSeq) return;
            bool drift = Commands.LastSeq == hashSeq && Commands.StateHash() != hashWant;
            int at = hashSeq;
            hashSeq = -1;
            if (!drift) return;
            CoopLog.Error("This PC's game differs from the host's after move " + at + ". Asking for the game again.");
            DriftFound?.Invoke(at);
            if (now - lastResync < 5) return;
            lastResync = now;
            Send(0, Begin(Msg.Resync), true);
        }

        void OnVote(WireReader r)
        {
            if (!r.Bool()) { Vote = null; return; }
            var v = new CoopVote { Title = r.Str(), EndsAt = r.F64() };
            for (int n = r.U8(); n > 0; n--) v.Options.Add(r.Str());
            for (int n = r.U8(); n > 0; n--) { int seat = r.I32(); v.Cast[seat] = r.U8(); }
            Vote = v;
        }

        void ReadPoses(WireReader r, int from)
        {
            while (r.Left > 0)
            {
                int id = r.I32();
                double at = r.F64();
                var pose = ReadPose(r);
                int count = r.U8();
                if (count > CoopThing.MaxExtras) throw new IOException("too many extras");
                var extras = new float[count];
                for (int i = 0; i < extras.Length; i++) extras[i] = r.F32();
                var t = id == 0 ? null : World.Find(id);
                if (t == null || t.Mine) continue;
                if (IsHost && (OwnerPeer(t) != from || at > HostTime + 1)) continue; // not theirs to move
                t.Follow(at, HostTime, pose, extras);
            }
        }
    }
}
