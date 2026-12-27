using System;
using System.Collections;
using System.Collections.Generic;
using DiceDragons.Core;
using Unity.Collections;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;
using UnityEngine.InputSystem;

namespace DiceDragons.Steam
{
    /// <summary>
    /// Internet co-op (COOP_PLAN §6): Slap Soccer's stack used lightly. NGO and a transport carry the connection
    /// (FacepunchTransport over Steam Networking Sockets for a Steam lobby; Unity Transport for LAN testing with
    /// -lanhost / -lanjoin), and the game sends host-ordered commands as NGO named messages, with no
    /// NetworkObjects at all. Every PC runs the same Combat with the same seed and applies the same stream.
    ///
    /// Messages: dd.join (client name), dd.pick (hero, look, ready), dd.seats (the host's seat list), dd.tap (a
    /// client's tap to the host), dd.cmd (a stamped command to everyone), dd.beat (a run beat: start, difficulty,
    /// shop, go), dd.ready (a client reached a fight), dd.hash (desync check).
    ///
    /// Compiled only with DD_STEAM on the Windows build; registers itself with CoopNetFactory.
    /// </summary>
    public sealed class SteamCoop : MonoBehaviour, ICoopNet
    {
        const ushort LanPort = 7787;
        static SteamCoop instance;

        NetworkManager nm;
        UnityTransport lan;
        FacepunchTransport steam;
        SteamSession session;
        readonly Queue<KeyValuePair<string, int>> beats = new Queue<KeyValuePair<string, int>>();
        readonly Dictionary<ulong, int> readyAt = new Dictionary<ulong, int>();
        int pendingHashSeq = -1;
        uint pendingHash;
        public string Status = "";

        public bool IsHost { get { return nm != null && nm.IsServer; } }
        public bool Connected { get { return nm != null && (nm.IsServer || nm.IsConnectedClient); } }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        static void Register()
        {
            CoopNetFactory.Create = done => Lobby(done);
        }

        static SteamCoop Ensure()
        {
            if (instance != null) return instance;
            var go = new GameObject("CoopNet");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<SteamCoop>();
            instance.Build(go);
            return instance;
        }

        void Build(GameObject go)
        {
            // Steam first (the transport needs a valid client); it may be unavailable, and LAN still works.
            session = go.AddComponent<SteamSession>();
            nm = go.AddComponent<NetworkManager>();
            nm.NetworkConfig = new NetworkConfig { ConnectionApproval = false, EnableSceneManagement = false };
            lan = go.AddComponent<UnityTransport>();
            steam = go.AddComponent<FacepunchTransport>();
            nm.NetworkConfig.NetworkTransport = lan;
            nm.OnClientConnectedCallback += OnConnected;
            nm.OnClientDisconnectCallback += OnDisconnected;
        }

        void RegisterHandlers()
        {
            CustomMessagingManager m = nm.CustomMessagingManager;
            m.RegisterNamedMessageHandler("dd.join", OnJoin);
            m.RegisterNamedMessageHandler("dd.pick", OnPick);
            m.RegisterNamedMessageHandler("dd.seats", OnSeats);
            m.RegisterNamedMessageHandler("dd.tap", OnTap);
            m.RegisterNamedMessageHandler("dd.cmd", OnCmd);
            m.RegisterNamedMessageHandler("dd.beat", OnBeat);
            m.RegisterNamedMessageHandler("dd.ready", OnReady);
            m.RegisterNamedMessageHandler("dd.hash", OnHash);
            m.RegisterNamedMessageHandler("dd.vote", OnVote);
            m.RegisterNamedMessageHandler("dd.emote", OnEmote);
        }

        // ---------------------------------------------------------------------------------------------
        // Starting and stopping
        // ---------------------------------------------------------------------------------------------

        bool HostLan()
        {
            lan.SetConnectionData("0.0.0.0", LanPort, "0.0.0.0");
            nm.NetworkConfig.NetworkTransport = lan;
            if (!nm.StartHost()) { Status = "COULD NOT HOST (PORT " + LanPort + " IN USE?)"; return false; }
            AfterStart();
            Status = "HOSTING ON THE LAN, PORT " + LanPort;
            return true;
        }

        bool JoinLan(string address)
        {
            lan.SetConnectionData(string.IsNullOrEmpty(address) ? "127.0.0.1" : address, LanPort);
            nm.NetworkConfig.NetworkTransport = lan;
            if (!nm.StartClient()) { Status = "COULD NOT CONNECT"; return false; }
            AfterStart();
            Status = "CONNECTING TO " + address;
            return true;
        }

