using System;
using System.Collections.Generic;
using System.IO;
using System.Net;

namespace EasyCoop.Couch
{
    /// <summary>
    /// Couch co-op with phones as controllers. Runs the LAN server, turns phones into seats, takes their commands, and keeps each
    /// one told what to show. A phone is not a network client of the game: it's an input device for a seat the host owns. The
    /// messages are in docs/PHONE_PROTOCOL.md.
    /// </summary>
    public sealed class CouchHost : IDisposable
    {
        const double StateEvery = 0.1, BuzzEvery = 0.1;
        const int MaxMessage = 4096;

        sealed class Phone
        {
            public string Token;
            public Seat Seat;
            public CouchConnection Connection;
            public string LastState;
            public double BuzzedAt = double.NegativeInfinity;
        }

        readonly CoopSession session;
        readonly CouchServer server;
        readonly CouchNameResponder names;
        readonly List<Phone> phones = new List<Phone>();
        /// <summary>Open pages that have said hello: connection id to token.</summary>
        readonly Dictionary<int, string> greeted = new Dictionary<int, string>();
        double nextState;

        /// <summary>The address by IP. It works on every network, so it's what the QR code holds.</summary>
        public string Url { get; }
        /// <summary>The easy address to type ("http://dice.local"), once it's ours. Some phones can't look it up.</summary>
        public string FriendlyUrl
        {
            get
            {
                string name = names?.Name;
                return name == null ? null : "http://" + name + (server.Port == 80 ? "" : ":" + server.Port);
            }
        }
        public int Port => server.Port;
        /// <summary>One line on every phone while there's nothing to press ("FOREST, FIGHT 2").</summary>
        public string Banner = "";

        CouchHost(CoopSession session, CouchServer server, IPAddress bind)
        {
            this.session = session;
            this.server = server;
            string address = bind != null && !bind.Equals(IPAddress.Any) ? bind.ToString() : CouchServer.LanAddress();
            Url = "http://" + address + (server.Port == 80 ? "" : ":" + server.Port);
            names = CouchNameResponder.TryStart(address, session.Config.PhoneHostName);
        }

        internal static CouchHost TryOpen(CoopSession session, string webRoot, IPAddress bind)
        {
            if (!File.Exists(Path.Combine(webRoot, "index.html"))) { CoopLog.Error("There's no phone page at " + webRoot); return null; }
            var server = new CouchServer(webRoot);
            if (!server.Start(bind)) { CoopLog.Error("The phone server found no free port"); return null; }
            var host = new CouchHost(session, server, bind);
            CoopLog.Info("Phones join at " + host.Url);
            return host;
        }

        public void Dispose()
        {
            // "again": back to the connecting page and keep dialling, so the next game picks them up.
            foreach (var p in phones) Say(p, Json.Object().Set("t", "closed").Set("again", true));
            server.Dispose();
            names?.Dispose();
        }

        internal void Tick(double now)
        {
            while (server.Events.TryDequeue(out var e))
            {
                if (e.Kind == CouchServer.EventKind.Closed) Closed(e.Connection);
                else if (e.Text.Length <= MaxMessage && Json.TryParse(e.Text, out var m)) { Heard(e.Connection, m, now); nextState = 0; }
            }
            for (int i = phones.Count - 1; i >= 0; i--)
                if (session.Seats.Find(phones[i].Seat.Id) != phones[i].Seat) Forget(phones[i]); // the session let the seat go
            if (now < nextState) return;
            nextState = now + StateEvery;
            foreach (var p in phones)
            {
                if (p.Connection == null) continue;
                string state = StateFor(p.Seat).ToString();
                if (state == p.LastState) continue;
                p.LastState = state;
                server.SendText(p.Connection, state);
            }
        }

        // ---------- From the phones ----------

        void Heard(CouchConnection c, Json m, double now)
        {
            string t = m.Get("t").Str();
            if (t == "hello") { Hello(c, m); return; }
            if (!greeted.TryGetValue(c.Id, out string token)) return;
            var phone = phones.Find(p => p.Connection == c);
            if (t == "join") { JoinIn(c, token, phone, m); return; }
            if (phone == null) return;
            var seat = phone.Seat;
            switch (t)
            {
                case "color": session.SetColor(seat, seat.Color + (m.Get("v").Int() < 0 ? -1 : 1)); break;
                case "character": session.SetCharacter(seat, m.Get("v").Int()); break;
                case "ready": session.SetReady(seat, m.Get("on").Bool()); break;
                case "do": session.Submit(seat, m.Get("k").Str(), m.Get("a").Int(), m.Get("b").Int()); break;
                case "vote": session.CastVote(seat, m.Get("v").Int()); break;
                case "emote": session.Emote(seat, m.Get("v").Int()); break;
                case "leave": session.Leave(seat); break;
                case "cap": if (seat.Captain) Captain(seat, m); break;
            }
        }

        void Hello(CouchConnection c, Json m)
        {
            // The token is this phone's key to its seat: one too short to be random is refused.
            string token = m.Get("token").Str();
            if (token.Length < 16 || token.Length > 64) return;
            greeted[c.Id] = token;
            var phone = phones.Find(p => p.Token == token);
            if (phone != null) Bind(phone, c);
            var config = session.Config;
            var characters = Json.Array();
            foreach (string n in config.Characters) characters.Add(n);
            var emotes = Json.Array();
            foreach (string n in config.Emotes) emotes.Add(n);
            var buttons = Json.Array();
            foreach (var b in config.PhoneButtons) buttons.Add(Json.Object().Set("id", (int)b.Id).Set("label", b.Label));
            server.SendText(c, Json.Object().Set("t", "hello").Set("known", phone != null).Set("title", config.Title)
                .Set("maxName", SeatRoster.MaxNameLength).Set("characters", characters).Set("emotes", emotes)
                .Set("layout", config.PhoneLayout).Set("buttons", buttons).ToString());
        }

