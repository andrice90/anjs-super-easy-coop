using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace EasyCoop
{
    /// <summary>
    /// A complete menu that works as it is: how to play, the lobby with its QR code, pause and the result. By mouse, keyboard or
    /// pad. It's plain on purpose. To draw your own, put "menu": "off" in the config and use the same calls it does.
    /// Clicks and typing come from the Input System: IMGUI hears neither in a project that uses only that.
    /// </summary>
    public sealed class CoopMenu : MonoBehaviour
    {
        /// <summary>Off when the game has menus of its own.</summary>
        public static bool Enabled = true;
        /// <summary>The first page (how do you want to play?) is up.</summary>
        public static bool Open = true;
        /// <summary>For a CO-OP button on the game's own title screen ("menu": "button" in the config).</summary>
        public static void Show() => Open = true;

        enum Page { How, Lan, Friends, Lobby }

        struct Item
        {
            public string Label;
            public System.Action Do;
            public bool Off;
            public Rect At; // in the menu's own 720-high units
        }

        Page page;
        bool pauseMenu, connecting;
        int focus;
        string address = "";
        readonly List<Item> items = new List<Item>();
        Texture2D qr;
        string qrFor;
        GUIStyle title, text, button, small;

        static CoopSession Session => Coop.Session;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() { Enabled = Open = true; closedAt = -10; }

        /// <summary>
        /// The kit's menu has the screen and the keys: its first page, lobby, pause and end. The game's own title, pause and end
        /// screens do nothing while it's true. With "menu": "button" that's from Show() until BACK, and never in a PlaySolo game.
        /// </summary>
        public static bool InCharge => Ours || (Enabled && Coop.Available && Time.frameCount <= closedAt + 1); // the key that closed it isn't also for the title
        static int closedAt = -10;
        static bool Ours => Enabled && Coop.Available && (Coop.Config.Menu != "button" || Open);
        bool Showing => Ours && (Session.Phase == CoopPhase.Playing ? pauseMenu || Session.Paused : Session.Phase == CoopPhase.Ended || Open);

        void Start()
        {
            Session.GameStarted += () => pauseMenu = connecting = false;
            Session.LobbyOpened += () => { page = Open ? Page.Lobby : Page.How; focus = 0; };
            Session.Disconnected += _ => { page = Page.How; connecting = pauseMenu = false; focus = 0; };
            Session.SeatsChanged += () => { if (!Session.IsHost && Session.Joined && page != Page.Lobby) { connecting = false; page = Page.Lobby; Open = true; } };
        }

        // ---------- What's on the page ----------

        void Build()
        {
            items.Clear();
            var c = Coop.Config;
            var online = Coop.OnlineService;
            if (connecting) { Add("CANCEL", () => { Coop.LeaveOnline(); connecting = false; page = Page.How; }); return; }
            if (Session.Phase == CoopPhase.Playing)
            {
                Add(Session.Paused && Session.IsHost ? "RESUME" : "BACK TO THE GAME", () => { pauseMenu = false; Session.SetPaused(false); }, Session.Paused && !Session.IsHost);
                if (Session.IsHost && !Session.Paused) Add("PAUSE FOR EVERYONE", () => Session.SetPaused(true));
                if (Session.IsHost) Add("BACK TO THE LOBBY", () => { pauseMenu = false; Session.ReturnToLobby(); });
                if (!Session.IsHost) Add("LEAVE THE GAME", Leave);
                return;
            }
            if (Session.Phase == CoopPhase.Ended)
            {
                if (Session.IsHost) Add("PLAY AGAIN", Session.ReturnToLobby); else Add("LEAVE", Leave);
                return;
            }
            switch (page)
            {
                case Page.How:
                    if (c.Controllers || c.Phones) Add(c.Phones ? "PLAY HERE (PHONES" + (c.Controllers ? " AND CONTROLLERS)" : ")") : "PLAY HERE", OpenHere);
                    else Add("PLAY ALONE", () => Coop.PlaySolo());
                    if (c.Steam)
                    {
                        Add("HOST ON STEAM", () => { online.Host(); OpenHere(); }, online == null || !online.Ready);
                        Add("FRIENDS' GAMES", () => Go(Page.Friends), online == null || !online.Ready);
                    }
                    if (c.Lan && CoopManager.HasSockets)
                    {
                        Add("HOST ON THIS NETWORK", () => { if (Coop.HostLan(out string error)) OpenHere(); else Coop.Manager.Notice = error; });
                        Add("GAMES ON THIS NETWORK", () => { Coop.Manager.ListenForLan(true); Go(Page.Lan); });
                    }
                    if (Coop.Config.Menu == "button") Add("BACK", () => { Open = false; closedAt = Time.frameCount; });
                    break;
                case Page.Lan:
                    if (Coop.Manager.LanGames != null)
                        foreach (var g in Coop.Manager.LanGames.Games())
                        {
                            string to = g.Address;
                            Add($"{g.HostName}  {g.Players}/{g.MaxPlayers}{(g.Playing ? "  PLAYING" : "")}", () => JoinLan(to), g.Players >= g.MaxPlayers);
                        }
                    Add("JOIN THE ADDRESS ABOVE", () => JoinLan(address), address.Trim().Length == 0);
                    Add("BACK", () => { Coop.Manager.ListenForLan(false); Go(Page.How); });
                    break;
                case Page.Friends:
                    foreach (var g in online.Games())
                    {
                        ulong lobby = g.Lobby;
                        Add($"{g.Name}  {g.Players}/{g.MaxPlayers}{(g.Playing ? "  PLAYING" : "")}", () => { online.Join(lobby); connecting = true; }, g.Players >= g.MaxPlayers);
                    }
                    Add("BACK", () => Go(Page.How));
                    break;
                case Page.Lobby:
                    if (Session.IsHost)
                    {
                        Add(Session.StartBlocker.Length > 0 ? Session.StartBlocker : "START", () => Session.StartGame(), Session.StartBlocker.Length > 0);
                        Add("+ BOT", () => Session.AddBot(), Session.IsFull);
                        Add("- BOT", () => Session.RemoveBot(), !HasBot());
                        if (online != null && online.InLobby && online.HasInviteWindow) Add("INVITE FRIENDS", () => online.OpenInvite());
                        else if (online != null && online.InLobby)
                            foreach (var f in online.Friends()) { ulong id = f.Id; if (items.Count < 9) Add("INVITE " + f.Name, () => online.Invite(id)); }
                    }
                    Add(Session.IsHost ? "BACK" : "LEAVE", Leave);
                    break;
            }
        }

        static bool HasBot()
        {
            foreach (var s in Session.Seats.All) if (s.Source == SeatSource.Bot) return true;
            return false;
        }

        void Add(string label, System.Action run, bool off = false)
        {
            float width = Screen.width * 720f / Screen.height;
            bool lobby = OnLobbyPage;
            float top = !connecting && page == Page.Lan && Session.Phase == CoopPhase.Lobby ? 176 : 120;
            items.Add(new Item { Label = label, Do = run, Off = off, At = new Rect(lobby ? width / 2 + 40 : width / 2 - 200, top + items.Count * 54, 400, 46) });
        }

        bool OnLobbyPage => Session.Phase == CoopPhase.Lobby && page == Page.Lobby && !connecting;
        void Go(Page to) { page = to; focus = 0; }

        void OpenHere()
        {
            if (Coop.Config.Phones) Coop.OpenPhones();
            Go(Page.Lobby);
        }

        void JoinLan(string to)
        {
            connecting = Coop.JoinLan(to, out string error);
            Coop.Manager.Notice = error;
        }

        void Leave()
        {
            Coop.LeaveOnline();
            if (Session.IsHost)
            {
                foreach (var s in new List<Seat>(Session.Seats.All)) Session.Leave(s);
                Session.CloseCouch();
            }
            connecting = pauseMenu = false;
            Go(Page.How);
        }

        // ---------- Devices ----------

        void Update()
        {
            if (!Ours) return;
            var keys = Keyboard.current;
            ListenTo(keys);
            bool escape = keys != null && keys.escapeKey.wasPressedThisFrame;
            bool playing = Session.Phase == CoopPhase.Playing;
            if (playing)
            {
                bool menuKey = escape;
                foreach (var p in Coop.Manager.Devices.Presses) menuKey |= p.Start && p.Device.StartsWith("pad");
                if (menuKey) { pauseMenu = !pauseMenu; focus = 0; if (!pauseMenu) Session.SetPaused(false); }
                if (!Coop.Manager.Devices.OnePlayer)
                    foreach (var p in Coop.Manager.Devices.Presses) if (p.Confirm && !Showing) DropIn(p.Device);
            }
            if (!Showing) return;
            Build();
            focus = Mathf.Clamp(focus, 0, Mathf.Max(0, items.Count - 1));
            if (Pointed(out var at, out bool pressed))
                for (int i = 0; i < items.Count; i++)
                    if (items[i].At.Contains(at)) { focus = i; if (pressed) { Press(i); return; } }
            foreach (var p in Coop.Manager.Devices.Presses)
            {
                if (OnLobbyPage) { LobbyPress(p); continue; }
                bool typed = page == Page.Lan && p.Device == LocalDevices.KeyboardKey; // W, S and Backspace are for the address there
                if (p.Y != 0 && !typed) Step(-p.Y);
                if (p.Confirm || p.Start) { Press(focus); return; } // the page may be another one now
                if (p.Back && !typed && page != Page.How && !playing) { Press(items.Count - 1); return; }
            }
        }

        /// <summary>The mouse or a finger, in the menu's units. Only when it moves or presses, so it doesn't fight a pad for the focus.</summary>
        internal static bool Pointed(out Vector2 at, out bool pressed)
        {
            at = default;
            pressed = false;
            var pointer = Pointer.current;
            if (pointer == null) return false;
            var p = pointer.position.ReadValue() * (720f / Screen.height);
            at = new Vector2(p.x, 720f - p.y);
            pressed = pointer.press.wasPressedThisFrame;
            return pressed || pointer.delta.ReadValue().sqrMagnitude > 0f;
        }

        /// <summary>Typing an address: digits, dots, letters and backspace.</summary>
        void OnTyped(char c)
        {
            if (page != Page.Lan || !Showing || connecting) return;
            if (c == '\b') { if (address.Length > 0) address = address.Substring(0, address.Length - 1); }
            else if ((char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == ':') && address.Length < 60) address += c;
        }

        Keyboard typing;

        void ListenTo(Keyboard k)
        {
            if (typing == k) return;
            if (typing != null) typing.onTextInput -= OnTyped;
            typing = k;
            if (typing != null) typing.onTextInput += OnTyped;
        }

        void OnDestroy() => ListenTo(null);

        void Step(int by)
        {
            for (int i = 0; i < items.Count; i++)
            {
                focus = (focus + by + items.Count) % items.Count;
                if (!items[focus].Off) return;
            }
        }

        void Press(int i)
        {
            if (i >= 0 && i < items.Count && !items[i].Off) items[i].Do();
        }

        static SeatSource SourceOf(string device) => device.StartsWith("pad") ? SeatSource.Pad : SeatSource.Keyboard;
        bool MayJoin(string device) => device == LocalDevices.KeyboardKey || Coop.Config.Controllers || Session.IsOnline;

        /// <summary>In the lobby each device looks after its own seat: A joins, A is ready, A again starts; left and right pick; B leaves.</summary>
        void LobbyPress(LocalDevices.MenuPress p)
        {
            var seat = Session.LocalSeat(p.Device);
            if (seat == null) { if (p.Confirm && MayJoin(p.Device)) Session.Join(SourceOf(p.Device), p.Device, Coop.OnlineService != null && Coop.OnlineService.InLobby ? Coop.OnlineService.PlayerName : null); return; }
            if (p.Confirm || p.Start)
            {
                if (seat.Ready && Session.IsHost && Session.StartBlocker.Length == 0) Session.StartGame();
                else Session.SetReady(seat, !seat.Ready);
            }
            if (p.X != 0 && !seat.Ready)
            {
                int n = Coop.Config.Characters.Count;
                if (n == 0) { Session.SetColor(seat, seat.Color + p.X); return; }
                for (int i = 1; i <= n; i++)
                {
                    int c = ((seat.Character + p.X * i) % n + n) % n;
                    if (Session.CanPick(c, seat)) { Session.SetCharacter(seat, c); break; }
                }
            }
            if (p.Back) { if (seat.Ready) Session.SetReady(seat, false); else Session.Leave(seat); }
        }

        void DropIn(string device)
        {
            if (!Coop.Config.DropIn || !MayJoin(device)) return;
            var seat = Session.LocalSeat(device);
            if (seat == null) seat = Session.Join(SourceOf(device), device);
            if (seat != null && !seat.Playing) Session.SetReady(seat, true);
        }

        // ---------- Drawing ----------

        void Styles()
        {
            if (title != null) return;
            title = new GUIStyle(GUI.skin.label) { fontSize = 40, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = true };
            text = new GUIStyle(GUI.skin.label) { fontSize = 20, alignment = TextAnchor.MiddleLeft, wordWrap = true };
            small = new GUIStyle(text) { fontSize = 16, alignment = TextAnchor.UpperCenter };
            button = new GUIStyle(GUI.skin.button) { fontSize = 20, fontStyle = FontStyle.Bold };
        }

        static void Fill(Rect r, Color c)
        {
            var was = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = was;
        }

        void OnGUI()
        {
            if (!Showing) return;
            Styles();
            float scale = Screen.height / 720f, width = Screen.width / scale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            GUI.depth = -1000;
            Fill(new Rect(0, 0, width, 720), new Color(0.06f, 0.07f, 0.11f, 0.88f));
            bool lobby = OnLobbyPage;
            string heading = Session.Phase == CoopPhase.Ended ? Session.Result : Session.Phase == CoopPhase.Playing ? (Session.Paused ? "PAUSED" : "MENU") : connecting ? "CONNECTING..." : Coop.Config.Title;
            GUI.Label(new Rect(width / 2 - 500, 30, 1000, 60), heading, title);
            if (lobby) DrawLobby(width);
            else if (page == Page.Lan && Session.Phase == CoopPhase.Lobby && !connecting)
            {
                GUI.Label(new Rect(width / 2 - 200, 120, 400, 44), address.Length > 0 ? address + "_" : "TYPE AN ADDRESS, OR PICK A GAME", text);
            }
            for (int i = 0; i < items.Count; i++)
            {
                var r = items[i].At;
                if (i == focus && !lobby) Fill(new Rect(r.x - 4, r.y - 4, r.width + 8, r.height + 8), new Color(0.98f, 0.76f, 0.2f));
                GUI.enabled = !items[i].Off;
                GUI.Label(r, items[i].Label, button);
                GUI.enabled = true;
            }
            string note = Coop.Manager.Notice;
            if (string.IsNullOrEmpty(note) && Coop.OnlineService != null) note = Coop.OnlineService.Status;
            GUI.Label(new Rect(width / 2 - 500, 660, 1000, 50), note ?? "", small);
        }

        void DrawLobby(float width)
        {
            float x = width / 2 - 400, y = 120;
            foreach (var s in Session.Seats.All)
            {
                ColorUtility.TryParseHtmlString(s.ColorHex, out var color);
                Fill(new Rect(x, y, 10, 34), color);
                string character = s.Character >= 0 && s.Character < Coop.Config.Characters.Count ? "  " + Coop.Config.Characters[s.Character] : "";
                string state = !s.Here ? "AWAY" : s.Source == SeatSource.Bot ? "" : s.Ready ? "READY" : "...";
                GUI.Label(new Rect(x + 20, y, 400, 34), $"{s.Name}{(s.Captain ? " *" : "")}{character}   {state}", text);
                y += 38;
            }
            string hint = Coop.Config.Controllers ? "CONTROLLER: PRESS A TO JOIN, AGAIN WHEN READY\nKEYBOARD: SPACE (WASD), RIGHT CTRL (ARROWS)" : "PRESS SPACE TO JOIN, AGAIN WHEN READY";
            var couch = Session.Couch;
            if (couch != null)
            {
                if (qrFor != couch.Url) { qrFor = couch.Url; if (qr != null) Destroy(qr); qr = Draw(Couch.QrCode.WithQuietZone(couch.Url)); }
                if (qr != null) GUI.DrawTexture(new Rect(x, 440, 180, 180), qr);
                string friendly = couch.FriendlyUrl;
                GUI.Label(new Rect(x + 190, 440, 250, 180), "PHONES: SAME WI-FI, SCAN THIS OR TYPE\n" + couch.Url.Replace("http://", "") + (friendly != null ? "\nor " + friendly.Replace("http://", "") : ""), text);
            }
            GUI.Label(new Rect(x - 20, Mathf.Max(y + 4, 380), 440, 60), hint, small);
        }

        /// <summary>The QR code as a sharp little texture.</summary>
        public static Texture2D Draw(bool[,] modules)
        {
            if (modules == null) return null;
            int n = modules.GetLength(0);
            var t = new Texture2D(n, n, TextureFormat.RGB24, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < n; y++) for (int x = 0; x < n; x++) t.SetPixel(x, n - 1 - y, modules[x, y] ? Color.black : Color.white);
            t.Apply();
            return t;
        }
    }
}