        async void HostSteam()
        {
            if (session == null || !session.EnsureInitialized()) { Status = "STEAM IS NOT RUNNING"; return; }
            nm.NetworkConfig.NetworkTransport = steam;
            if (!nm.StartHost()) { Status = "COULD NOT HOST"; return; }
            AfterStart();
            Status = "OPENING A STEAM LOBBY...";
            bool ok = await session.CreateHostLobbyAsync();
            Status = ok ? "STEAM LOBBY OPEN: I INVITES FRIENDS" : "STEAM WOULD NOT OPEN A LOBBY";
        }

        async void JoinFriend()
        {
            if (session == null || !session.EnsureInitialized()) { Status = "STEAM IS NOT RUNNING"; return; }
            SteamSession.FriendLobby? target = null;
            session.PollFriendLobbies();
            foreach (SteamSession.FriendLobby f in session.FriendLobbies) { target = f; break; }
            Steamworks.SteamId lobbyId;
            if (session.PendingJoinLobbyId.HasValue) lobbyId = session.PendingJoinLobbyId.Value;
            else if (target.HasValue) lobbyId = target.Value.Id;
            else { Status = "NO FRIEND'S LOBBY FOUND YET (F AGAIN)"; return; }
            session.PendingJoinLobbyId = null;
            Status = "JOINING...";
            bool joined = await session.JoinLobbyAsync(lobbyId);
            if (!joined) { Status = "THAT LOBBY IS GONE OR FULL"; return; }
            Steamworks.SteamId? host = session.GetHostSteamId();
            if (!host.HasValue) { Status = "THAT LOBBY HAS NO HOST"; return; }
            steam.TargetSteamId = host.Value;
            nm.NetworkConfig.NetworkTransport = steam;
            if (!nm.StartClient()) { Status = "COULD NOT CONNECT"; return; }
            AfterStart();
            Status = "CONNECTING TO THE HOST...";
        }

        void AfterStart()
        {
            RegisterHandlers();
            beats.Clear();
            readyAt.Clear();
            CoopSession.Net = this;
            if (nm.IsServer)
            {
                // The host's own seat: this PC's mouse and keyboard.
                Seat me = CoopSession.AddSeat(SeatSource.Local, session != null && session.IsAvailable ? Clean(session.LocalPersonaName) : "HOST");
                me.netId = NetworkManager.ServerClientId;
                me.hero = 0;
                me.ready = true;
                CoopSession.RaiseLook(me);
            }
        }

        public void Shutdown()
        {
            if (nm != null && nm.IsListening) nm.Shutdown();
            if (session != null) session.LeaveLobby();
            if (CoopSession.Net == (ICoopNet)this) CoopSession.Net = null;
        }

        void OnConnected(ulong id)
        {
            if (!nm.IsServer && id == nm.LocalClientId)
            {
                Status = "CONNECTED";
                using (var w = new FastBufferWriter(128, Allocator.Temp))
                {
                    w.WriteValueSafe(session != null && session.IsAvailable ? Clean(session.LocalPersonaName) : "GUEST");
                    nm.CustomMessagingManager.SendNamedMessage("dd.join", NetworkManager.ServerClientId, w, NetworkDelivery.ReliableSequenced);
                }
            }
        }

        void OnDisconnected(ulong id)
        {
            if (nm.IsServer)
            {
                // A dropped player keeps the seat; the bot plays it until they are back (COOP_PLAN §6).
                foreach (Seat s in CoopSession.Seats)
                    if (s.source == SeatSource.Remote && s.netId == id) s.here = false;
                BroadcastSeats();
            }
            else if (id == nm.LocalClientId || id == NetworkManager.ServerClientId)
            {
                Status = "DISCONNECTED FROM THE HOST";
            }
        }

        // ---------------------------------------------------------------------------------------------
        // Messages
        // ---------------------------------------------------------------------------------------------

        void OnJoin(ulong sender, FastBufferReader r)
        {
            if (!nm.IsServer) return;
            r.ReadValueSafe(out string name);
            Seat seat = null;
            foreach (Seat s in CoopSession.Seats)
                if (s.source == SeatSource.Remote && s.netId == sender) seat = s;
            if (seat == null)
            {
                if (CoopSession.Seats.Count >= CoopSession.SeatCap) return;
                seat = CoopSession.AddSeat(SeatSource.Remote, Clean(name));
                seat.netId = sender;
            }
            seat.here = true;
            BroadcastSeats();
        }

