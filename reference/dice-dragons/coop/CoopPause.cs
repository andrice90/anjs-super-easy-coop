using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
#if UNITY_STANDALONE || UNITY_EDITOR
using DiceDragons.Couch;
#endif

namespace DiceDragons
{
    /// <summary>
    /// The pause menu, solo and couch co-op (Andrew, Nov 13: the party leader's phone has every control, and every
    /// pause menu has MAIN MENU and QUIT). Esc on the TV, or the captain's phone, pauses the run: GameClock stands
    /// still (so do scaled time and the sound), and taps are dropped. The panel says PAUSED and has RESUME, SETTINGS
    /// (Nov 14: music, sound, display), LOBBY on the couch (Nov 14: add or remove bots and players mid-run; new phones
    /// can scan in and drop in), MAIN MENU and QUIT GAME (no QUIT on the web). The captain's phone has the same list.
    /// Online play doesn't pause (every PC would have to agree). Juice 1.
    /// </summary>
    public sealed class CoopPause : MonoBehaviour
    {
        enum Pick { Resume, Settings, Lobby, MainMenu, Quit }

        static CoopPause instance;
        Transform overlay;
        readonly List<MenuButton> buttons = new List<MenuButton>();
        readonly List<Pick> picks = new List<Pick>();
        int focus;
        PauseLobby lobby;

        /// <summary>GameFlow: a run is on (after the menus, until its end), so Esc may pause it.</summary>
        public static bool RunActive;

        public static void Ensure()
        {
            if (instance != null) return;
            var go = new GameObject("PauseMenu");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<CoopPause>();
        }

        public static bool Paused { get { return GameClock.Paused; } }

        public static bool CanPause
        {
            get
            {
                if (!RunActive) return false;
                if (CoopSession.Mode == CoopMode.Steam) return false;
                return CoopSession.Mode == CoopMode.Solo || CoopSession.Phase == "run" || CoopSession.Phase == "fight";
            }
        }

        /// <summary>The pause menu's LOBBY is open (the TV shows the band mid-run).</summary>
        public static bool LobbyOpen { get { return instance != null && instance.lobby != null; } }

        public static void Set(bool on)
        {
            Ensure();
            if (on && !CanPause) return;
            if (GameClock.Paused == on) return;
            GameClock.Paused = on;
            if (!on)
            {
                if (SettingsMenu.IsOpen) SettingsMenu.Close();
                instance.CloseLobby();
            }
            HideHud(on);
            instance.ShowOverlay(on);
        }

        /// <summary>
        /// The HUD is a screen-space overlay canvas, drawn over everything including the crisp layer the pause menus are
        /// on (Andrew saw the turn dice and the dice tray over the pause lobby): it's hidden while the game is paused.
        /// </summary>
        static void HideHud(bool hide)
        {
            PixelScreen screen = PixelScreen.Instance;
            if (screen == null || screen.HudCanvas == null) return;
            CanvasGroup group = screen.HudCanvas.GetComponent<CanvasGroup>();
            if (group == null) group = screen.HudCanvas.gameObject.AddComponent<CanvasGroup>();
            group.alpha = hide ? 0f : 1f;
            group.blocksRaycasts = !hide;
        }

        /// <summary>MAIN MENU from the pause (the TV's button, or the captain's phone).</summary>
        public static void ToMainMenu()
        {
            Set(false);
            RunActive = false;
            GameMenus.ToMainMenu();
        }

