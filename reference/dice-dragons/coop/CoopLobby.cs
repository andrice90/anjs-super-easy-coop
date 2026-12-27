using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
#if UNITY_STANDALONE || UNITY_EDITOR
using DiceDragons.Couch;
#endif

namespace DiceDragons
{
    /// <summary>
    /// The co-op screens on the TV (COOP_PLAN §5, §7), in the menu theme (MenuKit: night-purple panels with a gold
    /// rim, dice buttons): the couch lobby with its SCAN TO JOIN card (dice.local and the QR code), THE BAND (three
    /// hero slots filling as phones pick), and the buttons PLAY ON THIS PC, ADD BOT, START and BACK. The captain's
    /// phone has the same controls. Juice: menus 1-2; a slot filling as a phone joins 3.
    /// </summary>
    public static class CoopLobby
    {
        public sealed class ModePick
        {
            public CoopMode mode = CoopMode.Solo;
        }

        public const int Order = 80;

        /// <summary>True on builds that can host co-op (the Windows build; never WebGL).</summary>
        public static bool Available
        {
            get
            {
#if UNITY_STANDALONE || UNITY_EDITOR
                return true;
#else
                return false;
#endif
            }
        }

        /// <summary>A screen root at the picture's centre, scaled like the card pickers (CardScale), with the veil behind it.</summary>
        public static Transform Screen(List<GameObject> made, float veilAlpha = 0.7f)
        {
            SpriteRenderer veil = Fx.Quad(new Color(0.05f, 0.03f, 0.1f, veilAlpha), PixelScreen.Middle, new Vector2(Stage.CoverWidth, PixelScreen.WorldHeight + 4f), Order);
            made.Add(veil.gameObject);
            var root = new GameObject("Coop Screen").transform;
            root.SetParent(Fx.Root, false);
            root.position = PixelScreen.Middle;
            made.Add(root.gameObject);
            return root;
        }

        /// <summary>The lobbies' layout at scale 1, world units: what MenuScale fits into the picture.</summary>
        public const float LayoutW = 19.75f, LayoutH = 11f;

        /// <summary>
        /// Call once everything is built under root (laid out at scale 1 around the middle): scales it to whole screen
        /// pixels per art pixel, as big as the picture allows (TV-sized), and puts it on the crisp layer.
        /// </summary>
        public static void Finish(Transform root, float layoutW = LayoutW, float layoutH = LayoutH)
        {
            float k = PixelScreen.MenuScale(0.85f, layoutW, layoutH);
            root.localScale = new Vector3(k, k, 1f);
            PixelScreen.MakeCrisp(root.gameObject);
        }

        public static PixelText Text(Transform root, string text, Vector2 local, int size, Color color)
        {
            PixelText t = PixelText.Create(text, PixelScreen.Middle, size, color, Order + 12, root);
            t.transform.localPosition = new Vector3(MenuButton.Snap(local.x), MenuButton.Snap(local.y), 0f);
            return t;
        }

        /// <summary>Sets a PixelText only when it changed (Set rebuilds its letters).</summary>
        public static void SetText(PixelText p, string text)
        {
            if (p != null && p.name != "Text " + text)
            {
                p.Set(text);
                p.name = "Text " + text;
            }
        }

        /// <summary>The mode pick for runs that skip the main menu: the three dice buttons on their own.</summary>
        public static IEnumerator ChooseMode(ModePick pick)
        {
            var made = new List<GameObject>();
            Transform root = Screen(made, 0.6f);
            Text(root, "HOW DO YOU PLAY?", new Vector2(0f, 1.6f), 2, ComicWord.Yellow);
            var menu = new MainMenuButtons(root, PixelScreen.Middle + new Vector2(0f, -0.4f), Order + 4);
            Finish(root, 18.5f, 6f);
            CoopMode? dev = MainMenuButtons.DevPick();
            float t = 0f;
            yield return null;
            while (true)
            {
                t += GameClock.UnscaledDelta;
                CoopMode? m = menu.Poll();
                if (!m.HasValue && dev.HasValue && t > (Dev.Autoplay ? 1.2f : 0.3f)) m = dev;
                if (m.HasValue)
                {
                    pick.mode = m.Value;
                    break;
                }
                yield return null;
            }
            menu.Destroy();
            foreach (GameObject g in made) if (g != null) Object.Destroy(g);
        }