        void OnPick(ulong sender, FastBufferReader r)
        {
            if (!nm.IsServer) return;
            r.ReadValueSafe(out int hero);
            r.ReadValueSafe(out int look);
            r.ReadValueSafe(out bool ready);
            foreach (Seat s in CoopSession.Seats)
            {
                if (s.source != SeatSource.Remote || s.netId != sender) continue;
                if (CoopSession.CanPick(hero, s)) s.hero = hero;
                s.look = Mathf.Clamp(look, 0, 3);
                s.ready = ready && s.hero >= 0;
                CoopSession.RaiseLook(s);
            }
            BroadcastSeats();
        }

        public void BroadcastSeats()
        {
            if (nm == null || !nm.IsServer) return;
            using (var w = new FastBufferWriter(1024, Allocator.Temp))
            {
                w.WriteValueSafe(CoopSession.Seats.Count);
                foreach (Seat s in CoopSession.Seats)
                {
                    w.WriteValueSafe(s.id);
                    w.WriteValueSafe(s.netId);
                    w.WriteValueSafe(s.name ?? "");
                    w.WriteValueSafe(s.hero);
                    w.WriteValueSafe(s.look);
                    w.WriteValueSafe(s.ready);
                    w.WriteValueSafe(s.here);
                    w.WriteValueSafe((int)s.source);
                }
                SendToClients("dd.seats", w);
            }
        }

        void OnSeats(ulong sender, FastBufferReader r)
        {
            if (nm.IsServer) return;
            r.ReadValueSafe(out int n);
            var old = new List<Seat>(CoopSession.Seats);
            CoopSession.Seats.Clear();
            for (int i = 0; i < n; i++)
            {
                r.ReadValueSafe(out int id);
                r.ReadValueSafe(out ulong netId);
                r.ReadValueSafe(out string name);
                r.ReadValueSafe(out int hero);
                r.ReadValueSafe(out int look);
                r.ReadValueSafe(out bool ready);
                r.ReadValueSafe(out bool here);
                r.ReadValueSafe(out int source);
                // Ours is the one with our client id; the host's bots stay bots (the host plays them).
                SeatSource src = netId == nm.LocalClientId && (SeatSource)source == SeatSource.Remote ? SeatSource.Local
                    : (SeatSource)source == SeatSource.Bot ? SeatSource.Bot : SeatSource.Remote;
                var seat = new Seat { id = id, netId = netId, name = name, hero = hero, look = look, ready = ready, here = here, source = src };
                CoopSession.Seats.Add(seat);
                Seat before = old.Find(o => o.id == id);
                if (before == null || before.hero != hero || before.look != look) CoopSession.RaiseLook(seat);
            }
        }

        public void SendPick(int hero, int look, bool ready)
        {
            if (nm == null || nm.IsServer) return;
            using (var w = new FastBufferWriter(32, Allocator.Temp))
            {
                w.WriteValueSafe(hero);
                w.WriteValueSafe(look);
                w.WriteValueSafe(ready);
                nm.CustomMessagingManager.SendNamedMessage("dd.pick", NetworkManager.ServerClientId, w, NetworkDelivery.ReliableSequenced);
            }
        }

        public void SendTap(int seat, CoopCommand command)
        {
            using (var w = new FastBufferWriter(32, Allocator.Temp))
            {
                w.WriteValueSafe(seat);
                w.WriteValueSafe((byte)command.kind);
                w.WriteValueSafe(command.arg);
                nm.CustomMessagingManager.SendNamedMessage("dd.tap", NetworkManager.ServerClientId, w, NetworkDelivery.ReliableSequenced);
            }
        }

        void OnTap(ulong sender, FastBufferReader r)
        {
            if (!nm.IsServer) return;
            r.ReadValueSafe(out int seat);
            r.ReadValueSafe(out byte kind);
            r.ReadValueSafe(out int arg);
            Seat s = CoopSession.Find(seat);
            // A client can only tap for its own seat.
            if (s == null || s.source != SeatSource.Remote || s.netId != sender) return;
            CoopSession.Submit(seat, (CoopCommandKind)kind, arg);
        }

