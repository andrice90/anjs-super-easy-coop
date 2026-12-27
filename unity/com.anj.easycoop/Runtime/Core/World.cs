using System;
using System.Collections.Generic;

namespace EasyCoop
{
    public struct CoopPose
    {
        public float X, Y, Z, Qx, Qy, Qz, Qw;

        public CoopPose(float x, float y, float z) { X = x; Y = y; Z = z; Qx = Qy = Qz = 0f; Qw = 1f; }

        public bool Near(in CoopPose o) =>
            Math.Abs(X - o.X) < 0.001f && Math.Abs(Y - o.Y) < 0.001f && Math.Abs(Z - o.Z) < 0.001f &&
            Math.Abs(Qx - o.Qx) < 0.002f && Math.Abs(Qy - o.Qy) < 0.002f && Math.Abs(Qz - o.Qz) < 0.002f && Math.Abs(Qw - o.Qw) < 0.002f;

        public bool IsFinite => Ok(X) && Ok(Y) && Ok(Z) && Ok(Qx) && Ok(Qy) && Ok(Qz) && Ok(Qw);
        static bool Ok(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        public static CoopPose Lerp(in CoopPose a, in CoopPose b, float t)
        {
            float sign = a.Qx * b.Qx + a.Qy * b.Qy + a.Qz * b.Qz + a.Qw * b.Qw < 0f ? -1f : 1f; // the short way round
            var p = new CoopPose
            {
                X = a.X + (b.X - a.X) * t, Y = a.Y + (b.Y - a.Y) * t, Z = a.Z + (b.Z - a.Z) * t,
                Qx = a.Qx + (b.Qx * sign - a.Qx) * t, Qy = a.Qy + (b.Qy * sign - a.Qy) * t,
                Qz = a.Qz + (b.Qz * sign - a.Qz) * t, Qw = a.Qw + (b.Qw * sign - a.Qw) * t,
            };
            float n = (float)Math.Sqrt(p.Qx * p.Qx + p.Qy * p.Qy + p.Qz * p.Qz + p.Qw * p.Qw);
            if (n < 1e-6f) { p.Qx = p.Qy = p.Qz = 0f; p.Qw = 1f; return p; }
            p.Qx /= n; p.Qy /= n; p.Qz /= n; p.Qw /= n;
            return p;
        }
    }

    /// <summary>
    /// One thing every PC can see: a player, an enemy, a door. The PC of its owner's seat moves it (the host, for seat 0) and
    /// everyone else follows. Its values are the host's alone.
    /// </summary>
    public sealed class CoopThing
    {
        public const int MaxExtras = 8;
        public int Id { get; internal set; }
        /// <summary>What it is: the name of the prefab each PC builds.</summary>
        public string Kind { get; internal set; }
        /// <summary>The seat that controls it, 0 for the host.</summary>
        public int Seat { get; internal set; }
        /// <summary>This PC moves it: write Pose. Otherwise read Smoothed.</summary>
        public bool Mine { get; internal set; }
        public bool Gone { get; internal set; }
        /// <summary>The latest pose. Write it (through Move) only when Mine.</summary>
        public CoopPose Pose { get; internal set; }
        /// <summary>Small numbers that travel with the pose: running speed, an animation state. Written with Move by whoever moves it.</summary>
        public float[] Extras = Array.Empty<float>();
        /// <summary>The engine object standing for it on this PC.</summary>
        public object Tag;

        /// <summary>Every value set so far.</summary>
        public IEnumerable<KeyValuePair<string, Json>> All => Values;
        internal readonly SortedDictionary<string, Json> Values = new SortedDictionary<string, Json>(StringComparer.Ordinal);
        /// <summary>A value changed (host and clients alike).</summary>
        public event Action<string, Json> Changed;

        public double Num(string key, double fallback = 0) => Values.TryGetValue(key, out var v) ? v.Num(fallback) : fallback;
        public string Str(string key, string fallback = "") => Values.TryGetValue(key, out var v) ? v.Str(fallback) : fallback;
        public bool Flag(string key) => Values.TryGetValue(key, out var v) && v.Bool();