        /// <summary>
        /// The couch lobby. Starts the phone server, shows the join card and the band, and returns when the run starts
        /// (done(true)) or the player goes back to the menu (done(false)).
        /// </summary>
        public static IEnumerator RunCouch(System.Action<bool> done)
        {
#if UNITY_STANDALONE || UNITY_EDITOR
            CoopSession.Mode = CoopMode.Couch;
            CoopSession.Phase = "lobby";
            CoopSession.Banner = "";
            foreach (Seat s in CoopSession.Seats) s.ready = s.source != SeatSource.Phone;
            bool serving = CouchDirector.Begin();
            CouchDirector couch = CouchDirector.Instance;
            if (couch != null) couch.StartRequested = false;
            if (Dev.CoopHere) AddLocal();
            for (int b = 0; b < Dev.CoopBots && CoopSession.Seats.Count < CoopSession.SeatCap; b++) AddBot();

            var made = new List<GameObject>();
            Transform root = Screen(made);
            Text(root, "COUCH CO-OP", new Vector2(0f, 5.0f), 2, ComicWord.Yellow);
            PixelText status = Text(root, "", new Vector2(0f, 4.3f), 1, ComicWord.Pale);

            // SCAN TO JOIN: the QR code, dice.local in big letters, the IP as a fallback, the firewall hint.
            // Narrower than it was, so THE BAND has room for every player's puppet and full name (Andrew, Nov 14).
            Vector2 left = new Vector2(-6.425f, 0.15f);
            MenuPanel.Create(root, "SCAN TO JOIN", PixelScreen.Middle + left, new Vector2(6.65f, 7.0f), Order + 2);
            const float QrSize = 4f;
            Vector2 qrAt = left + new Vector2(0f, 0.9375f);
            SpriteRenderer qr = null;
            int qrVersion = -1;
            if (couch != null)
            {
                var go = new GameObject("Join QR");
                go.transform.SetParent(root, false);
                go.transform.position = PixelScreen.Middle + qrAt;
                qr = go.AddComponent<SpriteRenderer>();
                qr.sortingOrder = Order + 10;
            }
            PixelText address = Text(root, serving ? "" : "NO PHONE SERVER", left + new Vector2(0f, -1.625f), 1, ComicWord.Yellow);
            PixelText fallback = Text(root, "", left + new Vector2(0f, -2.3125f), 1, ComicWord.Pale);
            Text(root, "SAME WI-FI AS THIS PC", left + new Vector2(0f, -2.8125f), 1, Fx.Rgb(170, 160, 210));

            // THE BAND: a row per seat (heroes repeat on the couch); X takes a seat out.
            Vector2 right = new Vector2(3.4f, 0.15f);
            MenuPanel.Create(root, "THE BAND", PixelScreen.Middle + right, new Vector2(12.95f, 7.0f), Order + 2);
            var slots = new BandSlots(root, right, Order + 4, 12.95f);

            // The buttons along the bottom: 1-4, arrows and Enter, or the mouse.
            var buttons = new List<MenuButton>();
            string[] labels = { "PLAY HERE", "ADD BOT", "START", "BACK" };
            Color[] colors = { Fx.Rgb(52, 112, 196), Fx.Rgb(120, 86, 170), Fx.Rgb(54, 150, 76), Fx.Rgb(150, 60, 56) };
            for (int i = 0; i < labels.Length; i++)
                buttons.Add(new MenuButton(root, labels[i], PixelScreen.Middle, 4.25f, 1.125f, colors[i], i + 1, Order + 4));
            MenuButton.LayoutRow(buttons, PixelScreen.Middle + new Vector2(0f, -4.3125f), 0.375f);
            Finish(root);
            CoopPause.Ensure();

            bool started = false, back = false;
            float botStart = Dev.CoopBots > 0 ? 2.5f : -1f;
            float t = 0f;
            int focus = 2;
            string[] shown = new string[CoopSession.MaxSeats];
            yield return null;
            while (!started && !back)
            {
                t += GameClock.UnscaledDelta;
                bool local = HasLocal();
                buttons[0].Text = local ? "LEAVE" : "PLAY HERE";
                buttons[0].Enabled = local || FreeHero() >= 0;
                buttons[1].Enabled = CanAddBot();
                buttons[2].Enabled = CanStart(couch);
                int pressed = MenuInput.Run(buttons, ref focus);
                if (pressed == 0)
                {
                    if (local) RemoveLocal();
                    else AddLocal();
                }
                if (pressed == 1) AddBot();
                if (pressed == 2) started = true;
                if (pressed == 3) back = true;
                Keyboard kb = Keyboard.current;
                if (kb != null && kb.escapeKey.wasPressedThisFrame) back = true;

                // A click on this PC's row changes its hero; on an open row it joins; X takes that seat out.
                int row, remove;
                slots.Run(out row, out remove);
                if (row >= 0) ClickRow(slots.Seat(row));
                if (remove >= 0) RemoveSeat(slots.Seat(remove));

                if (couch != null && couch.StartRequested)
                {
                    couch.StartRequested = false;
                    if (CanStart(couch)) started = true;
                }
                if (botStart > 0f && t > botStart && CanStart(couch)) started = true;

                // The join card follows the server: dice.local once the name is ours.
                if (couch != null)
                {
                    if (couch.QrVersion != qrVersion && couch.Qr != null && qr != null)
                    {
                        qrVersion = couch.QrVersion;
                        Texture2D tex = couch.Qr;
                        qr.sprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), tex.width / QrSize);
                    }
                    SetText(address, couch.Address.ToUpperInvariant());
                    SetText(fallback, string.IsNullOrEmpty(couch.FallbackAddress) ? "" : "OR " + couch.FallbackAddress.ToUpperInvariant());
                }
                slots.Refresh(shown);
                int pending = 0;
                foreach (Seat s in CoopSession.Seats) if (s.hero < 0) pending++;
                int seated = CoopSession.SeatedCount;
                SetText(status, seated == 0 ? "WAITING FOR PLAYERS: SCAN THE CODE"
                    : pending > 0 ? pending + " PICKING A HERO..."
                    : CanStart(couch) ? (seated > 3 ? "READY! " + seated + " PLAYERS: MORE ENEMIES, TOUGHER BOSSES" : "READY! START HERE OR ON THE CAPTAIN'S PHONE")
                    : "WAITING FOR EVERYONE TO BE READY...");
                yield return null;
            }
            foreach (MenuButton b in buttons) b.Destroy();
            foreach (GameObject g in made) if (g != null) Object.Destroy(g);
            if (back)
            {
                CouchDirector.End();
                CoopSession.Reset();
                Audio.Play(SfxId.UiClick, 0.6f);
            }
            else
            {
                FillWithBots();
                CoopSession.Phase = "run";
                Juice.Shake(2f);
            }
            done(started);
#else
            done(false);
            yield break;
#endif
        }