        public void Broadcast(CoopCommand c)
        {
            using (var w = new FastBufferWriter(32, Allocator.Temp))
            {
                w.WriteValueSafe(c.seq);
                w.WriteValueSafe((byte)c.kind);
                w.WriteValueSafe(c.hero);
                w.WriteValueSafe(c.arg);
                SendToClients("dd.cmd", w);
            }
        }

        void OnCmd(ulong sender, FastBufferReader r)
        {
            if (nm.IsServer) return;
            r.ReadValueSafe(out int seq);
            r.ReadValueSafe(out byte kind);
            r.ReadValueSafe(out int hero);
            r.ReadValueSafe(out int arg);
            CoopSession.ReceiveStamped(new CoopCommand((CoopCommandKind)kind, hero, arg) { seq = seq });
        }

        public void SendBeat(string beat, int arg)
        {
            if (nm == null || !nm.IsServer) return;
            using (var w = new FastBufferWriter(128, Allocator.Temp))
            {
                w.WriteValueSafe(beat);
                w.WriteValueSafe(arg);
                SendToClients("dd.beat", w);
            }
        }

        void OnBeat(ulong sender, FastBufferReader r)
        {
            if (nm.IsServer) return;
            r.ReadValueSafe(out string beat);
            r.ReadValueSafe(out int arg);
            beats.Enqueue(new KeyValuePair<string, int>(beat, arg));
        }

        public bool TakeBeat(out string beat, out int arg)
        {
            if (beats.Count > 0)
            {
                KeyValuePair<string, int> b = beats.Dequeue();
                beat = b.Key;
                arg = b.Value;
                return true;
            }
            beat = null;
            arg = 0;
            return false;
        }

        public void SendVote(int seat, int option)
        {
            using (var w = new FastBufferWriter(16, Allocator.Temp))
            {
                w.WriteValueSafe(seat);
                w.WriteValueSafe(option);
                nm.CustomMessagingManager.SendNamedMessage("dd.vote", NetworkManager.ServerClientId, w, NetworkDelivery.ReliableSequenced);
            }
        }

        void OnVote(ulong sender, FastBufferReader r)
        {
            if (!nm.IsServer) return;
            r.ReadValueSafe(out int seat);
            r.ReadValueSafe(out int option);
            Seat s = CoopSession.Find(seat);
            if (s != null && s.source == SeatSource.Remote && s.netId == sender) CoopVote.Cast(seat, option);
        }

        /// <summary>Client: our seat's emote to the host. Host: an emote to every client (dd.emote both ways; cosmetic, not in the stream).</summary>
        public void SendEmote(int seat, int kind)
        {
            using (var w = new FastBufferWriter(16, Allocator.Temp))
            {
                w.WriteValueSafe(seat);
                w.WriteValueSafe(kind);
                if (nm.IsServer) SendToClients("dd.emote", w);
                else nm.CustomMessagingManager.SendNamedMessage("dd.emote", NetworkManager.ServerClientId, w, NetworkDelivery.ReliableSequenced);
            }
        }

        void OnEmote(ulong sender, FastBufferReader r)
        {
            r.ReadValueSafe(out int seat);
            r.ReadValueSafe(out int kind);
            if (nm.IsServer)
            {
                Seat s = CoopSession.Find(seat);
                if (s != null && s.source == SeatSource.Remote && s.netId == sender) CoopEmotes.Host(s, kind);
            }
            else CoopEmotes.Relayed(seat, kind);
        }

        public void SendReady(int fight)
        {
            using (var w = new FastBufferWriter(16, Allocator.Temp))
            {
                w.WriteValueSafe(fight);
                nm.CustomMessagingManager.SendNamedMessage("dd.ready", NetworkManager.ServerClientId, w, NetworkDelivery.ReliableSequenced);
            }
        }

        void OnReady(ulong sender, FastBufferReader r)
        {
            r.ReadValueSafe(out int fight);
            readyAt[sender] = fight;
        }

        public bool AllReady(int fight)
        {
            foreach (ulong id in nm.ConnectedClientsIds)
            {
                if (id == NetworkManager.ServerClientId) continue;
                int at;
                if (!readyAt.TryGetValue(id, out at) || at < fight) return false;
            }
            return true;
        }

        public void SendHash(int seq, uint hash)
        {
            using (var w = new FastBufferWriter(16, Allocator.Temp))
            {
                w.WriteValueSafe(seq);
                w.WriteValueSafe(hash);
                SendToClients("dd.hash", w);
            }
        }