        internal CoopSession Session;
        /// <summary>
        /// Ask the host to do something with this ("hit", 5) or ("open", 0), from any PC. On the host it arrives in Asked, with
        /// the PC it came from. Asking on the host arrives at once.
        /// </summary>
        public void Ask(string what, double value = 0) => Session.SendAsk(this, what, value);
        /// <summary>
        /// Tell every PC's copy of this that something happened ("jump", "boom"), for sounds and effects. Only whoever moves it
        /// or the host may. It arrives in Heard, here included.
        /// </summary>
        public void Shout(string what, double value = 0) => Session.SendShout(this, what, value);
        public event Action<string, double, int> Asked;
        public event Action<string, double> Heard;
        internal void RaiseAsked(string what, double value, int peer) => Asked?.Invoke(what, value, peer);
        internal void RaiseHeard(string what, double value) => Heard?.Invoke(what, value);

        internal void RaiseChanged(string key, Json v) => Changed?.Invoke(key, v);

        public void Move(in CoopPose pose, params float[] extras)
        {
            Pose = pose;
            if (extras == null || extras.Length == 0) return;
            if (extras.Length > MaxExtras) throw new ArgumentException("At most " + MaxExtras + " extras");
            Extras = extras;
        }

        // Sending
        internal CoopPose SentPose;
        internal float[] SentExtras = Array.Empty<float>();
        internal double SentAt = double.NegativeInfinity, ChangedAt = double.NegativeInfinity;
        internal double PoseTime;

        // Following: the last second or so of poses on the host's clock.
        struct Sample { public double At; public CoopPose Pose; }
        readonly List<Sample> samples = new List<Sample>();

        // How far behind the host's clock this thing is drawn. It follows how late the poses really arrive, so a direct link
        // stays snappy and one that's passed on by the host still has a pose on either side.
        const double LeastDelay = 0.1, MostDelay = 0.5, Spare = 0.07;
        double delay = LeastDelay;

        internal void Follow(double at, double heardAt, in CoopPose pose, float[] extras)
        {
            double wanted = Math.Max(LeastDelay, Math.Min(MostDelay, heardAt - at + Spare));
            delay += (wanted - delay) * (wanted > delay ? 0.2 : 0.02);
            if (samples.Count > 0 && at <= samples[samples.Count - 1].At) return; // late or doubled
            Pose = pose;
            Extras = extras;
            PoseTime = at;
            samples.Add(new Sample { At = at, Pose = pose });
            if (samples.Count > 40) samples.RemoveAt(0);
        }

        /// <summary>Jump there without sliding through the world (a respawn, a door).</summary>
        internal void Snap(in CoopPose pose) { samples.Clear(); Pose = pose; }

        /// <summary>
        /// Where to draw it now (pass CoopSession.HostTime): a little in the past, so there's nearly always a pose on either side
        /// to blend between.
        /// </summary>
        public CoopPose Smoothed(double hostTime)
        {
            double at = hostTime - delay;
            int n = samples.Count;
            if (n == 0 || Mine) return Pose;
            if (at >= samples[n - 1].At) return samples[n - 1].Pose;
            for (int i = n - 2; i >= 0; i--)
            {
                if (samples[i].At > at) continue;
                double span = samples[i + 1].At - samples[i].At;
                return CoopPose.Lerp(samples[i].Pose, samples[i + 1].Pose, span <= 0 ? 1f : (float)((at - samples[i].At) / span));
            }
            return samples[0].Pose;
        }
    }

    /// <summary>
    /// Everything shared in a real-time game. The host spawns, despawns and sets values; each PC moves its own players and the
    /// host moves the rest. Couch play uses the same calls with nothing sent, so a game wired to this is wired for all modes.
    /// </summary>
    public sealed class CoopWorld
    {
        readonly SortedDictionary<int, CoopThing> things = new SortedDictionary<int, CoopThing>();
        int nextId = 1;
        internal CoopSession Session { get => session; set { session = value; Game.Session = value; } }
        CoopSession session;

