using System.Collections.Generic;
using DiceDragons.Core;
using UnityEngine;

namespace DiceDragons
{
    public enum CoopMode { Solo, Couch, Steam }

    /// <summary>Where a seat's taps come from (COOP_PLAN §7). The director never knows the difference.</summary>
    public enum SeatSource { Local, Phone, Remote, Bot }

    /// <summary>One player: a hero, a name, a look, and where their input comes from.</summary>
    public sealed class Seat
    {
        public int id;
        public SeatSource source;
        public string name = "";
        /// <summary>Content hero index (0 knight, 1 mage, 2 archer), -1 not picked yet. Seats may share a hero.</summary>
        public int hero = -1;
        /// <summary>This seat's place in the band (its own ActorView, dragon and meter), set when the run's band is built.</summary>
        public int slot = -1;
        /// <summary>The hero's colour scheme.</summary>
        public int look;
        public bool ready;
        /// <summary>
        /// Phone or Steam peer connected now. A dropped one keeps its seat and the fight waits for it a while
        /// (CoopSession.AwayGrace) before a bot plays its turns.
        /// </summary>
        public bool here
        {
            get { return isHere; }
            set
            {
                if (isHere && !value) awaySince = Time.unscaledTime;
                isHere = value;
            }
        }
        bool isHere = true;
        /// <summary>When the seat last dropped (unscaled time).</summary>
        public float awaySince = -10f;
        /// <summary>
        /// Drop out (Andrew, Nov 14): the player left the run (LEAVE GAME, a removed bot, a Steam peer that quit). The
        /// fight skips their turns and their hero ascends out; the seat is gone from the next fight on.
        /// </summary>
        public bool gone;
        /// <summary>Steam: the peer's NGO client id (0 = the host).</summary>
        public ulong netId;
    }

    /// <summary>
    /// The co-op run (COOP_PLAN §7, §8 step 3): the mode, the seats and the command inbox. Static hand-off state, so
    /// it survives the scene reload between runs (phones stay connected). Solo leaves it at CoopMode.Solo and nothing
    /// here is touched.
    ///
    /// Every seat's taps go into Submit; the fight's host (CoopFight) takes them in order. On a Steam client the
    /// local taps go to the host instead, and the host's stamped stream comes back through ReceiveStamped.
    /// </summary>
    public static class CoopSession
    {
        /// <summary>
        /// The most seats any lobby has (Andrew, Nov 14: couch parties past three, heroes repeat). Arrays sized per
        /// seat use this; how many may join now is SeatCap.
        /// </summary>
        public const int MaxSeats = 8;
        /// <summary>Steam lobbies stay at one seat per hero for now (big parties are couch only).</summary>
        public const int MaxOnlineSeats = 3;

        /// <summary>How many seats this mode's lobby takes.</summary>
        public static int SeatCap { get { return Mode == CoopMode.Steam ? MaxOnlineSeats : MaxSeats; } }

        /// <summary>Two seats may play the same hero (couch). Online keeps one seat per hero.</summary>
        public static bool RepeatHeroes { get { return Mode != CoopMode.Steam; } }

        /// <summary>How many heroes there are to pick from.</summary>
        public static int HeroCount
        {
            get
            {
                GameContent content = GameContent.Instance;
                return content != null ? content.heroes.Count : 3;
            }
        }

        public static CoopMode Mode = CoopMode.Solo;
        /// <summary>The main menu's pick (SOLO / COUCH CO-OP / STEAM CO-OP), taken by GameFlow after the menu.</summary>
        public static CoopMode? MenuChoice;
        public static readonly List<Seat> Seats = new List<Seat>();
        static int nextSeatId = 1;

        /// <summary>True in a co-op run with at least one seated hero.</summary>
        public static bool Active { get { return Mode != CoopMode.Solo && SeatedCount > 0; } }

        /// <summary>
        /// A co-op run is under way: its cards and holds go by on their timers, as solo's do, with no TAP TO CONTINUE
        /// on the phones (Andrew, Nov 13). The TV's own click still skips ahead.
        /// </summary>
        public static bool InRun { get { return Active && CoopPause.RunActive; } }

        /// <summary>This PC runs the rules for everyone (couch, or the Steam lobby's host).</summary>
        public static bool IsHost { get { return Net == null || Net.IsHost; } }

        /// <summary>The Steam link while online, else null (couch and solo are host-only).</summary>
        public static ICoopNet Net;

        /// <summary>An online client: it follows the host's run (its clicks come by themselves, its picks from the host).</summary>
        public static bool IsClient { get { return Net != null && !Net.IsHost; } }

        /// <summary>Online: the run's seed from the host, so every PC rolls the same dice (COOP_PLAN §6). 0 = pick one.</summary>
        public static int RunSeed;

        /// <summary>Counts the co-op fights of the run, for the ready barrier before each one.</summary>
        public static int FightNumber;