        void OnHash(ulong sender, FastBufferReader r)
        {
            r.ReadValueSafe(out int seq);
            r.ReadValueSafe(out uint hash);
            pendingHashSeq = seq;
            pendingHash = hash;
        }

        void Update()
        {
            // The desync check: once this PC has applied the same command, its fight must hash the same.
            CoopFightView view = CoopFightView.Current;
            if (pendingHashSeq < 0 || view == null || view.match == null) return;
            if (view.match.LastSeq < pendingHashSeq) return;
            if (view.match.LastSeq == pendingHashSeq && view.match.Hash() != pendingHash)
                Debug.LogError("DiceDragons: co-op desync at command " + pendingHashSeq + " (this PC's fight differs from the host's)");
            pendingHashSeq = -1;
        }

        void SendToClients(string name, FastBufferWriter w)
        {
            foreach (ulong id in nm.ConnectedClientsIds)
                if (id != NetworkManager.ServerClientId) nm.CustomMessagingManager.SendNamedMessage(name, id, w, NetworkDelivery.ReliableSequenced);
        }

        static string Clean(string raw)
        {
            var b = new System.Text.StringBuilder();
            foreach (char c in raw ?? "")
            {
                if (b.Length >= 12) break;
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == ' ') b.Append(char.ToUpperInvariant(c));
            }
            string s = b.ToString().Trim();
            return s.Length > 0 ? s : "PLAYER";
        }

        // ---------------------------------------------------------------------------------------------
        // The online lobby screen
        // ---------------------------------------------------------------------------------------------