        void Update()
        {
            Keyboard kb = Keyboard.current;
            bool esc = kb != null && kb.escapeKey.wasPressedThisFrame;
            if (!GameClock.Paused)
            {
                if (esc && CanPause && !SettingsMenu.IsOpen)
                {
                    Set(true);
                    HudAudio.MenuPress();
                }
                return;
            }
            // Back in the menus: never stay paused.
            if (!CanPause)
            {
                Set(false);
                return;
            }
            // SETTINGS owns the keys and the pointer while it is open (it closes itself on Esc / BACK).
            if (SettingsMenu.IsOpen) return;
            if (lobby != null)
            {
                if (esc || lobby.Run())
                {
                    CloseLobby();
                    ShowOverlay(true);
                }
                return;
            }
            if (esc)
            {
                Set(false);
                return;
            }
            int pressed = MenuInput.Run(buttons, ref focus);
            if (pressed < 0 || pressed >= picks.Count) return;
            switch (picks[pressed])
            {
                case Pick.Resume:
                    Set(false);
                    break;
                case Pick.Settings:
                    ShowOverlay(false);
                    SettingsMenu.Open(320, () => { if (GameClock.Paused) ShowOverlay(true); });
                    break;
                case Pick.Lobby:
                    ShowOverlay(false);
                    lobby = new PauseLobby();
                    break;
                case Pick.MainMenu:
                    ToMainMenu();
                    break;
                case Pick.Quit:
                    GameMenus.Quit();
                    break;
            }
        }

        void CloseLobby()
        {
            if (lobby == null) return;
            lobby.Destroy();
            lobby = null;
        }

        void ShowOverlay(bool on)
        {
            foreach (MenuButton b in buttons) b.Destroy();
            buttons.Clear();
            picks.Clear();
            if (overlay != null) Destroy(overlay.gameObject);
            overlay = null;
            if (!on) return;
            overlay = new GameObject("Paused").transform;
            Vector2 mid = PixelScreen.Middle;
            SpriteRenderer veil = Fx.Quad(new Color(0.04f, 0.02f, 0.09f, 0.7f), mid, new Vector2(Stage.CoverWidth, PixelScreen.WorldHeight + 4f), 300);
            veil.transform.SetParent(overlay, true);
            var box = new GameObject("Box").transform;
            box.SetParent(overlay, false);
            box.position = mid;
            var list = new List<KeyValuePair<Pick, string>>
            {
                new KeyValuePair<Pick, string>(Pick.Resume, "RESUME"),
                new KeyValuePair<Pick, string>(Pick.Settings, "SETTINGS"),
            };
            if (CoopSession.Mode == CoopMode.Couch) list.Add(new KeyValuePair<Pick, string>(Pick.Lobby, "LOBBY"));
            list.Add(new KeyValuePair<Pick, string>(Pick.MainMenu, "MAIN MENU"));
            if (GameMenus.CanQuit) list.Add(new KeyValuePair<Pick, string>(Pick.Quit, "QUIT GAME"));
            Color[] colors = { Fx.Rgb(54, 150, 76), Fx.Rgb(120, 86, 170), Fx.Rgb(206, 140, 30), Fx.Rgb(52, 112, 196), Fx.Rgb(150, 60, 56) };
            float height = 2.5f + list.Count * 1.4375f;
            MenuPanel.Create(box, "", mid + new Vector2(0f, 0.25f), new Vector2(8f, height), 301);
            PixelText title = PixelText.Create("PAUSED", mid, 2, ComicWord.Yellow, 310, box);
            title.transform.localPosition = new Vector3(0f, MenuButton.Snap(0.25f + height * 0.5f - 1.1f), 0f);
            foreach (KeyValuePair<Pick, string> item in list)
            {
                buttons.Add(new MenuButton(box, item.Value, mid, 6f, 1.125f, colors[(int)item.Key], buttons.Count + 1, 303));
                picks.Add(item.Key);
            }
            GameMenus.LayoutColumn(buttons, mid + new Vector2(0f, -0.4f), 0.3125f);
            focus = 0;
            float k = PixelScreen.MenuScale(0.85f, 9f, height + 0.5f);
            box.localScale = new Vector3(k, k, 1f);
            PixelScreen.MakeCrisp(overlay.gameObject);
        }
    }