#if UNITY_STANDALONE || UNITY_EDITOR
        static bool CanStart(CouchDirector couch)
        {
            if (CoopSession.SeatedCount == 0) return false;
            return couch == null || couch.AllReady;
        }
#endif

        public static bool CanAddBot()
        {
            int live = 0;
            foreach (Seat s in CoopSession.Seats) if (!s.gone) live++;
            return FreeHero() >= 0 && live < CoopSession.SeatCap;
        }

        /// <summary>The hero a new seat gets (a free one first; on the couch heroes repeat once all are taken), -1 for none.</summary>
        public static int FreeHero()
        {
            return CoopSession.NextHero();
        }

        static bool HasLocal()
        {
            foreach (Seat s in CoopSession.Seats)
                if (s.source == SeatSource.Local) return true;
            return false;
        }

        /// <summary>PLAY ON THIS PC: the mouse and keyboard take the next free hero.</summary>
        public static void AddLocal()
        {
            if (HasLocal()) return;
            int hero = FreeHero();
            if (hero < 0 || CoopSession.Seats.Count >= CoopSession.SeatCap) return;
            Seat seat = CoopSession.AddSeat(SeatSource.Local, "PC");
            seat.hero = hero;
            seat.ready = true;
            CoopSession.RaiseLook(seat);
        }

        static void RemoveLocal()
        {
            foreach (Seat s in CoopSession.Seats)
                if (s.source == SeatSource.Local)
                {
                    CoopSession.RemoveSeat(s);
                    return;
                }
        }

        /// <summary>
        /// A click on a row of THE BAND: an open row seats this PC (if it has no seat yet); this PC's own row (or a
        /// bot's) moves on to the next hero, so the TV can set up any party without a phone.
        /// </summary>
        public static void ClickRow(Seat seat)
        {
            if (seat == null)
            {
                AddLocal();
                return;
            }
            if (seat.source != SeatSource.Local && seat.source != SeatSource.Bot) return;
            int heroes = CoopSession.HeroCount;
            for (int k = 1; k <= heroes; k++)
            {
                int hero = ((seat.hero < 0 ? -1 : seat.hero) + k) % heroes;
                if (!CoopSession.CanPick(hero, seat)) continue;
                seat.hero = hero;
                seat.look = 0;
                CoopSession.RaiseLook(seat);
                Audio.Play(SfxId.UiClick, 0.5f);
                return;
            }
        }

        /// <summary>A bot seat (the autoplay policy), for testing and for a short party.</summary>
        public static void AddBot()
        {
            if (!CanAddBot()) return;
            int hero = FreeHero();
            Seat seat = CoopSession.AddSeat(SeatSource.Bot, "BOT");
            seat.hero = hero;
            seat.ready = true;
            CoopSession.RaiseLook(seat);
        }

        /// <summary>
        /// Andrew (Nov 14): two players showed a band of three, the third an idle hero nobody played. A party smaller
        /// than the roster gets bots for the heroes nobody picked when the run starts, seated like any other bot.
        /// </summary>
        public static void FillWithBots()
        {
            int live = 0;
            foreach (Seat s in CoopSession.Seats) if (!s.gone && s.hero >= 0) live++;
            for (; live < CoopSession.HeroCount && CanAddBot(); live++) AddBot();
        }

        /// <summary>The last bot leaves (in a run, it ascends out at the next turn break).</summary>
        public static void RemoveBot()
        {
            for (int i = CoopSession.Seats.Count - 1; i >= 0; i--)
                if (CoopSession.Seats[i].source == SeatSource.Bot && !CoopSession.Seats[i].gone)
                {
                    CoopSession.Leave(CoopSession.Seats[i]);
                    return;
                }
        }

        /// <summary>An X on THE BAND: a phone is sent away, anyone else just leaves (mid-run: ascends out).</summary>
        public static void RemoveSeat(Seat s)
        {
            if (s == null) return;
#if UNITY_STANDALONE || UNITY_EDITOR
            CouchDirector couch = CouchDirector.Instance;
            if (s.source == SeatSource.Phone && couch != null)
            {
                couch.Kick(s);
                return;
            }
#endif
            CoopSession.Leave(s);
        }
    }

    /// <summary>
    /// THE BAND, shared by the couch and Steam lobbies and the pause menu's LOBBY, with a small X on a card to take
    /// that seat out. Each seat is a card like the phone's party list (Andrew, Nov 14: "look more like the phone UI",
    /// "see the other player puppets and full names"): the player's hero idling in their look (the puppet, Juice 1),
    /// their full name, the hero in its colour, and READY / BOT / AWAY / PICKING in a tag. A card lights up gold for a
    /// moment when someone takes it (Juice 3).
    ///
    /// Online (one seat per hero) there is a card per hero: knight, mage, archer, saying who plays it. On the couch
    /// heroes repeat, so it is a card per seat, up to eight in two columns, OPEN for a free seat. Seat(i) says what card i is.
    /// </summary>
    public sealed class BandSlots
    {
        sealed class Card
        {
            public MenuButton body, remove;
            public SpriteRenderer puppet;
            public PixelText name, hero, tag;
            public Vector2 left;   // local position of the card's left edge, middle
            public float width, height;
            public Sprite[] frames;
            public string key = "";
        }

        readonly List<Card> cards = new List<Card>();
        readonly List<MenuButton> rows = new List<MenuButton>();
        readonly List<MenuButton> removes = new List<MenuButton>();
        readonly List<Color> heroColors = new List<Color>();
        readonly Transform root;
        int focusRow = -1, focusRemove = -1;
        readonly float[] flash = new float[CoopSession.MaxSeats];
        float clock;
        /// <summary>Shows the X on filled cards (the couch lobby; online, the host can't pull a player's plug from here).</summary>
        public bool AllowRemove = true;
        /// <summary>A card per seat (couch, heroes repeat) instead of a card per hero (online).</summary>
        public readonly bool BySeat;

        public BandSlots(Transform root, Vector2 panelCenter, int order, float panelWidth = 8.7f)
        {
            this.root = root;
            GameContent content = GameContent.Instance;
            BySeat = CoopSession.RepeatHeroes;
            int heroes = CoopSession.HeroCount;
            for (int h = 0; h < heroes; h++)
            {
                Color c = content != null && h < content.heroes.Count ? content.heroes[h].cardColor : Color.white;
                c = Color.Lerp(c, MenuButton.Night, 0.55f);
                c.a = 1f;
                heroColors.Add(c);
            }
            int count = BySeat ? CoopSession.SeatCap : heroes;
            int columns = count <= 3 ? 1 : 2;
            int perColumn = (count + columns - 1) / columns;
            float colW = (panelWidth - 0.75f - 0.25f * (columns - 1)) / columns;
            float step = Mathf.Min(2.05f, 5.75f / perColumn);
            float height = MenuButton.Snap(step - 0.25f);
            float top = 2.0f + (2.05f - step) * 0.5f;
            for (int i = 0; i < count; i++)
            {
                int col = i / perColumn, line = i % perColumn;
                float x = -panelWidth * 0.5f + 0.375f + colW * 0.5f + col * (colW + 0.25f);
                Vector2 at = PixelScreen.Middle + panelCenter + new Vector2(x, top - line * step);
                var card = new Card { width = colW, height = height };
                card.body = new MenuButton(root, "", at, colW, height, RowColor(i), 0, order);
                card.remove = new MenuButton(root, "X", at + new Vector2(colW * 0.5f - 0.4375f, height * 0.5f - 0.375f), 0.5625f, 0.5625f, Fx.Rgb(150, 60, 56), 0, order + 2);
                Vector2 local = (Vector2)root.InverseTransformPoint(at);
                card.left = new Vector2(local.x - colW * 0.5f, local.y);
                // The puppet stands at the card's left, feet on its bottom edge.
                var go = new GameObject("Puppet");
                go.transform.SetParent(root, false);
                go.transform.localPosition = new Vector3(MenuButton.Snap(card.left.x + 0.875f), MenuButton.Snap(local.y - height * 0.5f + 0.125f), 0f);
                card.puppet = go.AddComponent<SpriteRenderer>();
                card.puppet.sortingOrder = order + 9;
                card.puppet.material = Fx.SpriteMaterial;
                float textX = card.left.x + 1.875f;
                card.name = CoopLobby.Text(root, "", new Vector2(textX, local.y + height * 0.18f), 1, ComicWord.White);
                card.hero = CoopLobby.Text(root, "", new Vector2(textX, local.y - height * 0.22f), 1, ComicWord.Pale);
                card.tag = CoopLobby.Text(root, "", new Vector2(textX, local.y - height * 0.22f), 1, ComicWord.Pale);
                cards.Add(card);
                rows.Add(card.body);
                removes.Add(card.remove);
            }
        }

        /// <summary>The seat shown on card i, or null (an open seat, or nobody on that hero).</summary>
        public Seat Seat(int i)
        {
            if (BySeat)
            {
                int k = 0;
                foreach (Seat s in CoopSession.Seats)
                {
                    if (s.gone) continue;
                    if (k++ == i) return s;
                }
                return null;
            }
            return CoopSession.SeatOfHero(i);
        }

        /// <summary>The hero card i stands for: the card's hero online; on the couch the seat's hero, -1 when open.</summary>
        int HeroOf(int i)
        {
            if (!BySeat) return i;
            Seat s = Seat(i);
            return s != null ? s.hero : -1;
        }

        Color RowColor(int i)
        {
            int h = HeroOf(i);
            return h >= 0 && h < heroColors.Count ? heroColors[h] : Color.Lerp(Fx.Rgb(90, 80, 120), MenuButton.Night, 0.55f);
        }

        /// <summary>One frame: row = a card clicked (or -1), remove = an X clicked (or -1).</summary>
        public void Run(out int row, out int remove)
        {
            row = MenuInput.Run(rows, ref focusRow, false);
            remove = MenuInput.Run(removes, ref focusRemove, false);
            // The keyboard drives the bottom buttons; these follow the pointer only.
            Vector2 world;
            bool pointer = MenuInput.Pointer(out world);
            if (!pointer || focusRow >= 0 && !rows[focusRow].Contains(world)) focusRow = -1;
            if (!pointer || focusRemove >= 0 && !removes[focusRemove].Contains(world)) focusRemove = -1;
        }

        /// <summary>Puts text with its left edge at x (PixelText centres itself), on whole art pixels.</summary>
        static void LeftAlign(PixelText p, float x, float y)
        {
            if (p == null) return;
            p.transform.localPosition = new Vector3(MenuButton.Snap(x + p.WidthUnits * 0.5f), MenuButton.Snap(y), 0f);
        }

        public void Refresh(string[] shown)
        {
            GameContent content = GameContent.Instance;
            float dt = GameClock.UnscaledDelta;
            clock += Time.unscaledDeltaTime;
            for (int i = 0; i < cards.Count; i++)
            {
                Card card = cards[i];
                Seat s = Seat(i);
                int heroIndex = HeroOf(i);
                HeroDef def = heroIndex >= 0 && content != null && heroIndex < content.heroes.Count ? content.heroes[heroIndex] : null;
                string hero = def != null ? def.displayName.ToUpperInvariant() : heroIndex >= 0 ? "HERO " + (heroIndex + 1) : "";
                if (BySeat && s != null && heroIndex < 0) hero = "PICKING A HERO...";
                string who = s == null ? "OPEN" : s.source == SeatSource.Local && s.name == "PC" ? "THIS PC" : s.name;
                string tag = s == null ? "" : s.source == SeatSource.Bot ? "BOT" : !s.here ? "AWAY" : s.ready || s.source != SeatSource.Phone ? "READY" : "CUSTOMIZING";
                if (s != null && CoopPause.RunActive && s.slot < 0 && s.hero >= 0) tag = "DROPS IN";
                string label = who + "|" + hero + "|" + tag + "|" + (s != null ? s.look : -1);
                if (label != shown[i])
                {
                    if ((shown[i] == null || shown[i].StartsWith("OPEN|")) && s != null && shown[i] != null)
                    {
                        flash[i] = 0.5f;
                        Audio.Play(SfxId.UiConfirm, 0.6f);
                        Particles.Pop(card.body.Home, 14, 4f, Particles.Gold, 1f, 0f);
                    }
                    shown[i] = label;
                    float textX = card.left.x + 1.875f;
                    float y = card.left.y;
                    CoopLobby.SetText(card.name, who);
                    card.name.Color = s == null ? Fx.Rgb(150, 140, 180) : ComicWord.White;
                    bool small = card.height < 1.4f;
                    // A short card has two lines: the name, then the hero (or the tag when it says more than READY).
                    string heroLine = small && tag != "" && tag != "READY" && tag != "BOT" ? tag : hero;
                    CoopLobby.SetText(card.hero, heroLine);
                    card.hero.Color = heroLine == hero && def != null ? Color.Lerp(def.cardColor, Color.white, 0.35f) : ComicWord.Pale;
                    CoopLobby.SetText(card.tag, small ? "" : tag);
                    card.tag.Color = tag == "READY" ? Fx.Rgb(120, 230, 120) : tag == "AWAY" ? Fx.Rgb(255, 120, 90) : tag == "DROPS IN" ? ComicWord.Yellow : Fx.Rgb(180, 170, 210);
                    if (small && heroLine == tag) card.hero.Color = card.tag.Color;
                    LeftAlign(card.name, textX, y + (small ? 0.1875f : 0.375f));
                    LeftAlign(card.hero, textX, y - (small ? 0.25f : 0.0625f));
                    LeftAlign(card.tag, textX, y - 0.5f);
                    // The puppet: the hero's own idle in the player's look.
                    card.frames = null;
                    if (def != null && def.sheet != null)
                    {
                        int scheme = s != null ? Mathf.Clamp(s.look, 0, Mathf.Max(0, (def.sheet.schemes != null ? def.sheet.schemes.Length : 1) - 1)) : 0;
                        var list = new List<Sprite>();
                        for (int f = 0; f < 8; f++)
                        {
                            Sprite sp = def.sheet.GetSprite(scheme, "idle", f);
                            if (sp == null) break;
                            list.Add(sp);
                        }
                        card.frames = list.Count > 0 ? list.ToArray() : null;
                    }
                }
                // Idle at the game's low frame rate (Juice 1), every puppet a little out of step.
                if (card.frames != null)
                {
                    Sprite want = card.frames[(int)((clock + i * 0.13f) * 4f) % card.frames.Length];
                    if (card.puppet.sprite != want) card.puppet.sprite = want;
                    card.puppet.enabled = true;
                }
                else card.puppet.enabled = false;
                if (flash[i] > 0f) flash[i] -= dt;
                Color rest = RowColor(i);
                card.body.Color = flash[i] > 0f ? Color.Lerp(rest, MenuButton.Rim, flash[i] * 2f) : s == null ? Color.Lerp(rest, MenuButton.Night, 0.5f) : rest;
                card.remove.SetVisible(s != null && AllowRemove);
            }
        }

        public void Destroy()
        {
            foreach (Card c in cards)
            {
                c.body.Destroy();
                c.remove.Destroy();
                if (c.puppet != null) Object.Destroy(c.puppet.gameObject);
                if (c.name != null) Object.Destroy(c.name.gameObject);
                if (c.hero != null) Object.Destroy(c.hero.gameObject);
                if (c.tag != null) Object.Destroy(c.tag.gameObject);
            }
            cards.Clear();
            rows.Clear();
            removes.Clear();
        }
    }

    /// <summary>The Steam code registers itself here when it is compiled in (DD_STEAM), so the menu can offer it.</summary>
    public static class CoopNetFactory
    {
        /// <summary>Runs the online lobby; calls done(true) when the run starts with CoopSession.Net set.</summary>
        public static System.Func<System.Action<bool>, IEnumerator> Create;
    }
}