        /// <summary>Client: the host's beat of this name if it has come (its argument), else -1. Other beats are dropped.</summary>
        public static int PollBeat(string name)
        {
            string beat;
            int arg;
            if (Net == null || !Net.TakeBeat(out beat, out arg)) return -1;
            if (beat == name) return arg;
            Debug.LogWarning("CoopSession: expected beat " + name + ", got " + beat + " (skipped)");
            return -1;
        }

        /// <summary>Client: waits for the host's next beat of this name and hands over its argument.</summary>
        public static System.Collections.IEnumerator WaitBeat(string name, System.Action<int> got, float timeout = 60f)
        {
            float waited = 0f;
            while (Net != null && waited < timeout)
            {
                string beat;
                int arg;
                while (Net.TakeBeat(out beat, out arg))
                {
                    if (beat == name)
                    {
                        got(arg);
                        yield break;
                    }
                    Debug.LogWarning("CoopSession: expected beat " + name + ", got " + beat + " (skipped)");
                }
                waited += Time.unscaledDeltaTime;
                yield return null;
            }
            Debug.LogWarning("CoopSession: no " + name + " beat from the host");
            got(-1);
        }

        public static int SeatedCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < Seats.Count; i++)
                    if (Seats[i].hero >= 0) n++;
                return n;
            }
        }

        public static Seat AddSeat(SeatSource source, string name)
        {
            var seat = new Seat { id = nextSeatId++, source = source, name = name ?? "" };
            Seats.Add(seat);
            return seat;
        }

        public static void RemoveSeat(Seat seat)
        {
            Seats.Remove(seat);
        }

        /// <summary>A seat picked a hero or a look: the TV dresses that seat's hero in the band (once the band is built).</summary>
        public static event System.Action<Seat> LookChanged;

        public static void RaiseLook(Seat seat)
        {
            if (seat != null && seat.hero >= 0 && LookChanged != null) LookChanged(seat);
        }

        public static Seat Find(int id)
        {
            for (int i = 0; i < Seats.Count; i++)
                if (Seats[i].id == id) return Seats[i];
            return null;
        }

        public static Seat SeatOfHero(int hero)
        {
            for (int i = 0; i < Seats.Count; i++)
                if (Seats[i].hero == hero) return Seats[i];
            return null;
        }

        public static bool HeroTaken(int hero, Seat except = null)
        {
            Seat s = SeatOfHero(hero);
            return s != null && s != except;
        }

        /// <summary>A seat may take this hero: it exists, and it is free unless heroes may repeat.</summary>
        public static bool CanPick(int hero, Seat seat)
        {
            return hero >= 0 && hero < HeroCount && (RepeatHeroes || !HeroTaken(hero, seat));
        }

        /// <summary>
        /// The hero a new seat gets: a free one if there is one, else (heroes repeating) the one played least, the
        /// first of them on a tie. -1 when none can be had.
        /// </summary>
        public static int NextHero(Seat except = null)
        {
            int best = -1, bestCount = int.MaxValue;
            for (int h = 0; h < HeroCount; h++)
            {
                int n = 0;
                for (int i = 0; i < Seats.Count; i++)
                    if (Seats[i] != except && Seats[i].hero == h) n++;
                if (n > 0 && !RepeatHeroes) continue;
                if (n < bestCount)
                {
                    best = h;
                    bestCount = n;
                }
            }
            return best;
        }

        /// <summary>Back to solo: seats cleared (the couch server is ended by its owner).</summary>
        /// <summary>FRIENDSHIP (the hidden emote ultimate) has fired this run: it only ever happens once a run.</summary>
        public static bool FriendshipUsed;

        public static void Reset()
        {
            Mode = CoopMode.Solo;
            Seats.Clear();
            if (Net != null) Net.Shutdown();
            Net = null;
            RunSeed = 0;
            FightNumber = 0;
            NextTurnSeat = 0;
            FriendshipUsed = false;
            inbox.Clear();
            stamped.Clear();
            askedAt = -10f;
            taps = 0;
        }

        /// <summary>
        /// The seated players in band order, which is the fight's party order and the turn order: by hero (knights
        /// first, as the band stands), then in the order they sat down.
        /// </summary>
        public static List<Seat> Party()
        {
            var list = new List<Seat>();
            for (int h = 0; h < HeroCount; h++)
                for (int i = 0; i < Seats.Count; i++)
                    if (Seats[i].hero == h && !Seats[i].gone) list.Add(Seats[i]);
            return list;
        }

        /// <summary>Seconds a dropped player's turn waits for them before a bot plays it (playtest, Nov 14: it rolled for him).</summary>
        public const float AwayGrace = 25f;

        /// <summary>The seat whose turn opens the next fight (turns rotate across fights, Andrew, Nov 14); 0 = the first.</summary>
        public static int NextTurnSeat;

        /// <summary>
        /// Drop in: a player who picked a hero and readied up during a run, waiting for a place in the band (the next
        /// turn break in a fight, or the next fight).
        /// </summary>
        public static bool WantsIn(Seat s)
        {
            return s != null && !s.gone && s.hero >= 0 && s.ready && s.slot < 0;
        }

        /// <summary>
        /// Drop out: the seat leaves the run. In the lobby it is simply removed; in a run it is marked gone so the fight
        /// can play the hero out (the director removes it afterwards).
        /// </summary>
        public static void Leave(Seat s)
        {
            if (s == null) return;
            if (!CoopPause.RunActive || s.slot < 0)
            {
                RemoveSeat(s);
                return;
            }
            s.gone = true;
            s.ready = false;
        }

        /// <summary>A player's colour, from their hero's card colour (set by the director at the run start).</summary>
        public static readonly Color[] HeroColors = { new Color(1f, 0.8f, 0.22f), new Color(0.47f, 0.78f, 1f), new Color(0.55f, 0.93f, 0.42f) };

        // ---- The command inbox ----

        /// <summary>A tap from a seat: its hero is filled in from the seat when the fight takes it.</summary>
        public struct Tap
        {
            public int seat;
            public CoopCommand command;
        }

        static readonly Queue<Tap> inbox = new Queue<Tap>();
        static readonly Queue<CoopCommand> stamped = new Queue<CoopCommand>();

        /// <summary>Any seat's tap (a phone, the local mouse, a bot, a Steam peer at the host). Hero is set by the fight.</summary>
        public static void Submit(int seat, CoopCommandKind kind, int arg = 0)
        {
            inbox.Enqueue(new Tap { seat = seat, command = new CoopCommand(kind, -1, arg) });
        }

        public static bool TakeTap(out Tap tap)
        {
            if (inbox.Count > 0)
            {
                tap = inbox.Dequeue();
                return true;
            }
            tap = default(Tap);
            return false;
        }

        /// <summary>Steam client: a command the host stamped, to apply in seq order.</summary>
        public static void ReceiveStamped(CoopCommand cmd) { stamped.Enqueue(cmd); }

        public static bool TakeStamped(out CoopCommand cmd)
        {
            if (stamped.Count > 0)
            {
                cmd = stamped.Dequeue();
                return true;
            }
            cmd = default(CoopCommand);
            return false;
        }

        public static void ClearInbox()
        {
            inbox.Clear();
            stamped.Clear();
        }

        // ---- "Click to continue" from a phone ----

        /// <summary>The TV is waiting for a click (title, cards, the end screen): phones show TAP TO CONTINUE.</summary>
        public static bool WaitingForTap { get { return Time.unscaledTime - askedAt < 0.3f; } }
        static float askedAt = -10f;
        static int taps;

        /// <summary>The TV is polling for a click this frame (GameFlow.Clicked).</summary>
        public static void AskTap() { askedAt = Time.unscaledTime; }

        public static void PhoneTap() { if (WaitingForTap) taps++; }

        /// <summary>For screens with their own input loop: shows TAP TO CONTINUE on the phones and takes one tap.</summary>
        public static bool PhoneClick()
        {
            if (Mode != CoopMode.Couch) return false;
            AskTap();
            return ConsumeTap();
        }

        /// <summary>One phone tap, if one came in (GameFlow.Clicked reads this).</summary>
        public static bool ConsumeTap()
        {
            if (taps <= 0) return false;
            taps--;
            return true;
        }

        /// <summary>One line for the phones' waiting screen ("FOREST: FIGHT 2").</summary>
        public static string Banner = "";
        /// <summary>"lobby", "run", "fight" or "ended" for the phones.</summary>
        public static string Phase = "lobby";
        public static string Result = "";
    }

    /// <summary>
    /// The online link (Steam lobbies over NGO, or LAN for testing). Lives in the Steam code behind DD_STEAM; the
    /// rest of the game only talks to this.
    /// </summary>
    public interface ICoopNet
    {
        bool IsHost { get; }
        bool Connected { get; }
        /// <summary>Client: send a local seat's tap to the host.</summary>
        void SendTap(int seat, CoopCommand command);
        /// <summary>Host: send a stamped command to every client.</summary>
        void Broadcast(CoopCommand command);
        /// <summary>Host: a run beat everyone follows (start of run, a click, a pick), with an int argument.</summary>
        void SendBeat(string beat, int arg);
        /// <summary>Client: beats from the host, in order.</summary>
        bool TakeBeat(out string beat, out int arg);
        /// <summary>A state hash for the desync check (host to clients every few commands).</summary>
        void SendHash(int seq, uint hash);
        /// <summary>Client: this PC's seat voted (difficulty, shop); the host counts it.</summary>
        void SendVote(int seat, int option);
        /// <summary>Client: this PC's seat emoted (to the host). Host: an emote every client shows (relayed to all).</summary>
        void SendEmote(int seat, int kind);
        /// <summary>Client: this PC has reached fight n and is waiting for the host's "go".</summary>
        void SendReady(int fight);
        /// <summary>Host: every connected client has reached fight n.</summary>
        bool AllReady(int fight);
        void Shutdown();
    }
}