    /// <summary>
    /// The pause menu's LOBBY (Andrew, Nov 14): THE BAND mid-run with the join code, so the captain can add or remove
    /// bots and players while the game is paused, and a new phone can scan in. Players added here drop in (a divine
    /// beam) at the next turn break after RESUME; players removed ascend out. Juice 1-3 like the couch lobby.
    /// </summary>
    sealed class PauseLobby
    {
        readonly List<GameObject> made = new List<GameObject>();
        readonly List<MenuButton> buttons = new List<MenuButton>();
        readonly BandSlots slots;
        readonly string[] shown = new string[CoopSession.MaxSeats];
        readonly PixelText address;
        int focus = 1;
        int qrVersion = -1;
        readonly SpriteRenderer qr;

        public PauseLobby()
        {
            Transform root = CoopLobby.Screen(made, 0.75f);
            CoopLobby.Text(root, "LOBBY", new Vector2(0f, 5.0f), 2, ComicWord.Yellow);
            CoopLobby.Text(root, "ADD OR REMOVE PLAYERS: THEY DROP IN AFTER RESUME", new Vector2(0f, 4.3f), 1, ComicWord.Pale);
            Vector2 left = new Vector2(-6.3f, 0.15f);
            MenuPanel.Create(root, "JOIN", PixelScreen.Middle + left, new Vector2(5.9f, 7.0f), CoopLobby.Order + 2);
#if UNITY_STANDALONE || UNITY_EDITOR
            CouchDirector couch = CouchDirector.Instance;
            if (couch != null)
            {
                var go = new GameObject("Join QR");
                go.transform.SetParent(root, false);
                go.transform.position = PixelScreen.Middle + left + new Vector2(0f, 0.9375f);
                qr = go.AddComponent<SpriteRenderer>();
                qr.sortingOrder = CoopLobby.Order + 10;
            }
#endif
            address = CoopLobby.Text(root, "", left + new Vector2(0f, -1.75f), 1, ComicWord.Yellow);
            Vector2 right = new Vector2(3.05f, 0.15f);
            MenuPanel.Create(root, "THE BAND", PixelScreen.Middle + right, new Vector2(12.3f, 7.0f), CoopLobby.Order + 2);
            slots = new BandSlots(root, right, CoopLobby.Order + 4, 12.3f);
            buttons.Add(new MenuButton(root, "ADD BOT", PixelScreen.Middle, 4.25f, 1.125f, Fx.Rgb(120, 86, 170), 1, CoopLobby.Order + 4));
            buttons.Add(new MenuButton(root, "BACK", PixelScreen.Middle, 4.25f, 1.125f, Fx.Rgb(150, 60, 56), 2, CoopLobby.Order + 4));
            MenuButton.LayoutRow(buttons, PixelScreen.Middle + new Vector2(0f, -4.3125f), 0.375f);
            CoopLobby.Finish(root);
        }

        /// <summary>One frame. True when BACK was pressed.</summary>
        public bool Run()
        {
            buttons[0].Enabled = CoopLobby.CanAddBot();
            int pressed = MenuInput.Run(buttons, ref focus);
            if (pressed == 0) CoopLobby.AddBot();
            if (pressed == 1) return true;
            int row, remove;
            slots.Run(out row, out remove);
            if (row >= 0) CoopLobby.ClickRow(slots.Seat(row));
            if (remove >= 0) CoopLobby.RemoveSeat(slots.Seat(remove));
#if UNITY_STANDALONE || UNITY_EDITOR
            CouchDirector couch = CouchDirector.Instance;
            if (couch != null && qr != null && couch.QrVersion != qrVersion && couch.Qr != null)
            {
                qrVersion = couch.QrVersion;
                Texture2D tex = couch.Qr;
                qr.sprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), tex.width / 3.5f);
            }
            if (couch != null) CoopLobby.SetText(address, couch.Address.ToUpperInvariant());
#endif
            slots.Refresh(shown);
            return false;
        }

        public void Destroy()
        {
            slots.Destroy();
            foreach (MenuButton b in buttons) b.Destroy();
            foreach (GameObject g in made) if (g != null) Object.Destroy(g);
        }
    }
}
