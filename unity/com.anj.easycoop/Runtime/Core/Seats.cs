using System;
using System.Collections.Generic;
using System.Text;

namespace EasyCoop
{
    /// <summary>Where a seat's controls come from. Gameplay never needs to look.</summary>
    public enum SeatSource : byte { Keyboard, Pad, Phone, Bot }

    /// <summary>
    /// One player. The Id stays the same for as long as they're in the session, through drops and reconnects, and is never
    /// reused. Key everything the game keeps per player by it: a connection or device id changes, this doesn't.
    /// </summary>
    public sealed class Seat
    {
        public int Id { get; internal set; }
        public SeatSource Source { get; internal set; }
        /// <summary>The PC this player sits at: 0 is the host's. Phones, pads and bots at the host are all 0.</summary>
        public int Peer { get; internal set; }
        /// <summary>The device's own secret, which gets it this seat back after a drop. Never sent to other PCs.</summary>
        internal string Token = "";
        /// <summary>Which device at its own PC ("keyboard", "pad:3"). Empty for phones, bots and other PCs' seats.</summary>
        public string DeviceKey { get; internal set; } = "";
        public string Name { get; internal set; } = "";
        /// <summary>Index into CoopConfig.PlayerColors.</summary>
        public int Color { get; internal set; }
        /// <summary>Index into the config's characters, -1 if none is picked (or the game has none).</summary>
        public int Character { get; internal set; } = -1;
        public bool Ready { get; internal set; }
        /// <summary>Connected now. A dropped player keeps the seat for a while.</summary>
        public bool Here { get; internal set; } = true;
        /// <summary>In the current game. Someone who joined after it started may be waiting for a safe moment.</summary>
        public bool Playing { get; internal set; }
        /// <summary>A bot is playing for someone who dropped out.</summary>
        public bool BotDriven => Source == SeatSource.Bot || BotTookOver;
        public bool BotTookOver { get; internal set; }
        public bool Captain { get; internal set; }
        public bool IsHuman => Source != SeatSource.Bot;
        internal double AwaySince = double.NegativeInfinity;

        /// <summary>This tick's controls: seat.Input.MoveX, seat.Input.WasPressed(CoopButton.A).</summary>
        public CoopInput Input => Controls.Now;
        public readonly SeatInput Controls = new SeatInput();
        /// <summary>What this player's own screen shows: choices, a message, their numbers.</summary>
        public readonly SeatView View = new SeatView();
        /// <summary>Anything the game wants to hang on a player.</summary>
        public object Tag;

        public string ColorHex => CoopConfig.PlayerColors[Color % CoopConfig.PlayerColors.Length];
        public override string ToString() => $"seat {Id} \"{Name}\" ({Source}, peer {Peer})";
    }

    /// <summary>One button the game offers a player. Pressing it submits the command it carries.</summary>
    public struct SeatChoice
    {
        public string Label, Kind;
        public int A, B;
        public bool Selected, Disabled;
        /// <summary>"", "go", "big" or "danger": how the phone draws it.</summary>
        public string Style;

        public SeatChoice(string label, string kind, int a = 0, int b = 0)
        {
            Label = label; Kind = kind; A = a; B = b;
            Selected = Disabled = false;
            Style = "";
        }
    }

    /// <summary>
    /// A player's private screen: drawn on their phone, or on the PC for a keyboard or pad. The rules fill it in after each
    /// change, on every PC in a turn-based game.
    /// </summary>
    public sealed class SeatView
    {
        public string Title = "", Text = "";
        public bool YourTurn;
        public readonly List<SeatChoice> Choices = new List<SeatChoice>();
        /// <summary>Label and value pairs along the top: HP 12, GOLD 40.</summary>
        public readonly List<KeyValuePair<string, string>> Stats = new List<KeyValuePair<string, string>>();

        public void Clear()
        {
            Title = Text = "";
            YourTurn = false;
            Choices.Clear();
            Stats.Clear();
        }

        public void Stat(string label, object value) =>
            Stats.Add(new KeyValuePair<string, string>(label, Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)));

        /// <summary>Is this move on offer right now? The host checks every move a player sends against it.</summary>
        public bool Offers(string kind, int a, int b)
        {
            foreach (var c in Choices)
                if (!c.Disabled && c.Kind == kind && c.A == a && c.B == b) return true;
            return false;
        }

        internal Json ToJson()
        {
            var choices = Json.Array();
            foreach (var c in Choices)
                choices.Add(Json.Object().Set("label", c.Label).Set("k", c.Kind).Set("a", c.A).Set("b", c.B)
                    .Set("on", c.Selected).Set("off", c.Disabled).Set("style", c.Style ?? ""));
            var stats = Json.Array();
            foreach (var s in Stats) stats.Add(Json.Array().Add(s.Key).Add(s.Value));
            return Json.Object().Set("title", Title).Set("text", Text).Set("yourTurn", YourTurn).Set("choices", choices).Set("stats", stats);
        }
    }

    /// <summary>Everyone in the session, in the order they sat down. Only the host adds and removes; other PCs mirror it.</summary>
    public sealed class SeatRoster
    {
        readonly List<Seat> all = new List<Seat>();
        int nextId = 1;
        public IReadOnlyList<Seat> All => all;
        public int Count => all.Count;

        public Seat Find(int id)
        {
            foreach (var s in all) if (s.Id == id) return s;
            return null;
        }

        internal Seat ByToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            foreach (var s in all) if (s.Token == token) return s;
            return null;
        }

        /// <summary>Players in the game, in turn order.</summary>
        public List<Seat> Playing()
        {
            var list = new List<Seat>();
            foreach (var s in all) if (s.Playing) list.Add(s);
            return list;
        }

        internal Seat Add(SeatSource source, int peer, string token, string name)
        {
            var seat = new Seat { Id = nextId++, Source = source, Peer = peer, Token = token ?? "", Name = name, Color = FreeColor() };
            all.Add(seat);
            return seat;
        }

        internal void Remove(Seat s) => all.Remove(s);
        internal void Clear() => all.Clear();
        internal void Mirror(List<Seat> seats) { all.Clear(); all.AddRange(seats); }

        int FreeColor()
        {
            for (int c = 0; c < CoopConfig.PlayerColors.Length; c++)
            {
                bool taken = false;
                foreach (var s in all) taken |= s.Color == c;
                if (!taken) return c;
            }
            return all.Count % CoopConfig.PlayerColors.Length;
        }

        public const int MaxNameLength = 14;

        /// <summary>A name safe to show and send: no control characters, trimmed, short, never empty.</summary>
        public static string CleanName(string raw, string fallback)
        {
            var b = new StringBuilder(MaxNameLength);
            foreach (char c in raw ?? "")
            {
                if (b.Length == MaxNameLength) break;
                if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '\'' || c == '.' || c == '!') b.Append(c);
            }
            string clean = b.ToString().Trim();
            return clean.Length > 0 ? clean : fallback;
        }
    }
}