        void JoinIn(CouchConnection c, string token, Phone phone, Json m)
        {
            string name = m.Get("name").Str();
            if (phone != null) { session.SetName(phone.Seat, name); return; }
            string no = session.Phase == CoopPhase.Playing && !session.Config.DropIn ? "THE GAME HAS STARTED. YOU CAN JOIN THE NEXT ONE." : null;
            var seat = no == null ? session.Admit(SeatSource.Phone, 0, "phone/" + token, "", name) : null;
            if (seat == null)
            {
                server.SendText(c, Json.Object().Set("t", "refused").Set("why", no ?? "THE GAME IS FULL").ToString());
                return;
            }
            phone = new Phone { Token = token, Seat = seat };
            phones.Add(phone);
            Bind(phone, c);
        }

        void Bind(Phone phone, CouchConnection c)
        {
            if (phone.Connection != null && phone.Connection != c) phone.Connection.Close(); // the same phone on a new socket
            phone.Connection = c;
            phone.LastState = null;
            c.Controls = phone.Seat.Controls;
            session.Back(phone.Seat);
        }

        /// <summary>The first phone in runs the game from the sofa. Every command is checked by the session.</summary>
        void Captain(Seat me, Json m)
        {
            switch (m.Get("cmd").Str())
            {
                case "start": session.StartGame(); break;
                case "addBot": session.AddBot(); break;
                case "removeBot": session.RemoveBot(); break;
                case "pause": session.SetPaused(true); break;
                case "resume": session.SetPaused(false); break;
                case "lobby": session.ReturnToLobby(); break;
                case "kick":
                    var s = session.Seats.Find(m.Get("v").Int());
                    if (s != null && s != me) session.Kick(s);
                    break;
            }
        }

        void Closed(CouchConnection c)
        {
            greeted.Remove(c.Id);
            var phone = phones.Find(p => p.Connection == c);
            if (phone == null) return;
            phone.Connection = null;
            session.Away(phone.Seat);
        }

        void Forget(Phone p)
        {
            phones.Remove(p);
            if (p.Connection == null) return;
            p.Connection.Controls = null;
            server.SendText(p.Connection, Json.Object().Set("t", "left").ToString());
        }

        internal void SayKicked(Seat s)
        {
            var phone = phones.Find(p => p.Seat == s);
            if (phone == null) return;
            Say(phone, Json.Object().Set("t", "kicked"));
            if (phone.Connection != null) phone.Connection.Controls = null;
            phones.Remove(phone);
        }

        void Say(Phone p, Json m)
        {
            if (p.Connection != null) server.SendText(p.Connection, m.ToString());
        }

        // ---------- To the phones ----------

        /// <summary>Shake one player's phone, or everyone's with null. Milliseconds on, off, on... (Android only: iPhones can't from a web page.)</summary>
        public void Buzz(Seat seat, params int[] pattern)
        {
            var p = Json.Array();
            foreach (int ms in pattern) p.Add(Math.Max(0, Math.Min(500, ms)));
            foreach (var phone in phones)
            {
                if (seat != null && phone.Seat != seat) continue;
                double now = server.ClockNow;
                if (now - phone.BuzzedAt < BuzzEvery) continue;
                phone.BuzzedAt = now;
                Say(phone, Json.Object().Set("t", "buzz").Set("p", p));
            }
        }

        Json StateFor(Seat me)
        {
            var roster = Json.Array();
            foreach (var s in session.Seats.All)
                roster.Add(Json.Object().Set("id", s.Id).Set("name", s.Name).Set("color", s.ColorHex).Set("character", s.Character)
                    .Set("here", s.Here).Set("ready", s.Ready).Set("captain", s.Captain).Set("bot", s.Source == SeatSource.Bot).Set("playing", s.Playing));
            var taken = Json.Array();
            for (int i = 0; i < session.Config.Characters.Count; i++) taken.Add(!session.CanPick(i, me));
            bool lobby = session.Phase != CoopPhase.Playing;
            bool hasBot = false;
            foreach (var s in session.Seats.All) hasBot |= s.Source == SeatSource.Bot;
            string blocker = session.StartBlocker;
            var state = Json.Object().Set("t", "state").Set("phase", session.Phase.ToString().ToLowerInvariant())
                .Set("you", me.Id).Set("name", me.Name).Set("color", me.ColorHex).Set("character", me.Character)
                .Set("ready", me.Ready).Set("captain", me.Captain).Set("playing", me.Playing).Set("paused", session.Paused)
                .Set("roster", roster).Set("taken", taken).Set("banner", Banner ?? "").Set("result", session.Result)
                .Set("canStart", lobby && blocker.Length == 0).Set("blocker", lobby ? blocker : "")
                .Set("canAddBot", !session.IsFull).Set("canRemoveBot", hasBot)
                .Set("view", me.View.ToJson());
            var v = session.Vote;
            if (v != null)
            {
                var options = Json.Array();
                for (int i = 0; i < v.Options.Count; i++) options.Add(Json.Object().Set("label", v.Options[i]).Set("votes", v.VotesFor(i)));
                state.Set("vote", Json.Object().Set("title", v.Title).Set("options", options).Set("mine", v.VoteOf(me.Id)));
            }
            return state;
        }
    }
}