        /// <summary>
        /// The online lobby, in the menu theme: LOBBY (host a Steam lobby, join a friend's, or the LAN for testing; then
        /// INVITE FRIENDS and START for the host, READY for a guest) and THE BAND (click a free hero to take it).
        /// Esc or BACK leaves. Juice 1-2.
        /// </summary>
        static IEnumerator Lobby(Action<bool> done)
        {
            SteamCoop net = Ensure();
            CoopSession.Mode = CoopMode.Steam;
            CoopSession.Phase = "lobby";
            var made = new List<GameObject>();
            Transform root = CoopLobby.Screen(made);
            CoopLobby.Text(root, "STEAM CO-OP", new Vector2(0f, 5.0f), 2, ComicWord.Yellow);
            PixelText status = CoopLobby.Text(root, "", new Vector2(0f, 4.3f), 1, ComicWord.Pale);
            Vector2 left = new Vector2(-4.85f, 0.15f), right = new Vector2(4.85f, 0.15f);
            MenuPanel.Create(root, "LOBBY", PixelScreen.Middle + left, new Vector2(8.7f, 7.0f), CoopLobby.Order + 2);
            MenuPanel.Create(root, "THE BAND", PixelScreen.Middle + right, new Vector2(8.7f, 7.0f), CoopLobby.Order + 2);
            var slots = new BandSlots(root, right, CoopLobby.Order + 4) { AllowRemove = false };

            // The lobby column: what you can do now (offline: host or join; online: invite and start, or ready).
            string[] labels = { "HOST A STEAM LOBBY", "JOIN A FRIEND", "HOST ON THE LAN", "JOIN ON THE LAN", "INVITE FRIENDS", "START", "READY", "BACK" };
            Color[] colors = { Fx.Rgb(54, 150, 76), Fx.Rgb(52, 112, 196), Fx.Rgb(120, 86, 170), Fx.Rgb(120, 86, 170), Fx.Rgb(52, 112, 196), Fx.Rgb(54, 150, 76), Fx.Rgb(54, 150, 76), Fx.Rgb(150, 60, 56) };
            var all = new List<MenuButton>();
            for (int i = 0; i < labels.Length; i++)
                all.Add(new MenuButton(root, labels[i], PixelScreen.Middle + left + new Vector2(0f, 2.2f - (i % 5) * 1.3f), 7.5f, 1.0625f, colors[i], 0, CoopLobby.Order + 4));
            CoopLobby.Finish(root);

            if (Dev.LanHost) net.HostLan();
            else if (!string.IsNullOrEmpty(Dev.LanJoin)) net.JoinLan(Dev.LanJoin);
            else if (net.session != null && net.session.TryParseConnectLobbyCommandLine()) net.JoinFriend();

            bool started = false, back = false;
            float t = 0f, autoStart = Dev.Autoplay ? 4f : -1f;
            int focus = 0, shownLayout = -1;
            var shown = new string[CoopSession.MaxSeats];
            var visible = new List<MenuButton>();
            yield return null;
            while (!started && !back)
            {
                t += GameClock.UnscaledDelta;
                bool online = net.nm.IsListening;
                Seat mine = null;
                foreach (Seat s in CoopSession.Seats) if (s.source == SeatSource.Local) mine = s;

                // Lay the column out for the state we are in.
                int layout = !online ? 0 : net.IsHost ? 1 : 2;
                if (layout != shownLayout)
                {
                    shownLayout = layout;
                    int[] which = layout == 0 ? new[] { 0, 1, 2, 3, 7 } : layout == 1 ? new[] { 4, 5, 7 } : new[] { 6, 7 };
                    visible.Clear();
                    foreach (MenuButton b in all) b.SetVisible(false);
                    for (int i = 0; i < which.Length; i++)
                    {
                        MenuButton b = all[which[i]];
                        b.SetVisible(true);
                        b.root.position = (Vector2)root.position + (left + new Vector2(0f, 2.2f - i * 1.3f)) * root.lossyScale.x;
                        b.Rest();
                        visible.Add(b);
                    }
                    focus = 0;
                }
                if (layout == 1) all[5].Enabled = CanStart();
                if (layout == 2) all[6].Text = mine != null && mine.ready ? "NOT READY" : "READY";
                int pressed = MenuInput.Run(visible, ref focus);
                MenuButton hit = pressed >= 0 ? visible[pressed] : null;
                if (hit == all[0]) net.HostSteam();
                if (hit == all[1]) net.JoinFriend();
                if (hit == all[2]) net.HostLan();
                if (hit == all[3]) net.JoinLan(Dev.LanJoin ?? "127.0.0.1");
                if (hit == all[4] && net.session != null) net.session.OpenInviteOverlay();
                if (hit == all[5]) started = CanStart();
                if (hit == all[6] && mine != null)
                {
                    int hero = mine.hero >= 0 ? mine.hero : FreeHero(mine);
                    net.SendPick(hero, mine.look, !mine.ready);
                }
                if (hit == all[7]) back = true;
                Keyboard kb = Keyboard.current;
                if (kb != null && kb.escapeKey.wasPressedThisFrame) back = true;

                // A click on a free hero row takes that hero.
                int row, remove;
                slots.Run(out row, out remove);
                if (row >= 0 && mine != null && !CoopSession.HeroTaken(row, mine))
                {
                    if (net.IsHost)
                    {
                        mine.hero = row;
                        CoopSession.RaiseLook(mine);
                        net.BroadcastSeats();
                    }
                    else net.SendPick(row, mine.look, false);
                }

                // Test runs: the LAN guest takes a free hero and readies; the host starts once everyone is ready.
                if (Dev.Autoplay && online && !net.IsHost && mine != null && !mine.ready && t > 1.5f)
                    net.SendPick(FreeHero(mine), mine.look, true);
                if (net.IsHost && autoStart > 0f && t > autoStart && CoopSession.Seats.Count > 1 && CanStart()) started = true;
                if (!net.IsHost && online)
                {
                    string beat;
                    int arg;
                    if (net.TakeBeat(out beat, out arg) && beat == "start")
                    {
                        CoopSession.RunSeed = arg;
                        started = true;
                    }
                }

                CoopLobby.SetText(status, net.Status.Length > 0 ? net.Status : "HOST A LOBBY AND INVITE YOUR FRIENDS, OR JOIN ONE");
                slots.Refresh(shown);
                yield return null;
            }
            foreach (MenuButton b in all) b.Destroy();
            foreach (GameObject g in made) if (g != null) Destroy(g);
            if (started && net.IsHost)
            {
                CoopSession.RunSeed = Environment.TickCount | 1;
                CoopLobby.FillWithBots();
                net.BroadcastSeats();
                net.SendBeat("start", CoopSession.RunSeed);
                if (net.session != null) net.session.SetGameStarted(true);
            }
            if (back) net.Shutdown();
            CoopSession.Phase = started ? "run" : "lobby";
            done(started);
        }

        static bool CanStart()
        {
            if (CoopSession.SeatedCount == 0) return false;
            foreach (Seat s in CoopSession.Seats)
                if (s.source == SeatSource.Remote && s.here && !s.ready) return false;
            return true;
        }

        static int FreeHero(Seat me)
        {
            return CoopSession.NextHero(me);
        }

    }
}