        public IEnumerable<CoopThing> Things => things.Values;
        public int Count => things.Count;
        public event Action<CoopThing> Spawned;
        public event Action<CoopThing> Despawned;

        /// <summary>The game's own shared numbers (score, wave, the party's health), with the same Set and Changed as any thing.</summary>
        public CoopThing Game { get; private set; } = NewGame();

        static CoopThing NewGame() => new CoopThing { Id = 0, Kind = "" };

        public CoopThing Find(int id) => id == 0 ? Game : things.TryGetValue(id, out var t) ? t : null;

        /// <summary>The first thing of this kind that a seat controls (its player).</summary>
        public CoopThing Of(int seat, string kind)
        {
            foreach (var t in things.Values) if (t.Seat == seat && t.Kind == kind) return t;
            return null;
        }

        /// <summary>Host only. Builds it on every PC, now and for anyone who joins later.</summary>
        public CoopThing Spawn(string kind, CoopPose at, int seat = 0)
        {
            NeedHost("Spawn");
            var t = new CoopThing { Id = nextId++, Kind = kind, Seat = seat, Pose = at, Session = Session };
            Claim(t);
            things[t.Id] = t;
            Session.SendSpawn(t, -1);
            Spawned?.Invoke(t);
            return t;
        }

        public void Despawn(CoopThing t)
        {
            NeedHost("Despawn");
            if (t == null || t.Gone || !things.ContainsKey(t.Id)) return;
            Session.SendDespawn(t.Id);
            Drop(t);
        }

        /// <summary>Host only. Sent once, reliably, and only if it's different.</summary>
        public void Set(CoopThing t, string key, Json v)
        {
            NeedHost("Set");
            if (t.Values.TryGetValue(key, out var was) && was.ToString() == v.ToString()) return;
            t.Values[key] = v;
            Session.SendValue(t.Id, key, v);
            t.RaiseChanged(key, v);
        }

        /// <summary>Host only: put a thing somewhere at once, whoever moves it.</summary>
        public void Teleport(CoopThing t, in CoopPose to)
        {
            NeedHost("Teleport");
            t.Snap(to);
            Session.SendTeleport(t);
            Teleported?.Invoke(t);
        }

        /// <summary>Runs on every PC: move the engine object straight there.</summary>
        public event Action<CoopThing> Teleported;

        internal void OnTeleport(int id, in CoopPose to)
        {
            var t = Find(id);
            if (t == null || id == 0) return;
            t.Snap(to);
            Teleported?.Invoke(t);
        }

        void NeedHost(string what)
        {
            if (!Session.IsHost) throw new InvalidOperationException("CoopWorld." + what + " is the host's job. Send the host a message instead (CoopSession.Tell).");
        }

        internal void Claim(CoopThing t)
        {
            var seat = Session.Seats.Find(t.Seat);
            int peer = seat != null ? seat.Peer : 0;
            t.Mine = peer == Session.LocalPeer;
        }

        /// <summary>Seats moved between PCs (a drop, a return): who moves what may have changed.</summary>
        internal void ClaimAll()
        {
            foreach (var t in things.Values) Claim(t);
        }

        internal CoopThing OnSpawn(int id, string kind, int seat, in CoopPose at)
        {
            if (things.TryGetValue(id, out var old)) Drop(old);
            var t = new CoopThing { Id = id, Kind = kind, Seat = seat, Pose = at, Session = Session };
            Claim(t);
            things[id] = t;
            return t;
        }

        internal void RaiseSpawned(CoopThing t) => Spawned?.Invoke(t);

        internal void OnDespawn(int id)
        {
            if (things.TryGetValue(id, out var t)) Drop(t);
        }

        internal void OnValue(int id, string key, Json v)
        {
            var t = Find(id);
            if (t == null) return;
            t.Values[key] = v;
            t.RaiseChanged(key, v);
        }

        void Drop(CoopThing t)
        {
            things.Remove(t.Id);
            t.Gone = true;
            Despawned?.Invoke(t);
        }

        internal void Clear()
        {
            foreach (var t in new List<CoopThing>(things.Values)) Drop(t);
            Game.Values.Clear();
        }
    }
}
