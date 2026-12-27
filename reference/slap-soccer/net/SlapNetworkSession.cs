using System.Collections.Generic;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;
using UnityEngine.InputSystem;
using Color = UnityEngine.Color;

namespace SlapSoccer.Net
{
    /// <summary>
    /// Menu flow and connection management for the Match scene (IMGUI, zero setup):
    ///   Main menu  -> PLAY (bot match, host Steam lobby, customize, settings, quit) | FRIENDS (friends' open lobbies, auto-refreshing)
    ///   Lobby      -> teams on the left; on the right the host's match settings, or everyone else's blob
    ///   In match   -> Esc menu (leave, host: end match); unassigned late joiners pick a team
    /// Steam uses FacepunchTransport (relay). A bot match hosts over UnityTransport on loopback only, so it needs no
    /// Steam and reuses the whole online flow. LAN and the offline puppet practice only show in developer mode.
    /// </summary>
    [DefaultExecutionOrder(100)]
    public class SlapNetworkSession : MonoBehaviour
    {
        public static string LocalPlayerName = "Player";
        /// <summary>A full-screen menu is showing; HUD and world labels hide.</summary>
        public static bool MenuOpen { get; private set; } = true;
        /// <summary>True while a session exists and its menu covers the screen (offline Phase0 has no session).</summary>
        public static bool HideWorldUI => instance != null && MenuOpen;
        /// <summary>This session is the local-only BOT MATCH: one human, nobody else can join.</summary>
        public static bool IsBotMatch => instance != null && instance.botMatch;
        /// <summary>This session is a COUCH COOP: players join from phones and this PC is the TV.</summary>
        public static bool IsCouch => instance != null && instance.couch;
        static SlapNetworkSession instance;

        [Header("References")]
        public NetworkManager Network;
        public UnityTransport LanTransport;
        public FacepunchTransport SteamTransport;
        public LobbyManager Lobby;
        [Tooltip("Networked character (NetworkObject); registered as a network prefab.")]
        public GameObject NetCharacterPrefab;
        [Tooltip("Plain character for offline practice.")]
        public GameObject OfflineCharacterPrefab;
        public IsoCameraFollow CameraFollow;
        [Tooltip("Main menu title art; falls back to the bouncy SLAP SOCCER text when empty.")]
        public Texture2D Logo;

        [Header("Audio")]
        [Tooltip("Loops on the menu screens (main menu, connecting, lobby), crossfading its end into its start; fades out in matches and practice.")]
        public AudioClip MenuMusic;
        [Range(0f, 1f)] public float MenuMusicVolume = 0.8f;
        [Tooltip("Seconds the end of the menu track overlaps its start.")]
        public float MenuMusicCrossfade = 4f;
        public float MusicFadeSeconds = 1f;
        [Tooltip("Match track; starts with the kickoff intro so its beat drop lands on GO leaving the screen (6 s).")]
        public AudioClip MatchMusic;
        [Tooltip("Result screen: played once for the winning team (and the bench).")]
        public AudioClip WinClip;
        [Range(0f, 1f)] public float WinCheerVolume = 0.4f;
        [Tooltip("Seconds the cheer takes to swell in and to die away. It's a short clip (4.2 s), so these nearly meet in the middle.")]
        public float WinCheerFadeIn = 0.8f, WinCheerFadeOut = 2.2f;
        [Tooltip("Result screen: played once for the losing team.")]
        public AudioClip LoseClip;
        [Range(0f, 1f)] public float MatchMusicVolume = 0.8f;
        [Tooltip("Calm loop under the result screen and its highlight reel (replaces the menu music there).")]
        public AudioClip EndMusic;
        [Range(0f, 1f)] public float EndMusicVolume = 0.7f;
        [Tooltip("Seconds into the result screen before the end music fades in (the cheer / boo plays first).")]
        public float EndMusicDelay = 1.5f;

        [Header("LAN")]
        public string LanAddress = "127.0.0.1";
        public ushort LanPort = 7777;

        enum MenuScreen { Main, Joining, Practice }
        MenuScreen screen = MenuScreen.Main;
        string status = "";
        bool showMenu;
        bool settingsOpen;
        bool howToOpen;
        /// <summary>The menus' HOW TO PLAY: when it opened, and when GOT IT sent its cards away (below 0 while they stay).</summary>
        float howToAt = -1f, howToClosingAt = -1f;
        bool customizeOpen;
        bool eventsOpen;
        bool inviteOpen;
        bool rematchOpen;
        bool mapPickerOpen;
        bool openingLobby;         // hosting, and the Steam lobby is still being created
        bool frequencyListOpen;
        bool botMatch;             // this session is the local-only BOT MATCH host
        bool couch;                // this session is a COUCH COOP
        bool couchSettingsOpen;
        bool devMenuOpen;
        (ShowdownMode mode, bool watch)? devPhoneTest; // waiting for a phone to join
        int connectToken;          // bumped by CANCEL: async host/join steps that finish late give up
        bool everConnected;        // distinguishes "couldn't reach host" from "lost connection"
        bool droppedOut;           // lost the host: the page is closing over what's left of the match, the menu held back until it's up
        bool hostClosing;          // the host said it's closing the session: we leave under the page, whatever the disconnect does
        string noticeTitle, noticeBody;
        Steamworks.SteamId? invitePrompt;
        GamePhase lastPhase = GamePhase.Lobby;
        int endTarget;
        string lastStatus;
        float statusAt;
        readonly Dictionary<string, float> armed = new Dictionary<string, float>();
        const string SeenHowToKey = "slap.seenHowTo";
        readonly List<GameObject> practiceObjects = new List<GameObject>();

        CrossfadeLoop menuLoop;
        float menuMusicLevel;
        AudioSource matchMusic;
        double playedIntro = -2;
        AudioSource resultSfx;
        bool resultPlayed, resultCheer;
        bool wasListening;
        float startWatchUntil, slowestStartFrame;
        AudioSource endMusic;
        bool endCrossfade;         // the result screen arrived under a ScreenTransition: its sound comes in as the old music goes out
        AudioSource matchMusicNext;
        double matchLoopAt = -1;
        float musicSyncAt;
        float endedAt;

        SteamSession Steam => SteamSession.Instance;

        void Awake() => instance = this;

        void Start()
        {
            LocalPlayerName = Steam != null && Steam.IsAvailable ? Steam.LocalPersonaName : "Player-" + Random.Range(100, 999);
            if (NetCharacterPrefab != null && !Network.NetworkConfig.Prefabs.Contains(NetCharacterPrefab))
                Network.AddNetworkPrefab(NetCharacterPrefab);
            Network.OnClientDisconnectCallback += OnClientDisconnect;
            Network.OnClientConnectedCallback += id =>
            {
                if (id != Network.LocalClientId) return;
                everConnected = true;
                if (!Network.IsServer) status = ""; // the "connecting" toast's job is done
            };
            // Keep NGO batches under Steam's MTU so unreliable deltas don't fragment. The setter needs NGO's
            // message system, which only exists once a session starts (setting it here threw and killed Start).
            Network.OnServerStarted += ApplyMtu;
            Network.OnClientStarted += ApplyMtu;
            SlapGraphics.ApplyAll();
            StartupVideo.PlayIfDue();
            // What the first press of BOT MATCH, HOST or COUCH COOP would otherwise stall on.
            if (EndMusic != null) EndMusic.LoadAudioData();
            var showdown = FindAnyObjectByType<UltimateSlapper>();
            if (showdown != null) showdown.LoadTracks();
            if (MapDirector.Instance != null) StartCoroutine(MapDirector.Instance.Prewarm());
            // Only the editor can have other scenes open next to this one, each bringing a camera with a listener. Keep
            // the gameplay camera's. (Not a scene check: NetworkManager's object lives in DontDestroyOnLoad, not in Match.)
            if (CameraFollow != null)
                foreach (var listener in FindObjectsByType<AudioListener>(FindObjectsSortMode.None))
                    if (listener.gameObject != CameraFollow.gameObject) listener.enabled = false;
            if (MenuMusic != null)
            {
                menuLoop = new CrossfadeLoop(gameObject, MenuMusic, MenuMusicCrossfade);
                menuMusicLevel = StartupVideo.Playing ? 0f : MenuMusicVolume; // fades in after the video
            }
            if (Steam != null) Steam.StatusChanged += s => status = s;
        }

        // NGO throws in NetworkSceneManager.Dispose if the NetworkManager is destroyed while listening
        // (play-mode exit / quit). Shut it down first.
        void OnApplicationQuit() => NetworkShutdown.TryShutdown();

        void OnDestroy()
        {
            NetworkShutdown.TryShutdown();
            NetAuthority.ClearPause();
            if (instance == this) instance = null;
            if (Network != null) Network.OnClientDisconnectCallback -= OnClientDisconnect;
        }

        void Update()
        {
            MenuOpen = settingsOpen || howToOpen || customizeOpen || eventsOpen || mapPickerOpen || couchSettingsOpen || inviteOpen || rematchOpen || noticeTitle != null || invitePrompt.HasValue ||
                       (screen == MenuScreen.Practice && showMenu) ||
                       screen != MenuScreen.Practice &&
                       (!Network.IsListening || Lobby == null || !Lobby.IsSpawned || !InMatch(Lobby.Phase.Value) || showMenu);
            UpdateDevPhoneTest();
            LogSessionStartHitches();
            if (!howToOpen) howToAt = howToClosingAt = -1f;
            bool inGame = Network.IsListening && Lobby != null && Lobby.IsSpawned;
            var phase = inGame ? Lobby.Phase.Value : droppedOut ? lastPhase : GamePhase.Lobby; // the old screen's music plays on under the page
            if (phase != lastPhase)
            {
                showMenu = false; // a stale Esc never carries into the next phase
                rematchOpen = mapPickerOpen = couchSettingsOpen = false;
                if (phase == GamePhase.Ended) { endTarget = Lobby.GoalTarget.Value; endedAt = Time.unscaledTime; endCrossfade = ScreenTransition.Active; }
                lastPhase = phase;
            }
            // Only a BOT MATCH stops the game for its pause menu: with other people in the session, it plays on.
            NetAuthority.SetPaused(botMatch && inGame && showMenu);
            UpdateCursorConfinement(phase);
            UpdateMusic(phase == GamePhase.Ended);
            UpdateMatchMusic();
            UpdateEndMusic(phase == GamePhase.Ended);

            var kb = Keyboard.current;
            if (kb != null && kb.escapeKey.wasPressedThisFrame && !ScreenTransition.Active)
            {
                if (devMenuOpen) devMenuOpen = false;
                else if (settingsOpen) settingsOpen = false;
                else if (howToOpen) howToOpen = false;
                else if (customizeOpen) customizeOpen = false;
                else if (eventsOpen) eventsOpen = false;
                else if (mapPickerOpen) mapPickerOpen = false;
                else if (couchSettingsOpen) couchSettingsOpen = false;
                else if (inviteOpen) inviteOpen = false;
                else if (rematchOpen) rematchOpen = false;
                else if (noticeTitle != null) noticeTitle = null;
                else if (screen == MenuScreen.Practice) showMenu = !showMenu;
                else if (inGame && (InMatch(phase) || phase == GamePhase.TeamVote || phase == GamePhase.HowTo)) showMenu = !showMenu; // lobby / result screens are already menus
            }

            // Accepted Steam invite (overlay or cold start +connect_lobby).
            if (Steam != null && Steam.PendingJoinLobbyId.HasValue)
            {
                var id = Steam.PendingJoinLobbyId.Value;
                Steam.PendingJoinLobbyId = null;
                if (!Network.IsListening && screen == MenuScreen.Main) JoinSteam(id);
                else invitePrompt = id; // busy (practice / another lobby): ask first
            }

            // Spectating (bench / waiting for a slot): follow the ball instead of staring at midfield.
            if (!couch && CameraFollow != null && CameraFollow.Target == null && inGame && phase == GamePhase.Playing && SoccerBall.Instance != null)
                CameraFollow.Target = SoccerBall.Instance.transform;
        }

        /// <summary>Player.log: the slowest frame around a session's start (the press itself included), so a stall there can be measured in a real build.</summary>
        void LogSessionStartHitches()
        {
            if (Network.IsListening && !wasListening)
            {
                startWatchUntil = Time.unscaledTime + 3f;
                slowestStartFrame = 0f;
            }
            wasListening = Network.IsListening;
            if (startWatchUntil <= 0f) return;
            slowestStartFrame = Mathf.Max(slowestStartFrame, Time.unscaledDeltaTime);
            if (Time.unscaledTime < startWatchUntil) return;
            startWatchUntil = 0f;
            Debug.Log($"[SlapSoccer] Session start: slowest frame {slowestStartFrame * 1000f:0} ms");
        }

        /// <summary>
        /// The mouse is the controller, so during play the cursor stays inside the game window (a click on another
        /// monitor would lose focus mid-match, in any window mode). Menus let it go; so does Unity when the game loses focus.
        /// The showdown's Locked turn takes priority.
        /// </summary>
        void UpdateCursorConfinement(GamePhase phase)
        {
            bool playing = !couch && !MenuOpen && (screen == MenuScreen.Practice || InMatch(phase)); // in a couch session the phones are the controllers
            if (Cursor.lockState == CursorLockMode.Locked) return;
            var want = playing && Application.isFocused ? CursorLockMode.Confined : CursorLockMode.None;
            if (Cursor.lockState != want) Cursor.lockState = want;
        }

        /// <summary>Starts the match track at the intro's shared start time; fades it out off the pitch.</summary>
        void UpdateMatchMusic()
        {
            var map = MapDirector.Active;
            var clip = map != null && map.MatchMusic != null ? map.MatchMusic : MatchMusic;
            if (clip == null) return;
            float baseVolume = map != null && map.MatchMusic != null ? map.MatchMusicVolume : MatchMusicVolume;
            float loopEnd = map != null && map.MatchMusic != null ? map.LoopEnd : 0f;
            float loopStart = loopEnd > 0f ? map.LoopStart : 0f;
            if (matchMusic == null)
            {
                matchMusic = NewMatchSource();
                matchMusicNext = NewMatchSource();
            }
            var match = MatchManager.Instance;
            bool inGame = Network.IsListening && Lobby != null && Lobby.IsSpawned;
            bool showdown = inGame && Lobby.Phase.Value == GamePhase.Showdown;
            // It plays on through the showdown's pre-roll and the transition, then cross-fades as the minigame opens.
            bool playing = screen == MenuScreen.Practice || (inGame && Lobby.Phase.Value == GamePhase.Playing) ||
                           (showdown && UltimateSlapper.Instance != null && UltimateSlapper.Instance.Elapsed < 0f) ||
                           (droppedOut && matchMusic.isPlaying);
            double intro = match != null ? match.IntroStart : -1;
            if (matchMusic.clip != clip && !matchMusic.isPlaying) matchMusic.clip = matchMusicNext.clip = clip;
            matchMusic.loop = loopEnd <= 0f;
            float start = map != null && map.MatchMusic != null ? map.MusicStart : 0f;
            if (playing && intro >= 0 && intro != playedIntro)
            {
                // Align playback with the shared clock (late joiners / lag land on the right beat).
                playedIntro = intro;
                double offset = NetAuthority.Now - intro;
                matchMusic.Stop();
                matchMusicNext.Stop();
                matchLoopAt = -1;
                if (offset < 0) { matchMusic.time = start; matchMusic.PlayScheduled(AudioSettings.dspTime - offset); }
                else
                {
                    double at = start + offset;
                    if (loopEnd > loopStart && at >= loopEnd) at = loopStart + (at - loopStart) % (loopEnd - loopStart);
                    matchMusic.time = (float)(at % clip.length);
                    matchMusic.Play();
                }
            }
            else if (playing && screen == MenuScreen.Practice && !matchMusic.isPlaying) matchMusic.Play();
            // A map's tour is cut to its track: if a hitch or a late start has pulled them apart, put the track back.
            if (playing && map != null && map.HasIntroShots && intro >= 0 && matchMusic.isPlaying && Time.unscaledTime >= musicSyncAt)
            {
                float since = (float)(NetAuthority.Now - intro);
                if (since > 0f && since < map.IntroGoAt && Mathf.Abs(matchMusic.time - (start + since)) > 0.1f)
                {
                    matchMusic.time = start + since;
                    musicSyncAt = Time.unscaledTime + 0.5f;
                }
            }
            UpdateMatchLoop(loopStart, loopEnd);
            float target = playing && !settingsOpen && !showMenu ? baseVolume * Mix.Music : 0f;
            if (!playing && matchMusic.volume <= 0.001f && matchMusic.isPlaying) { matchMusic.Stop(); matchMusicNext.Stop(); matchLoopAt = -1; playedIntro = -2; }
            if (playing && matchMusic.isPlaying && matchMusic.volume < 0.001f && target > 0f) matchMusic.volume = target; // start at full, beat-aligned
            matchMusic.volume = Mathf.MoveTowards(matchMusic.volume, target, baseVolume / (showdown ? ScreenTransition.CrossfadeSeconds : Mathf.Max(0.01f, MusicFadeSeconds)) * Time.unscaledDeltaTime);
            // A cut into the middle of a track eases in over its first moments.
            float fadeIn = map != null && map.MatchMusic != null ? map.MusicFadeIn : 0f;
            if (playing && !droppedOut && fadeIn > 0f && intro >= 0)
            {
                float since = (float)(NetAuthority.Now - intro);
                if (since < fadeIn) matchMusic.volume = target * Mathf.Clamp01(since / fadeIn);
            }
            matchMusicNext.volume = matchMusic.volume;
        }

        AudioSource NewMatchSource()
        {
            var s = gameObject.AddComponent<AudioSource>();
            s.loop = false;
            s.playOnAwake = false;
            s.spatialBlend = 0f;
            return s;
        }

        /// <summary>
        /// A track with a loop region: a second source is cued a moment ahead to take over on the exact sample, since
        /// setting AudioSource.time from a frame would land a little late and throw the beat off.
        /// </summary>
        void UpdateMatchLoop(float loopStart, float loopEnd)
        {
            if (loopEnd <= loopStart) return;
            double dsp = AudioSettings.dspTime;
            // The swap first, without waiting on the old source: it ends on the loop's sample, so by the frame the swap's due it
            // usually reads as stopped, and a swap behind that check never came (the next loop was never cued).
            if (matchLoopAt >= 0 && dsp >= matchLoopAt)
            {
                (matchMusic, matchMusicNext) = (matchMusicNext, matchMusic);
                matchLoopAt = -1;
            }
            if (!matchMusic.isPlaying) return;
            if (matchLoopAt < 0 && matchMusic.time >= loopEnd - 1f && matchMusic.time < loopEnd)
            {
                matchLoopAt = dsp + (loopEnd - matchMusic.time);
                matchMusicNext.time = loopStart;
                matchMusicNext.PlayScheduled(matchLoopAt);
                matchMusic.SetScheduledEndTime(matchLoopAt);
            }
        }

        /// <summary>On the pitch or in the ULTIMATE SLAPPER showdown: no full-screen menu unless Esc opens one.</summary>
        static bool InMatch(GamePhase phase) => phase == GamePhase.Playing || phase == GamePhase.Showdown;

        /// <summary>Esc during ULTIMATE SLAPPER or the team vote: settings, host can skip ahead, anyone can leave.</summary>
        void DrawShowdownMenu()
        {
            float cx = SlapUI.Width / 2f, cy = SlapUI.Height / 2f;
            SlapUI.PopupBackdrop();
            bool vote = Lobby.Phase.Value == GamePhase.TeamVote;
            bool howTo = Lobby.Phase.Value == GamePhase.HowTo;
            // SLAP SCHOOL waits for everyone: the host's way past it is START ANYWAY, once it's allowed.
            bool skip = Network.IsServer && (!howTo || (HowToPlay.Instance != null && HowToPlay.Instance.CanForce));
            const float bh = 76f, step = 96f, top = 64f, noteH = 36f;
            float pad = SlapUI.CardPad;
            int rows = 2 + (skip ? 1 : 0);
            float h = top + rows * step + noteH + pad;
            var card = new Rect(cx - 300, SlapUI.CenteredCardY(h), 600, h);
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 200, card.y - 40, 400, 84), "MENU", SlapUI.Sun, -2f, 48);
            float bx = card.x + pad, bw = card.width - pad * 2f, y = card.y + top;
            if (SlapUI.Button(new Rect(bx, y, bw, bh), "SETTINGS", SlapUI.Teal, 30)) settingsOpen = true;
            y += step;
            if (Network.IsServer)
            {
                if (skip && SlapUI.Button(new Rect(bx, y, bw, bh), howTo ? "START ANYWAY" : vote ? "SKIP TO KICK-OFF" : "SKIP TO RESULTS", SlapUI.Sun, 30))
                {
                    if (howTo) HowToPlay.Instance.ServerForce();
                    else if (vote) TeamNaming.Instance.Skip();
                    else Lobby.FinishShowdown();
                    showMenu = false;
                }
                if (skip) y += step;
                if (ConfirmButton(new Rect(bx, y, bw, bh), "MAIN MENU", SlapUI.Tomato, 28)) LeaveSession();
            }
            else if (ConfirmButton(new Rect(bx, y, bw, bh), "LEAVE", SlapUI.Tomato, 28)) LeaveSession();
            SlapUI.Text(new Rect(card.x, card.yMax - pad - noteH, card.width, noteH), howTo ? "ESC  back to school" : vote ? "ESC  back to the vote" : "ESC  back to the slapping", 20, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
        }

        void ApplyMtu()
        {
            try { Network.MaximumTransmissionUnitSize = 1100; }
            catch (System.Exception e) { Debug.LogWarning("[SlapSoccer] MTU: " + e.Message); }
        }

        /// <summary>Result screen: the calm track loops under the highlights; it fades out when the screen goes.</summary>
        void UpdateEndMusic(bool ended)
        {
            var map = MapDirector.Active;
            var clip = map != null && map.EndMusic != null ? map.EndMusic : EndMusic;
            if (clip == null) return;
            float volume = map != null && map.EndMusic != null ? map.EndMusicVolume : EndMusicVolume;
            if (endMusic == null)
            {
                endMusic = gameObject.AddComponent<AudioSource>();
                endMusic.loop = true;
                endMusic.playOnAwake = false;
                endMusic.spatialBlend = 0f;
                endMusic.volume = 0f;
            }
            if (endMusic.clip != clip && !endMusic.isPlaying) endMusic.clip = clip;
            bool on = ended && (endCrossfade || Time.unscaledTime - endedAt >= EndMusicDelay);
            if (on && !endMusic.isPlaying && clip.loadState != AudioDataLoadState.Loading) { endMusic.time = 0f; endMusic.Play(); }
            float target = on ? volume * Mix.Music : 0f;
            // Slow fade in, quicker fade out (the next kick-off's music is on its way).
            float rate = volume / (on ? (endCrossfade ? ScreenTransition.CrossfadeSeconds : 2.5f) : Mathf.Max(0.01f, MusicFadeSeconds));
            // The cheer or boo comes in with it.
            if (resultSfx != null) resultSfx.volume = ResultLevel() * (endCrossfade && ended ? Mathf.Clamp01((Time.unscaledTime - endedAt) / ScreenTransition.CrossfadeSeconds) : 1f);
            endMusic.volume = Mathf.MoveTowards(endMusic.volume, target, rate * Time.unscaledDeltaTime);
            if (!on && endMusic.isPlaying && endMusic.volume <= 0.001f) endMusic.Stop();
        }

        void UpdateMusic(bool ended)
        {
            if (menuLoop == null) return;
            // A showdown keeps its own music under the pause menu.
            float target = MenuOpen && !ended && !droppedOut && !StartupVideo.Playing && !UltimateSlapper.Running ? MenuMusicVolume * Mix.Music : 0f;
            float step = MenuMusicVolume / Mathf.Max(0.01f, MusicFadeSeconds) * Time.unscaledDeltaTime;
            menuMusicLevel = Mathf.MoveTowards(menuMusicLevel, target, step);
            menuLoop.Tick(menuMusicLevel);
        }

        // ---------- Connection ----------

        /// <summary>Straight to the lobby screen; the Steam lobby opens behind it, with a toast.</summary>
        public void HostSteam()
        {
            if (Steam == null || !Steam.EnsureInitialized()) { status = "Steam not available (is Steam running?)."; return; }
            Network.NetworkConfig.NetworkTransport = SteamTransport;
            NetworkShutdown.ResetForNewSession();
            if (!Network.StartHost()) { status = "StartHost failed."; return; }
            OpenSteamLobby();
        }

        async void OpenSteamLobby()
        {
            openingLobby = true;
            int token = ++connectToken;
            bool created = await Steam.CreateHostLobbyAsync();
            if (token != connectToken) { if (created) Steam.LeaveLobby(); return; } // left while waiting
            openingLobby = false;
            if (created) return;
            Leave();
            ShowNotice("COULDN'T HOST", "Steam wouldn't open a lobby. Check that you're online and try again.");
        }

        async void JoinSteam(Steamworks.SteamId lobbyId)
        {
            if (Steam == null || !Steam.EnsureInitialized()) { status = "Steam not available."; return; }
            screen = MenuScreen.Joining;
            int token = ++connectToken;
            everConnected = false;
            bool joined = await Steam.JoinLobbyAsync(lobbyId);
            if (token != connectToken) { if (joined) Steam.LeaveLobby(); return; } // cancelled while waiting
            if (!joined) { screen = MenuScreen.Main; ShowNotice("COULDN'T JOIN", "That lobby is gone or full."); return; }
            var host = Steam.GetHostSteamId();
            if (!host.HasValue) { status = "Lobby has no host."; Steam.LeaveLobby(); screen = MenuScreen.Main; return; }
            SteamTransport.TargetSteamId = host.Value;
            Network.NetworkConfig.NetworkTransport = SteamTransport;
            NetworkShutdown.ResetForNewSession();
            if (!Network.StartClient()) { status = "StartClient failed."; Steam.LeaveLobby(); }
            else status = "Connecting to host…";
            screen = MenuScreen.Main;
        }

        public void HostLan()
        {
            LanTransport.SetConnectionData(LanAddress, LanPort, "0.0.0.0");
            Network.NetworkConfig.NetworkTransport = LanTransport;
            NetworkShutdown.ResetForNewSession();
            status = Network.StartHost() ? $"Hosting LAN on port {LanPort}." : "StartHost failed (port in use?).";
        }

        /// <summary>Developer: host LAN, add a bot, start a match and jump straight into the showdown in that mode.</summary>
        public void DevTestShowdown(ShowdownMode mode, bool spectate = false)
        {
            if (Network.IsListening) return;
            StartCoroutine(DevTestRoutine(mode, spectate));
        }

        System.Collections.IEnumerator DevTestRoutine(ShowdownMode mode, bool spectate)
        {
            HostLan();
            if (!Network.IsListening) yield break;
            float until = Time.unscaledTime + 8f;
            while (Time.unscaledTime < until && (Lobby == null || !Lobby.IsSpawned || !Lobby.TryGetPlayer(Network.LocalClientId, out _)))
                yield return null;
            if (Lobby == null || !Lobby.IsSpawned) { status = "Dev test: the lobby didn't start."; yield break; }
            Lobby.AddBot();
            if (spectate) Lobby.AddBot(); // two bots race, you watch
            Lobby.StartMatch(skipVote: true);
            yield return new WaitForSecondsRealtime(0.5f); // characters spawned and settled
            Lobby.DevShowdown(mode, spectate);
        }

        /// <summary>
        /// BOT MATCH: the same lobby, settings and match as online, hosted on loopback only (nobody can join, no firewall
        /// prompt, works with Steam closed). You start on blue against one bot on red.
        /// </summary>
        public void StartBotMatch()
        {
            if (Network.IsListening) return;
            status = "";
            LanTransport.SetConnectionData("127.0.0.1", 0, "127.0.0.1"); // port 0: any free one
            Network.NetworkConfig.NetworkTransport = LanTransport;
            NetworkShutdown.ResetForNewSession();
            if (!Network.StartHost()) { ShowNotice("COULDN'T START", "The local game wouldn't start. Try again."); return; }
            botMatch = true;
            StartCoroutine(BotMatchRoutine());
        }

        System.Collections.IEnumerator BotMatchRoutine()
        {
            float until = Time.unscaledTime + 8f;
            while (Time.unscaledTime < until && (Lobby == null || !Lobby.IsSpawned || !Lobby.TryGetPlayer(Network.LocalClientId, out _)))
                yield return null;
            if (Lobby == null || !Lobby.IsSpawned || !botMatch) yield break;
            Lobby.SetTeam(Network.LocalClientId, 0);
            Lobby.AddBot(1);
            Lobby.VoteTeamNames.Value = false; // voting alone isn't much of a vote (the host can still turn it on)
        }

        /// <summary>
        /// COUCH COOP: players join from phones (CouchServer, not netcode), so netcode only needs loopback, like BOT MATCH.
        /// This PC is the TV: the whole pitch on screen and nobody at the mouse, unless the host chooses to play.
        /// </summary>
        public void StartCouchParty()
        {
            if (Network.IsListening) return;
            status = "";
            Lobby.HostWatches = true; // before the host registers, or it's balanced onto a team
            LanTransport.SetConnectionData("127.0.0.1", 0, "127.0.0.1");
            Network.NetworkConfig.NetworkTransport = LanTransport;
            NetworkShutdown.ResetForNewSession();
            if (!Network.StartHost())
            {
                Lobby.HostWatches = false;
                ShowNotice("COULDN'T START", "The local game wouldn't start. Try again.");
                return;
            }
            couch = true;
            if (CameraFollow != null) CameraFollow.ShowWholePitch(true);
            StartCoroutine(CouchPartyRoutine());
        }

        System.Collections.IEnumerator CouchPartyRoutine()
        {
            float until = Time.unscaledTime + 8f;
            while (Time.unscaledTime < until && (Lobby == null || !Lobby.IsSpawned || !Lobby.TryGetPlayer(Network.LocalClientId, out _)))
                yield return null;
            if (!couch) yield break;
            if (Lobby == null || !Lobby.IsSpawned) { Leave(); yield break; }
            if (CouchDirector.Begin(gameObject, Lobby)) yield break;
            Leave();
            ShowNotice("PHONES CAN'T JOIN", "The phone server wouldn't start, so nobody could join. The log has more.");
        }

        public void JoinLan()
        {
            everConnected = false;
            LanTransport.SetConnectionData(LanAddress, LanPort);
            Network.NetworkConfig.NetworkTransport = LanTransport;
            NetworkShutdown.ResetForNewSession();
            status = Network.StartClient() ? $"Connecting to {LanAddress}:{LanPort}…" : "StartClient failed.";
        }

        public void Leave()
        {
            showMenu = false;
            eventsOpen = inviteOpen = rematchOpen = mapPickerOpen = false;
            botMatch = openingLobby = false;
            couch = couchSettingsOpen = false;
            devPhoneTest = null;
            CouchDirector.End();
            if (Lobby != null) Lobby.HostWatches = false;
            if (CameraFollow != null) CameraFollow.ShowWholePitch(false);
            NetAuthority.ClearPause();
            connectToken++;
            // Tell everyone why before the host goes away (otherwise they just see "connection lost").
            if (Network.IsListening && Network.IsServer)
                foreach (var id in new List<ulong>(Network.ConnectedClientsIds))
                    if (id != Network.LocalClientId) Network.DisconnectClient(id, "The host closed the lobby.");
            if (Network.IsListening) Network.Shutdown();
            if (Steam != null && Steam.CurrentLobby.HasValue) Steam.LeaveLobby();
            ResetLocalMatch();
            status = "";
        }

        void OnClientDisconnect(ulong clientId)
        {
            // Client side: fires for our own id when the host goes away or rejects us.
            if (Network.IsServer || clientId != Network.LocalClientId) return;
            // Already on its way out under the page: the swap finishes the job.
            if (hostClosing) { droppedOut = true; return; }
            string reason = Network.DisconnectReason;
            if (Steam != null && Steam.CurrentLobby.HasValue) Steam.LeaveLobby();
            showMenu = false;
            settingsOpen = false;
            eventsOpen = inviteOpen = rematchOpen = mapPickerOpen = false;
            status = "";
            // Thrown out of a match: the page closes over what's left of it and opens on the notice. Already up when the
            // host closed the session on purpose; a join that failed never left the menu.
            if (everConnected && !ScreenTransition.Active)
            {
                droppedOut = true;
                ScreenTransition.Play(swap: () =>
                {
                    droppedOut = false;
                    ShowDisconnected(reason);
                });
            }
            else ShowDisconnected(reason);
        }

        /// <summary>From the host (LobbyManager.CloseSessionThen). If another page is already up, the disconnect's handled as usual when it comes.</summary>
        internal static void HostIsClosing()
        {
            if (instance == null || ScreenTransition.Active) return;
            instance.hostClosing = true;
            ScreenTransition.Play(swap: instance.LeaveClosedSession);
        }

        void LeaveClosedSession()
        {
            hostClosing = droppedOut = false;
            settingsOpen = howToOpen = customizeOpen = false;
            Leave();
            ShowNotice("HOST LEFT", "The host closed the lobby.");
        }

        void ShowDisconnected(string reason)
        {
            ResetLocalMatch();
            if (!everConnected) ShowNotice("COULDN'T CONNECT", string.IsNullOrEmpty(reason) ? "Couldn't reach the host. The lobby may be gone." : reason);
            else if (!string.IsNullOrEmpty(reason) && reason.Contains("host")) ShowNotice("HOST LEFT", reason);
            else ShowNotice("CONNECTION LOST", string.IsNullOrEmpty(reason) ? "Lost the connection to the host." : reason);
        }

        void ResetLocalMatch()
        {
            var match = MatchManager.Instance;
            if (match != null) { match.Score[0] = 0; match.Score[1] = 0; match.Slaps[0] = 0; match.Slaps[1] = 0; }
            if (SoccerBall.Instance != null) SoccerBall.Instance.ResetBall();
            foreach (var g in WalkingGoal.All) g.ResetLocal();
            if (match != null) match.ResetGoalSoundBaseline();
            if (CameraFollow != null) CameraFollow.Target = null;
        }

        // ---------- Practice (offline) ----------

        public void StartPractice()
        {
            screen = MenuScreen.Practice;
            showMenu = false;
            MaybeShowHowTo();
            var player = SpawnOffline("You (Blue)", new Vector3(-4f, 0.02f, 0f), 90f, NetworkSlapCharacter.BlueColor);
            player.Team = 0;
            var input = player.gameObject.AddComponent<LocalPlayerInput>();
            input.Cam = CameraFollow != null ? CameraFollow.GetComponent<Camera>() : IsoCameraFollow.CameraFor(gameObject);
            player.InputSource = input;
            player.SetHat(SlapSettings.Hat);
            player.SetFace(SlapSettings.Face);

            var puppetChar = SpawnOffline("Puppet (Red)", new Vector3(2.5f, 0.02f, 3f), -120f, NetworkSlapCharacter.RedColor);
            puppetChar.Team = 1;
            var puppet = puppetChar.gameObject.AddComponent<PuppetInput>();
            if (HatCatalog.Instance != null) { puppetChar.SetHat(HatCatalog.Instance.Random()); puppetChar.SetFace(HatCatalog.Instance.RandomFace()); }
            puppetChar.InputSource = puppet;
            if (MatchManager.Instance != null) MatchManager.Instance.Puppet = puppet;

            if (CameraFollow != null) { CameraFollow.Target = player.transform; CameraFollow.Snap(); }
        }

        SlapCharacter SpawnOffline(string n, Vector3 pos, float yaw, UnityEngine.Color color)
        {
            var go = Instantiate(OfflineCharacterPrefab, pos, Quaternion.Euler(0f, yaw, 0f));
            go.name = n;
            practiceObjects.Add(go);
            var c = go.GetComponent<SlapCharacter>();
            c.ApplyTeamColor(color);
            return c;
        }

        void StopPractice()
        {
            showMenu = false;
            foreach (var go in practiceObjects) if (go != null) Destroy(go);
            practiceObjects.Clear();
            if (MatchManager.Instance != null) MatchManager.Instance.Puppet = null;
            ResetLocalMatch();
            screen = MenuScreen.Main;
        }

        // ---------- UI (SlapUI skin, virtual 1080p canvas) ----------

        List<Steamworks.Friend> friends = new List<Steamworks.Friend>();
        float friendsRefreshAt;
        Vector2 friendScroll, lobbyScroll;
        readonly Dictionary<ulong, float> invitedUntil = new Dictionary<ulong, float>();

        void OnGUI()
        {
            GUI.depth = -10; // menus above the HUD
            SlapUI.Begin();
            try
            {
                if (!DevMenuAllowed) devMenuOpen = false;
                if (devMenuOpen) DrawUnder(DrawScreens, DrawDevMenu);
                else
                {
                    DrawScreens();
                    if (DevMenuAllowed && SlapUI.Button(DevButtonRect, "DEV", SlapUI.Ink, 24)) devMenuOpen = true;
                }
            }
            finally { SlapUI.End(); }
        }

        void DrawScreens()
        {
                if (StartupVideo.Playing) { StartupVideo.Draw(); return; }
                if (MapDirector.Prewarming) { SlapUI.Fill(new Rect(0f, 0f, SlapUI.Width, SlapUI.Height), Color.black); return; }
                if (droppedOut) return;
                if (invitePrompt.HasValue) { DrawInvitePrompt(); return; }
                if (settingsOpen) { DrawSettings(); return; }
                if (howToOpen) { DrawHowTo(); return; }
                if (customizeOpen) { DrawCustomize(); return; }
                if (screen == MenuScreen.Practice)
                {
                    if (showMenu && !HowToClipRecorder.Running) DrawPracticeMenu(); // the recorder's actors are practice ones
                    return;
                }

                if (!Network.IsListening)
                {
                    if (noticeTitle != null) DrawUnder(screen == MenuScreen.Joining ? (System.Action)DrawConnecting : DrawMainMenu, DrawNotice);
                    else if (screen == MenuScreen.Joining) DrawConnecting();
                    else DrawMainMenu();
                    return;
                }

                if (Lobby == null || !Lobby.IsSpawned) { DrawConnecting(); return; }

                if (Lobby.Phase.Value == GamePhase.Ended)
                {
                    if (eventsOpen && Network.IsServer) DrawEventPicker();
                    else if (mapPickerOpen && rematchOpen && Network.IsServer) DrawUnder(DrawMatchEnd, DrawMapPicker);
                    else if (rematchOpen && Network.IsServer) DrawUnder(DrawMatchEnd, DrawRematchPopup);
                    else DrawMatchEnd();
                    return;
                }
                if (Lobby.Phase.Value == GamePhase.Showdown) { if (showMenu) DrawShowdownMenu(); return; }
                resultPlayed = false;
                if (Lobby.Phase.Value == GamePhase.TeamVote) { DrawTeamVote(); return; }
                if (Lobby.Phase.Value == GamePhase.HowTo) { DrawSlapSchool(); return; }

                bool inLobby = Lobby.Phase.Value == GamePhase.Lobby;
                bool registered = Lobby.TryGetPlayer(Network.LocalClientId, out var me);
                if (!registered) me.Team = LobbyPlayer.NoTeam; // not in the roster yet: don't pretend we're Blue
                bool unassigned = me.Team == LobbyPlayer.NoTeam;
                if (inLobby || showMenu)
                {
                    if (eventsOpen && inLobby && Network.IsServer) DrawEventPicker();
                    else if (mapPickerOpen && inLobby && Network.IsServer) DrawUnder(DrawLobby, DrawMapPicker);
                    else if (couchSettingsOpen && inLobby) DrawUnder(DrawLobby, DrawCouchSettings);
                    else if (inviteOpen) DrawUnder(inLobby ? (System.Action)DrawLobby : DrawMatchMenu, DrawInvitePopup);
                    else if (inLobby) DrawLobby();
                    else DrawMatchMenu();
                }
                else if (unassigned && !couch) DrawDropIn(me);
        }

        /// <summary>
        /// A leave button. Menus are instant, so it's only a transition when the host is closing the session on other people,
        /// who'd otherwise get cut out of the match: everyone goes under the page, and it happens there.
        /// </summary>
        void LeaveSession()
        {
            if (OthersConnected) Lobby.CloseSessionThen(Leave);
            else Leave();
        }

        /// <summary>Host, with other people in the session: whatever screen change this peer makes lands on them unasked.</summary>
        bool OthersConnected => Network.IsListening && Network.IsServer && Network.ConnectedClientsIds.Count > 1 && Lobby != null && Lobby.IsSpawned;

        /// <summary>
        /// A popup over a screen: the screen below only paints, so its buttons can't be clicked or hovered through the popup.
        /// (IMGUI hands mouse events to the first control drawn, which would be the screen's.)
        /// </summary>
        void DrawUnder(System.Action below, System.Action popup)
        {
            if (Event.current.type == EventType.Repaint)
            {
                SlapUI.Inert = true;
                below();
                SlapUI.Inert = false;
            }
            popup();
        }

        /// <summary>NetSmokeTest: open a lobby popup ("events", "howto") or close them (null).</summary>
        internal void TestOpen(string what)
        {
            eventsOpen = what == "events";
            howToOpen = what == "howto";
            settingsOpen = what == "settings";
        }

        /// <summary>SLAP SCHOOL before the lobby's first match (HowToPlay). Esc still opens the menu over it.</summary>
        void DrawSlapSchool()
        {
            if (showMenu) { DrawShowdownMenu(); return; }
            // Dropped in during it: pick a side first, like the team vote.
            bool registered = Lobby.TryGetPlayer(Network.LocalClientId, out var me);
            if (!couch && registered && me.Team == LobbyPlayer.NoTeam && (Lobby.CanJoin(0) || Lobby.CanJoin(1))) { DrawDropIn(me); return; }
            if (HowToPlay.Instance != null) HowToPlay.Instance.Draw(tvOnly: couch && Lobby.HostWatches);
        }

        void DrawTeamVote()
        {
            bool registered = Lobby.TryGetPlayer(Network.LocalClientId, out var me);
            int team = registered ? me.Team : LobbyPlayer.NoTeam;
            if (showMenu) { DrawShowdownMenu(); return; }
            // Dropped in during the vote: pick a side first, you can still get a say.
            if (!couch && team == LobbyPlayer.NoTeam && (Lobby.CanJoin(0) || Lobby.CanJoin(1))) { DrawDropIn(me); return; }
            if (TeamNaming.Instance != null) TeamNaming.Instance.Draw(team);
        }

        void DrawMainMenu()
        {
            float W = SlapUI.Width, cx = W / 2f;
            SlapUI.Backdrop(0.5f);
            const float shift = 50f;
            DrawTitle(cx, 150f + shift);
            DrawSteamChip(W);

            bool steamOk = Steam != null && Steam.IsAvailable;
            float top = 330f + shift;
            const float cardW = 580f, gap = 60f, pad = 50f, cardH = 62f + 80f * 5f + 26f * 4f + SlapUI.ButtonLip + pad;

            // PLAY
            var play = new Rect(cx - gap / 2f - cardW, top, cardW, cardH);
            SlapUI.Card(play, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(play.x + 30, play.y - 34, 220, 70), "PLAY", SlapUI.Tomato, -4f, 38);
            float bx = play.x + pad, bw = play.width - pad * 2f, y = play.y + 62;
            if (SlapUI.Button(new Rect(bx, y, bw, 80), "BOT MATCH", SlapUI.Teal, 34)) StartBotMatch();
            y += 106;
            if (SlapUI.Button(new Rect(bx, y, bw, 80), "HOST STEAM LOBBY", SlapUI.Tomato, 34, steamOk)) HostSteam();
            y += 106;
            if (SlapUI.Button(new Rect(bx, y, bw, 80), "COUCH COOP", SlapUI.Leaf, 34)) StartCouchParty();
            y += 106;
            float half = (bw - 16f) / 2f;
            if (SlapUI.Button(new Rect(bx, y, half, 80), "CUSTOMIZE", SlapUI.Sun, 28)) customizeOpen = true;
            if (SlapUI.Button(new Rect(bx + half + 16f, y, half, 80), "SETTINGS", SlapUI.Blue, 28)) settingsOpen = true;
            y += 106;
            if (SlapUI.Button(new Rect(bx, y, bw, 80), "QUIT", SlapUI.Grey, 34)) Application.Quit();

            // FRIENDS
            DrawFriendLobbies(new Rect(cx + gap / 2f, top, cardW, cardH), steamOk, pad);

            DrawStatus(cx);
        }

        /// <summary>Friends' open lobbies, refreshing by themselves: a friend hosts and their name pops up with a JOIN button.</summary>
        void DrawFriendLobbies(Rect card, bool steamOk, float pad)
        {
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(card.x + 30, card.y - 34, 280, 70), "FRIENDS", SlapUI.Blue, 3f, 38);
            float bx = card.x + pad, bw = card.width - pad * 2f;
            if (!steamOk)
            {
                SlapUI.Text(new Rect(bx, card.y + 200, bw, 120), "Steam is offline.\nStart Steam and relaunch to play with friends.", 26, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
                return;
            }
            Steam.PollFriendLobbies();
            var lobbies = Steam.FriendLobbies;
            bool overlay = Steam.IsOverlayAvailable;
            const float overlayH = 66f;
            float viewBottom = card.yMax - pad - (overlay ? overlayH + SlapUI.ButtonLip + 16f : 0f);
            var view = new Rect(bx, card.y + 62, bw, viewBottom - (card.y + 62));
            if (lobbies.Count == 0)
            {
                const string none = "No friends hosting right now";
                const float spin = 40f, lineH = 50f, spinGap = 10f;
                float noneY = card.center.y - (lineH + spinGap + spin) / 2f;
                SlapUI.Text(new Rect(card.x, noneY, card.width, lineH), none, 28, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
                SlapUI.Spinner(new Rect(card.center.x - spin / 2f, noneY + lineH + spinGap, spin, spin));
            }
            else
            {
                const float rowH = 92f;
                var content = new Rect(0, 0, view.width - 4f, lobbies.Count * rowH + 6f);
                lobbyScroll = GUI.BeginScrollView(view, lobbyScroll, content, GUIStyle.none, GUIStyle.none);
                for (int i = 0; i < lobbies.Count; i++)
                {
                    var l = lobbies[i];
                    var row = new Rect(2, 4 + i * rowH, content.width - 4, rowH - 12);
                    SlapUI.Box(row, Color.white, SlapUI.Ink, 18, 3);
                    string name = l.FriendName.ToUpperInvariant();
                    SlapUI.Text(new Rect(row.x + 18, row.y + 6, row.width - 200, 40), name, SlapUI.FitSize(name, 28, row.width - 200), SlapUI.Ink, TextAnchor.MiddleLeft, 0);
                    string state = $"{l.Members} / {l.MaxMembers}  ·  {(l.InMatch ? "IN A MATCH" : "IN THE LOBBY")}";
                    SlapUI.Text(new Rect(row.x + 18, row.y + 44, row.width - 200, 28), state, 18, SlapUI.Ink, TextAnchor.MiddleLeft, 0, false);
                    bool full = l.Members >= l.MaxMembers;
                    if (SlapUI.Button(new Rect(row.xMax - 164, row.y + 10, 150, row.height - 20f - SlapUI.ButtonLip), full ? "FULL" : "JOIN", SlapUI.Leaf, 26, !full)) JoinSteam(l.Id);
                }
                GUI.EndScrollView();
            }
            if (overlay && SlapUI.Button(new Rect(bx, card.yMax - pad - SlapUI.ButtonLip - overlayH, bw, overlayH), "STEAM FRIENDS", SlapUI.Teal, 26)) Steam.OpenFriendsOverlay();
        }

        /// <summary>Developer mode only: LAN, the offline puppet practice, straight into a minigame against a bot.</summary>
        // ---------- The developer's menu: a button in the corner of the menus, with everything in a popover ----------

        static Rect DevButtonRect => new Rect(SlapUI.Width - 130f, SlapUI.Height - 84f, 110f, 56f);

        /// <summary>On the menus only, and not over another popup.</summary>
        bool DevMenuAllowed
        {
            get
            {
                if (!SlapSettings.DevMode || StartupVideo.Playing || droppedOut || screen != MenuScreen.Main) return false;
                if (invitePrompt.HasValue || settingsOpen || howToOpen || customizeOpen || eventsOpen || mapPickerOpen || couchSettingsOpen || inviteOpen || rematchOpen || noticeTitle != null) return false;
                if (!Network.IsListening) return true;
                return Lobby != null && Lobby.IsSpawned && !showMenu && (Lobby.Phase.Value == GamePhase.Lobby || Lobby.Phase.Value == GamePhase.Ended);
            }
        }

        void DrawDevMenu()
        {
            const float w = 760f, pad = 24f, labelW = 200f, rowH = 56f, step = 68f, top = 40f;
#if UNITY_EDITOR
            const float h = 500f + step * 3f; // + LONGEST SIEGE, SLAP SCHOOL, HOW-TO CLIPS
#else
            const float h = 500f + step * 2f; // + LONGEST SIEGE, SLAP SCHOOL
#endif
            var button = DevButtonRect;
            var panel = new Rect(button.xMax - w, button.y - 14f - h, w, h);
            var e = Event.current;
            if (e.type == EventType.MouseDown && !panel.Contains(e.mousePosition))
            {
                devMenuOpen = false; // a click anywhere else just closes it
                e.Use();
                return;
            }
            SlapUI.Card(panel, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(panel.x + 30f, panel.y - 26f, 170f, 58f), "DEV", SlapUI.Ink, -2f, 30);
            SlapUI.Button(button, "DEV", SlapUI.Sun, 24, false);

            bool idle = !Network.IsListening;
            // Phones need a couch session: starts one if need be, and can go again from its lobby or results without anyone rescanning.
            bool phoneOk = idle || (couch && Lobby != null && Lobby.IsSpawned);
            float x = panel.x + pad, y = panel.y + top;
            DevTestRow(x, ref y, labelW, rowH, step, "PHONE PLAYS", phoneOk, mode => DevPhoneTest(mode, false));
            DevTestRow(x, ref y, labelW, rowH, step, "PHONE WATCHES", phoneOk, mode => DevPhoneTest(mode, true));
            DevTestRow(x, ref y, labelW, rowH, step, "THIS PC PLAYS", idle, mode => DevTestShowdown(mode));
            DevTestRow(x, ref y, labelW, rowH, step, "THIS PC WATCHES", idle, mode => DevTestShowdown(mode, spectate: true));

            float bw = (w - pad * 2f - labelW - 20f) / 3f, bx = x + labelW;
            SlapUI.Text(new Rect(x, y, labelW, rowH), "LAN ADDRESS", 20, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            LanAddress = SlapUI.TextField(new Rect(bx, y, w - pad * 2f - labelW, rowH), LanAddress);
            y += step;
            if (SlapUI.Button(new Rect(bx, y, bw, rowH), "LAN HOST", SlapUI.Sun, 20, idle)) { devMenuOpen = false; HostLan(); }
            if (SlapUI.Button(new Rect(bx + bw + 10f, y, bw, rowH), "LAN JOIN", SlapUI.Blue, 20, idle)) { devMenuOpen = false; JoinLan(); }
            if (SlapUI.Button(new Rect(bx + (bw + 10f) * 2f, y, bw, rowH), "PRACTICE", SlapUI.Teal, 20, idle)) { devMenuOpen = false; StartPractice(); }

            // The siege at the end of its longest game: full crowds, climbers about to overrun, a full pile raining off, then the
            // finale's blast at its peak load (UltimateSlapper.DevLongestSiege; F11 does the same in any siege in developer mode).
            y += step;
            SlapUI.Text(new Rect(x, y, labelW, rowH), "LONGEST SIEGE", 20, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            if (SlapUI.Button(new Rect(bx, y, bw, rowH), "PLAY", SlapUI.Tomato, 20, idle)) { devMenuOpen = false; UltimateSlapper.DevLongestPending = true; DevTestShowdown(ShowdownMode.Siege); }
            if (SlapUI.Button(new Rect(bx + bw + 10f, y, bw, rowH), "WATCH", SlapUI.Blue, 20, idle)) { devMenuOpen = false; UltimateSlapper.DevLongestPending = true; DevTestShowdown(ShowdownMode.Siege, spectate: true); }

            // SLAP SCHOOL: the cards on this screen, or the real thing before a bot match's kickoff (seen it or not).
            y += step;
            SlapUI.Text(new Rect(x, y, labelW, rowH), "SLAP SCHOOL", 20, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            if (SlapUI.Button(new Rect(bx, y, bw, rowH), "CARDS", SlapUI.Leaf, 20)) { devMenuOpen = false; howToOpen = true; }
            // Needs HowToPlay in the scene (Build All Scenes adds it).
            bool schoolInScene = HowToPlay.Instance != null;
            if (SlapUI.Button(new Rect(bx + bw + 10f, y, bw, rowH), schoolInScene ? "BOT MATCH" : "REBUILD SCENE", SlapUI.Sun, 20, idle && schoolInScene))
            {
                devMenuOpen = false;
                HowToPlay.ForceNext = true;
                StartBotMatch();
            }
#if UNITY_EDITOR
            // SLAP SCHOOL's clips, filmed with scripted players into Resources/Video (HowToClipRecorder).
            y += step;
            SlapUI.Text(new Rect(x, y, labelW, rowH), "HOW-TO CLIPS", 20, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            bool canRecord = idle && !HowToClipRecorder.Running && Mp4Encoder.Supported;
            if (SlapUI.Button(new Rect(bx, y, bw, rowH), "RECORD", SlapUI.Tomato, 20, canRecord)) { devMenuOpen = false; RecordHowToClips(); }
#endif
        }

#if UNITY_EDITOR
        /// <summary>Developer, in the editor: the offline scene with no practice players, and the recorder's own actors in it.</summary>
        void RecordHowToClips()
        {
            screen = MenuScreen.Practice;
            showMenu = false;
            HowToClipRecorder.Run((n, pos, yaw, color) => SpawnOffline(n, pos, yaw, color), () => { if (screen == MenuScreen.Practice) StopPractice(); });
        }
#endif

        void DevTestRow(float x, ref float y, float labelW, float rowH, float step, string label, bool enabled, System.Action<ShowdownMode> run)
        {
            // One button per minigame on the vote (UltimateSlapper.Battles), sharing the row three 160s always filled.
            const float gap = 10f, rowW = 160f * 3f + gap * 2f;
            var battles = UltimateSlapper.Battles;
            float bw = Mathf.Min(160f, (rowW - gap * (battles.Count - 1)) / Mathf.Max(1, battles.Count));
            SlapUI.Text(new Rect(x, y, labelW, rowH), label, 20, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            float bx = x + labelW;
            for (int i = 0; i < battles.Count; i++)
            {
                var b = battles[i];
                if (SlapUI.Button(new Rect(bx + (bw + gap) * i, y, bw, rowH), b.Call, b.DevColor, 20, enabled)) { devMenuOpen = false; run(b.Mode); }
            }
            y += step;
        }

        /// <summary>Developer: this minigame, with phones in it. It starts as soon as a phone has joined (UpdateDevPhoneTest).</summary>
        void DevPhoneTest(ShowdownMode mode, bool watch)
        {
            if (!Network.IsListening) StartCouchParty();
            else if (Lobby.Phase.Value == GamePhase.Ended) Lobby.EndMatch();
            devPhoneTest = (mode, watch);
            status = $"DEV: {mode} starts when a phone joins.";
        }

        void UpdateDevPhoneTest()
        {
            if (!devPhoneTest.HasValue || !couch || Lobby == null || !Lobby.IsSpawned || Lobby.Phase.Value != GamePhase.Lobby) return;
            bool phoneHere = false;
            foreach (var p in Lobby.Players) phoneHere |= p.IsPhone;
            if (!phoneHere) return;
            var test = devPhoneTest.Value;
            devPhoneTest = null;
            status = "";
            StartCoroutine(DevPhoneTestRoutine(test.mode, test.watch));
        }

        System.Collections.IEnumerator DevPhoneTestRoutine(ShowdownMode mode, bool watch)
        {
            int bots = 0;
            foreach (var p in Lobby.Players) if (p.IsBot) bots++;
            // Watching: two bots fight. Playing: phones go first, and a lone phone gets a bot to fight.
            if (watch) for (; bots < 2; bots++) Lobby.AddBot();
            else if (Lobby.CountTeam(0) + Lobby.CountTeam(1) < 2) Lobby.AddBot();
            Lobby.StartMatch(skipVote: true);
            yield return new WaitForSecondsRealtime(0.5f); // characters spawned and settled
            if (Lobby != null && Lobby.IsSpawned) Lobby.DevShowdown(mode, watch);
        }

        void DrawTitle(float cx, float y)
        {
            if (Logo != null)
            {
                if (Event.current.type != EventType.Repaint) return;
                const float h = 270f;
                float t = Time.unscaledTime;
                float w = h * Logo.width / Logo.height;
                var r = new Rect(cx - w / 2f, y - h / 2f + Mathf.Sin(t * 2.4f) * 6f, w, h);
                var m = GUI.matrix;
                GUIUtility.RotateAroundPivot(Mathf.Sin(t * 1.6f) * 1.5f, SlapUI.ScreenPoint(r.center));
                GUI.DrawTexture(r, Logo, ScaleMode.ScaleToFit);
                GUI.matrix = m;
                return;
            }
            const int size = 150;
            float wSlap = SlapUI.Measure("SLAP", size).x * 0.92f;
            float wSoccer = SlapUI.Measure("SOCCER", size).x * 0.92f;
            const float gap = 50f;
            float left = cx - (wSlap + gap + wSoccer) / 2f;
            SlapUI.BouncyTitle(new Vector2(left + wSlap / 2f, y), "SLAP", size, SlapUI.Tomato);
            SlapUI.BouncyTitle(new Vector2(left + wSlap + gap + wSoccer / 2f, y), "SOCCER", size, SlapUI.Sun, 1.7f);
        }

        void DrawSteamChip(float W)
        {
            bool ok = Steam != null && Steam.IsAvailable;
            string label = ok ? "STEAM  ·  " + Steam.LocalPersonaName : "STEAM OFFLINE";
            float w = Mathf.Clamp(SlapUI.Measure(label, 22, false).x + 60, 220, 520);
            SlapUI.Pill(new Rect(W - w - 30, 24, w, 48), label, ok ? SlapUI.Leaf : SlapUI.Tomato, 22);
        }

        string toastText;
        float toastHideAt;

        /// <summary>The status toast: rises from the bottom edge, overlaps whatever's there, and drops back when it's done or stale.</summary>
        void DrawStatus(float cx)
        {
            const float slide = 0.25f, hold = 6f;
            float now = Time.unscaledTime;
            if (status != lastStatus)
            {
                lastStatus = status;
                if (string.IsNullOrEmpty(status)) toastHideAt = Mathf.Min(toastHideAt, now);
                else { toastText = status; statusAt = now; toastHideAt = now + hold; }
            }
            if (toastText == null) return;
            float up = Mathf.Clamp01((now - statusAt) / slide), down = Mathf.Clamp01((now - toastHideAt) / slide);
            if (down >= 1f) { toastText = null; return; }
            float H = SlapUI.Height, shown = (1f - Mathf.Pow(1f - up, 3f)) * (1f - down * down);
            float w = Mathf.Clamp(SlapUI.Measure(toastText, 22, false).x + 80, 300, 1400);
            SlapUI.Pill(new Rect(cx - w / 2f, Mathf.Lerp(H + 12f, H - 72f, shown), w, 50), toastText, SlapUI.Ink, 22, SlapUI.Cream);
        }

        void DrawConnecting()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.Backdrop(0.55f);
            var r = new Rect(cx - 380, SlapUI.CenteredCardY(300f), 760, 300);
            SlapUI.Card(r, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 220, r.y - 40, 440, 80), "CONNECTING" + new string('.', 1 + (int)(Time.unscaledTime * 2f) % 3), SlapUI.Sun, -3f, 40);
            SlapUI.Text(new Rect(r.x + SlapUI.CardPad, r.y + 56, r.width - SlapUI.CardPad * 2f, 100), status, 24, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            if (SlapUI.Button(new Rect(cx - 140, r.yMax - SlapUI.CardPad - SlapUI.ButtonLip - 70, 280, 70), "CANCEL", SlapUI.Tomato, 28)) { Leave(); screen = MenuScreen.Main; status = ""; }
        }

        /// <summary>Every button on the match setup screens but START MATCH.</summary>
        const float SetupButtonH = 62f;
        const int SetupFont = 24;

        /// <summary>
        /// Three equal cards on an 1760 x 1080 design (shrunk to fit narrower screens), centered on the screen:
        ///   BLUE, RED, and the host's match settings or everyone else's blob.
        /// Above them: leave in the top left corner, the title, the other screens over the third card.
        /// Below them: START MATCH (or the wait) in the middle, invite under the first card.
        /// </summary>
        void DrawLobby()
        {
            float W = SlapUI.Width;
            SlapUI.Backdrop(0.4f);
            const float Design = 1760f;
            float s = Mathf.Min(1f, W / Design);
            var m0 = GUI.matrix;
            if (s < 1f) SlapUI.ScaleAround(new Vector2(s, s), new Vector2(W / 2f, 0f));

            float cx = W / 2f, x0 = cx - 860f;
            const float gap = 24f, colW = (1720f - gap * 2f) / 3f, headerY = 48f, cardH = 690f, actionH = 76f, actionW = 460f;
            float top = (SlapUI.Height - cardH) / 2f, footerY = top + cardH + 24f;
            float x1 = x0 + colW + gap, x2 = x1 + colW + gap;
            bool host = Network.IsServer;
            if (!Lobby.TryGetPlayer(Network.LocalClientId, out var me)) me.Team = LobbyPlayer.NoTeam;

            // Top row. The corner is the real screen's, even when this layout is shrunk.
            var leaveRect = new Rect(cx - W / (2f * s) + 40f, headerY, 260f, SetupButtonH);
            string leave = botMatch ? "QUIT TO MENU" : host ? "MAIN MENU" : "LEAVE";
            if (botMatch) { if (SlapUI.Button(leaveRect, leave, SlapUI.Grey, SetupFont)) LeaveSession(); }
            else if (ConfirmButton(leaveRect, leave, SlapUI.Grey, SetupFont)) LeaveSession();
            string title = botMatch ? "BOT MATCH" : couch ? "COUCH COOP" : "LOBBY";
            SlapUI.Ribbon(new Rect(cx - 220f, headerY - 8f, 440f, SetupButtonH + 8f), title, SlapUI.Sun, -2f, 44);
            // The host's third card is the settings, so CUSTOMIZE lives up here; everyone else has it under their blob.
            int buttons = host ? 3 : 2;
            float bw = (colW - 12f * (buttons - 1)) / buttons, bx = x2;
            if (SlapUI.Button(new Rect(bx, headerY, bw, SetupButtonH), "SETTINGS", SlapUI.Teal, 22)) settingsOpen = true;
            bx += bw + 12f;
            if (host)
            {
                if (SlapUI.Button(new Rect(bx, headerY, bw, SetupButtonH), "CUSTOMIZE", SlapUI.Sun, 22)) customizeOpen = true;
                bx += bw + 12f;
            }
            if (SlapUI.Button(new Rect(bx, headerY, bw, SetupButtonH), "HOW TO PLAY", SlapUI.Leaf, 22)) howToOpen = true;

            // The three cards.
            DrawTeamColumn(new Rect(x0, top, colW, cardH), 0, SlapUI.Blue, me);
            DrawTeamColumn(new Rect(x1, top, colW, cardH), 1, SlapUI.Red, me);
            var third = new Rect(x2, top, colW, cardH);
            if (couch) DrawCouchJoinCard(third);
            else if (host) DrawMatchSettings(third, rematch: false);
            else DrawYouCard(third, me);

            // Bottom row.
            bool steamLobby = Steam != null && Steam.CurrentLobby.HasValue;
            var invite = new Rect(x0 + (colW - 300f) / 2f, footerY + (actionH - SetupButtonH) / 2f, 300f, SetupButtonH);
            if ((steamLobby || openingLobby) && SlapUI.Button(invite, "INVITE FRIENDS", SlapUI.Tomato, SetupFont, steamLobby)) { inviteOpen = true; friendsRefreshAt = 0f; }
            if (couch)
            {
                // Off a team, this PC only watches. The host can step in with the mouse, and back out.
                bool onTeam = me.Team != LobbyPlayer.NoTeam;
                if (SlapUI.Button(invite, onTeam ? "JUST WATCH" : "PLAY ON THIS PC", onTeam ? SlapUI.Grey : SlapUI.Tomato, 24))
                {
                    Lobby.HostWatches = onTeam;
                    Lobby.SetTeam(Network.LocalClientId, onTeam ? LobbyPlayer.NoTeam : Lobby.CountTeam(0) <= Lobby.CountTeam(1) ? 0 : 1);
                }
            }
            var action = new Rect(cx - actionW / 2f, footerY, actionW, actionH);
            if (host)
            {
                var m = GUI.matrix;
                SlapUI.ScaleAround(1f + Mathf.Sin(Time.unscaledTime * 4f) * 0.02f, action.center);
                bool someone = !couch || Lobby.CountTeam(0) + Lobby.CountTeam(1) > 0; // a couch session can start with nobody there yet
                bool go = SlapUI.Button(action, "START MATCH!", SlapUI.Leaf, 40, someone);
                GUI.matrix = m;
                if (go) { Lobby.TransitionThen(() => Lobby.StartMatch()); showMenu = false; }
            }
            else
            {
                var wait = new Rect(action.x - 40f, action.y + 8, actionW + 80f, 60);
                SlapUI.Pill(wait, "", SlapUI.Ink, 26, SlapUI.Cream);
                SlapUI.LoadingText(wait, "Waiting for host to start", 26, SlapUI.Cream);
            }

            GUI.matrix = m0;
            DrawStatus(cx);
        }

        /// <summary>
        /// The host's rules for the next match: score, bots, friendly fire, team name vote, slap battle, events.
        /// rematch: the popup's version, without the vote (a rematch keeps its team names).
        /// </summary>
        const float SettingsTop = 56f, SettingsCheckH = 50f;

        /// <summary>The height DrawMatchSettings's rows take, with no room between the groups.</summary>
        static float MatchSettingsRows(bool rematch)
        {
            float group = SettingsTitleH + SetupButtonH + SlapUI.ButtonLip;
            float mapRow = SetupButtonH + SlapUI.ButtonLip;
            return SettingsTop + mapRow + group * 2f + (rematch ? 2 : 3) * SettingsCheckH + SetupButtonH + SlapUI.ButtonLip + SlapUI.CompactPad;
        }

        /// <summary>A popup card that fits the settings with room to breathe between the groups (the playtest: at a fixed 520 they ran
        /// off the card's foot, CUSTOMIZE EVENTS into the button under it).</summary>
        static float MatchSettingsCardH(bool rematch) => MatchSettingsRows(rematch) + 4f * 18f;

        void DrawMatchSettings(Rect card, bool rematch)
        {
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(card.x + 40, card.y - 22, card.width - 80, 60), rematch ? "REMATCH" : "MATCH SETTINGS", SlapUI.Tomato, 1.5f, 32);
            float pad = SlapUI.CompactPad;
            const float top = SettingsTop, checkH = SettingsCheckH;
            float x = card.x + pad, w = card.width - pad * 2f;
            // Whatever height the rows don't need goes between the groups: map, score, bots, checkboxes, events.
            float group = SettingsTitleH + SetupButtonH + SlapUI.ButtonLip;
            float mapRow = SetupButtonH + SlapUI.ButtonLip;
            float space = Mathf.Max(0f, (card.height - MatchSettingsRows(rematch)) / 4f);
            float y = card.y + top;

            DrawMapRow(x, y, w);
            y += mapRow + space;
            DrawGoalTargetRow(x, y, w);
            y += group + space;
            DrawBotRow(x, y, w);
            y += group + space;
            if (SlapUI.Check(new Rect(x, y, w, checkH), "FRIENDLY FIRE", Lobby.FriendlyFire.Value, SlapUI.Tomato, 28)) Lobby.ToggleFriendlyFire();
            y += checkH;
            if (!rematch)
            {
                if (SlapUI.Check(new Rect(x, y, w, checkH), "VOTE ON TEAM NAMES", Lobby.VoteTeamNames.Value, SlapUI.Teal, 28)) Lobby.ToggleVoteTeamNames();
                y += checkH;
            }
            if (SlapUI.Check(new Rect(x, y, w, checkH), "SLAP BATTLE AFTER THE MATCH", Lobby.SlapBattle.Value, SlapUI.Sun, 28)) Lobby.ToggleSlapBattle();
            y += checkH + space;

            if (SlapUI.Button(new Rect(x, y, w, SetupButtonH), "CUSTOMIZE EVENTS", SlapUI.Blue, SetupFont)) eventsOpen = true;
        }

        static string CouchAddress => CouchDirector.Instance != null ? CouchDirector.Instance.TypedAddress : "";

        /// <summary>A couch lobby's third card: the way in, big enough to scan from the sofa. The settings wait behind a button.</summary>
        void DrawCouchJoinCard(Rect card)
        {
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(card.x + 40, card.y - 22, card.width - 80, 60), "SCAN TO JOIN", SlapUI.Tomato, 1.5f, 32);
            var director = CouchDirector.Instance;
            float pad = SlapUI.CompactPad, x = card.x + pad, w = card.width - pad * 2f;
            if (director == null)
            {
                SlapUI.LoadingText(new Rect(x, card.y + 200f, w, 60f), "Opening the door", 30, SlapUI.Ink);
                return;
            }
            const float qr = 452f, lineH = 50f;
            float y = card.y + 56f; // clear of the ribbon and its shadow
            DrawJoinQr(new Rect(card.center.x - qr / 2f, y, qr, qr), director);
            y += qr + 6f;
            string address = "or type " + CouchAddress;
            SlapUI.Text(new Rect(x, y, w, lineH), address, SlapUI.FitSize(address, 32, w, false), SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            if (SlapUI.Button(new Rect(x, card.yMax - pad - SlapUI.ButtonLip - SetupButtonH, w, SetupButtonH), "MATCH SETTINGS", SlapUI.Blue, SetupFont)) couchSettingsOpen = true;
        }

        /// <summary>The join address's QR code in its frame. inset: the square picture has to fit inside the frame's rounded corners, or its corners cut them off.</summary>
        static void DrawJoinQr(Rect qrRect, CouchDirector director)
        {
            const float frame = 5f, inset = 12f;
            SlapUI.Box(qrRect, SlapUI.Cream, SlapUI.Ink, 26, (int)frame);
            if (director != null && director.Qr != null && Event.current.type == EventType.Repaint)
                GUI.DrawTexture(new Rect(qrRect.x + inset, qrRect.y + inset, qrRect.width - inset * 2f, qrRect.height - inset * 2f), director.Qr, ScaleMode.StretchToFill);
        }

        /// <summary>Beside the couch's Esc menu: the same way in as the lobby's, for someone turning up mid-match.</summary>
        void DrawPauseJoinCard(Rect card)
        {
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(card.x + 30, card.y - 22, card.width - 60, 60), "SCAN TO JOIN", SlapUI.Tomato, 1.5f, 30);
            var director = CouchDirector.Instance;
            float pad = SlapUI.CompactPad, x = card.x + pad, w = card.width - pad * 2f;
            const float top = 56f, lineH = 50f;
            float qr = Mathf.Min(w, card.height - top - lineH - pad);
            if (director == null || qr < 80f)
            {
                SlapUI.Text(new Rect(x, card.y + top, w, card.height - top - pad), CouchAddress, SlapUI.FitSize(CouchAddress, 30, w, false), SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
                return;
            }
            DrawJoinQr(new Rect(card.center.x - qr / 2f, card.y + top, qr, qr), director);
            string address = "or type " + CouchAddress;
            SlapUI.Text(new Rect(x, card.y + top + qr + 4f, w, lineH), address, SlapUI.FitSize(address, 30, w, false), SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
        }

        void DrawCouchSettings()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            const float cardW = 620f, gap = 28f, doneW = 240f;
            float cardH = MatchSettingsCardH(false);
            float y = SlapUI.CenteredCardY(cardH + gap + SetupButtonH + SlapUI.ButtonLip);
            var card = new Rect(cx - cardW / 2f, y, cardW, cardH);
            DrawMatchSettings(card, rematch: false);
            if (SlapUI.Button(new Rect(cx - doneW / 2f, card.yMax + gap, doneW, SetupButtonH), "DONE", SlapUI.Leaf, SetupFont)) couchSettingsOpen = false;
        }

        /// <summary>REMATCH on the result screen: the settings, hidden until you want them, and the button that starts it.</summary>
        void DrawRematchPopup()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            const float cardW = 620f, footerH = 76f, gap = 28f, backW = 180f;
            float cardH = MatchSettingsCardH(true);
            float y = SlapUI.CenteredCardY(cardH + gap + footerH + SlapUI.ButtonLip);
            var card = new Rect(cx - cardW / 2f, y, cardW, cardH);
            DrawMatchSettings(card, rematch: true);
            float footerY = card.yMax + gap;
            if (SlapUI.Button(new Rect(card.x, footerY + (footerH - SetupButtonH) / 2f, backW, SetupButtonH), "BACK", SlapUI.Grey, SetupFont)) rematchOpen = false;
            if (SlapUI.Button(new Rect(card.x + backW + 16f, footerY, cardW - backW - 16f, footerH), "START MATCH!", SlapUI.Leaf, 36))
            {
                rematchOpen = false;
                Lobby.TransitionThen(Lobby.Rematch);
            }
        }

        /// <summary>Esc during a match: only what you'd want mid-game. Teams and the rules are the lobby's business.</summary>
        void DrawMatchMenu()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            bool host = Network.IsServer;
            bool invite = Steam != null && Steam.CurrentLobby.HasValue;
            if (!Lobby.TryGetPlayer(Network.LocalClientId, out var me)) me.Team = LobbyPlayer.NoTeam;
            bool onTeam = me.Team != LobbyPlayer.NoTeam;

            const float bh = 66f, step = bh + SlapUI.ButtonLip + 10f, top = 62f, cardW = 560f;
            float pad = SlapUI.CardPad;
            int rows = 2 + (onTeam ? 1 : 0) + (invite ? 1 : 0) + (host ? 1 : 0) + 1; // resume, settings, switch, invite, end, leave
            float h = top + rows * step - 10f + pad;
            // Couch: the join card stands beside the menu, at least tall enough for a QR code you can scan from the sofa.
            const float joinGap = 40f, joinW = 460f, joinMinH = 520f;
            float joinH = Mathf.Max(h, joinMinH);
            float menuX = couch ? cx - (cardW + joinGap + joinW) / 2f : cx - cardW / 2f;
            float rowY = SlapUI.CenteredCardY(couch ? joinH : h);
            var card = new Rect(menuX, couch ? rowY + (joinH - h) / 2f : rowY, cardW, h);
            if (couch) DrawPauseJoinCard(new Rect(card.xMax + joinGap, rowY, joinW, joinH));
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(card.center.x - 200, card.y - 40, 400, 84), "MENU", SlapUI.Sun, -2f, 48);
            float x = card.x + pad, w = card.width - pad * 2f, y = card.y + top;

            if (SlapUI.Button(new Rect(x, y, w, bh), "RESUME", SlapUI.Leaf, 30)) showMenu = false;
            y += step;
            float half = (w - 16f) / 2f;
            if (SlapUI.Button(new Rect(x, y, half, bh), "SETTINGS", SlapUI.Teal, 28)) settingsOpen = true;
            if (SlapUI.Button(new Rect(x + half + 16f, y, half, bh), "HOW TO PLAY", SlapUI.Sun, 26)) howToOpen = true;
            y += step;
            if (onTeam)
            {
                int other = 1 - me.Team;
                float wait = LobbyManager.TeamSwitchCooldown - (Time.unscaledTime - lastPickAt);
                bool open = Lobby.CanJoin(other);
                string name = MatchManager.TeamName(other);
                string label = wait > 0f ? $"WAIT {Mathf.CeilToInt(wait)}" : open ? "SWITCH TO " + name : name + " IS FULL";
                if (SlapUI.Button(new Rect(x, y, w, bh), label, other == 0 ? SlapUI.Blue : SlapUI.Red, SlapUI.FitSize(label, 30, w - 30f), open && wait <= 0f)) PickTeam(other);
                y += step;
            }
            if (invite)
            {
                if (SlapUI.Button(new Rect(x, y, w, bh), "INVITE FRIENDS", SlapUI.Tomato, 30)) { inviteOpen = true; friendsRefreshAt = 0f; }
                y += step;
            }
            if (host)
            {
                if (ConfirmButton(new Rect(x, y, w, bh), "END MATCH", SlapUI.Tomato, 30)) { Lobby.TransitionThen(Lobby.EndMatch); showMenu = false; }
                y += step;
            }
            string leave = botMatch ? "QUIT TO MENU" : host ? "MAIN MENU" : "LEAVE";
            if (botMatch) { if (SlapUI.Button(new Rect(x, y, w, bh), leave, SlapUI.Grey, 30)) LeaveSession(); }
            else if (ConfirmButton(new Rect(x, y, w, bh), leave, SlapUI.Grey, 30)) LeaveSession();
            DrawStatus(cx);
        }

        const float SettingsTitleH = 34f;

        void DrawBotRow(float x, float y, float w)
        {
            SlapUI.Text(new Rect(x, y, w, SettingsTitleH), "BOTS", 26, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            y += SettingsTitleH;
            float clearW = 130f, gap = 10f;
            bool room = Lobby.CountTeam(0) < LobbyManager.MaxPerTeam || Lobby.CountTeam(1) < LobbyManager.MaxPerTeam;
            if (SlapUI.Button(new Rect(x, y, w - clearW - gap, SetupButtonH), "ADD BOT", SlapUI.Teal, SetupFont, room)) Lobby.AddBot();
            if (SlapUI.Button(new Rect(x + w - clearW, y, clearW, SetupButtonH), "CLEAR", SlapUI.Grey, SetupFont)) Lobby.RemoveBots();
        }

        void DrawMapRow(float x, float y, float w)
        {
            int choice = Lobby.MapChoice.Value;
            string label = "CHOOSE MAP:  " + (choice >= MapDirector.MapCount ? "RANDOM" : MapDirector.MapName(choice));
            if (SlapUI.Button(new Rect(x, y, w, SetupButtonH), label, SlapUI.Teal, SlapUI.FitSize(label, SetupFont, w - 40f))) mapPickerOpen = true;
        }

        /// <summary>CHOOSE MAP: a card with a picture for each map, and RANDOM. Picking one closes it.</summary>
        void DrawMapPicker()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            int count = MapDirector.MapCount + 1;
            const float gap = 28f, imageAspect = 16f / 9f, labelH = 84f, backH = 64f, top = 70f;
            float pad = SlapUI.CardPad;
            float cardW = Mathf.Min(520f, (Mathf.Min(1720f, SlapUI.Width - 60f) - pad * 2f - gap * (count - 1)) / count);
            float imageH = (cardW - 24f) / imageAspect, cardH = imageH + 24f + labelH;
            float panelW = cardW * count + gap * (count - 1) + pad * 2f;
            float panelH = top + cardH + 30f + backH + SlapUI.ButtonLip + pad;
            var panel = new Rect(cx - panelW / 2f, SlapUI.CenteredCardY(panelH), panelW, panelH);
            SlapUI.Card(panel, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 240, panel.y - 46, 480, 92), "CHOOSE MAP", SlapUI.Teal, -2f, 50);
            float x = panel.x + pad, y = panel.y + top;
            for (int i = 0; i < count; i++)
            {
                bool random = i == count - 1;
                string name = random ? "RANDOM" : MapDirector.MapName(i);
                var card = new Rect(x + i * (cardW + gap), y, cardW, cardH);
                bool hover = card.Contains(Event.current.mousePosition);
                bool chosen = Lobby.MapChoice.Value == i;
                var m = GUI.matrix;
                if (hover) SlapUI.ScaleAround(1.03f, card.center);
                SlapUI.Card(card, chosen ? SlapUI.Sun : Color.white);
                var image = new Rect(card.x + 12f, card.y + 12f, cardW - 24f, imageH);
                var preview = random ? null : MapDirector.MapPreview(i);
                if (preview != null && Event.current.type == EventType.Repaint) GUI.DrawTexture(image, preview, ScaleMode.ScaleAndCrop);
                else if (preview == null)
                {
                    SlapUI.Box(image, SlapUI.Ink, null, 12, 0);
                    SlapUI.Text(image, random ? "?" : "", 130, SlapUI.Sun, TextAnchor.MiddleCenter, 6);
                }
                var nameRect = new Rect(card.x + 14f, image.yMax + 8f, cardW - 28f, labelH - 16f);
                SlapUI.Text(nameRect, name, SlapUI.FitSize(name, 34, nameRect.width), SlapUI.Ink, TextAnchor.MiddleCenter, 0);
                GUI.matrix = m;
                if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && card.Contains(Event.current.mousePosition))
                {
                    SlapUI.PlayClick(false);
                    Lobby.ChooseMap(i);
                    mapPickerOpen = false;
                    Event.current.Use();
                }
            }
            float backW = 240f;
            if (SlapUI.Button(new Rect(cx - backW / 2f, y + cardH + 30f, backW, backH), "BACK", SlapUI.Grey, 30)) mapPickerOpen = false;
        }

        void DrawGoalTargetRow(float x, float y, float w)
        {
            SlapUI.Text(new Rect(x, y, w, SettingsTitleH), "SCORE", 26, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            y += SettingsTitleH;
            int target = Lobby.GoalTarget.Value;
            int i = System.Array.IndexOf(LobbyManager.GoalTargetOptions, target);
            if (SlapUI.Button(new Rect(x, y, 68, SetupButtonH), "-", SlapUI.Tomato, 34, i > 0)) Lobby.StepGoalTarget(-1);
            SlapUI.Pill(new Rect(x + 80, y + 2, w - 160, SetupButtonH - 4f), GoalTargetLabel(target), SlapUI.Ink, 26, SlapUI.Sun);
            if (SlapUI.Button(new Rect(x + w - 68, y, 68, SetupButtonH), "+", SlapUI.Leaf, 34, i < LobbyManager.GoalTargetOptions.Length - 1)) Lobby.StepGoalTarget(1);
        }

        /// <summary>Everyone but the host: their own blob in place of the match settings (those are the host's business).</summary>
        void DrawYouCard(Rect card, LobbyPlayer me)
        {
            SlapUI.Card(card, SlapUI.Cream);
            string name = MatchManager.ShortName(LocalPlayerName).ToUpperInvariant();
            SlapUI.Ribbon(new Rect(card.x + 40, card.y - 22, card.width - 80, 60), name, me.Team == 1 ? SlapUI.Red : me.Team == 0 ? SlapUI.Blue : SlapUI.Ink, 2f, SlapUI.FitSize(name, 34, card.width - 140f));
            float pad = SlapUI.CompactPad;
            const float buttonH = SetupButtonH, top = 56f;
            var view = new Rect(card.x + pad, card.y + top, card.width - pad * 2f, card.height - top - pad - SlapUI.ButtonLip - buttonH - pad);
            SlapUI.Box(view, new Color(0.85f, 0.9f, 0.95f), SlapUI.Ink, 26, 5);
            var cat = HatCatalog.Instance;
            var preview = CustomizePreview.Instance;
            if (preview != null && cat != null)
            {
                preview.Show(cat.Clamp(SlapSettings.Hat), cat.ClampFace(SlapSettings.Face), me.Team == 1 ? NetworkSlapCharacter.RedColor : NetworkSlapCharacter.BlueColor);
                if (preview.Texture != null && Event.current.type == EventType.Repaint)
                    GUI.DrawTexture(new Rect(view.x + 10, view.y + 10, view.width - 20, view.height - 20), preview.Texture, ScaleMode.ScaleToFit);
            }
            if (SlapUI.Button(new Rect(view.x, view.yMax + pad, view.width, buttonH), "CUSTOMIZE", SlapUI.Sun, SetupFont)) customizeOpen = true;
        }

        /// <summary>The CUSTOM screen: tick the events you want and pick how often they come.</summary>
        void DrawEventPicker()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            const int columns = 3;
            const float gridGap = 14f, rowH = 92f, doneH = 76f, top = 64f, headH = 60f, doneW = 300f;
            float pad = SlapUI.CardPad;
            var dir = MatchEventDirector.Instance;
            if (dir == null) { eventsOpen = false; return; }
            int rows = Mathf.CeilToInt(dir.Events.Length / (float)columns);
            float h = top + headH + SlapUI.ButtonLip + 20f + rows * rowH + (rows - 1) * gridGap + 28f + doneH + SlapUI.ButtonLip + pad;
            float cw = Mathf.Min(1560f, SlapUI.Width - 60f);
            var card = new Rect(cx - cw / 2f, SlapUI.CenteredCardY(h), cw, h);
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 220, card.y - 46, 440, 92), "EVENTS", SlapUI.Blue, -2f, 52);

            float x = card.x + pad, w = card.width - pad * 2f, y = card.y + top;
            SlapUI.Text(new Rect(x, y, 230, headH), "HOW OFTEN", 28, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            // The open list sits over the grid, so it gets the mouse first and paints last.
            var dropdown = new Rect(x + 230, y, 300, headH);
            if (frequencyListOpen && Event.current.type != EventType.Repaint) DrawFrequencyList(dropdown, dir);
            SlapUI.Inert = frequencyListOpen;
            string current = MatchEventDirector.Frequencies[dir.Frequency].Label;
            if (SlapUI.Dropdown(dropdown, current, SlapUI.Blue, 26)) frequencyListOpen = !frequencyListOpen;
            if (SlapUI.Button(new Rect(x + w - 310, y, 150, headH), "ALL", SlapUI.Leaf, 26)) for (int i = 0; i < dir.Events.Length; i++) dir.SetIncluded(i, true);
            if (SlapUI.Button(new Rect(x + w - 150, y, 150, headH), "NONE", SlapUI.Grey, 26)) for (int i = 0; i < dir.Events.Length; i++) dir.SetIncluded(i, false);
            y += headH + SlapUI.ButtonLip + 20f;

            float colW = (w - gridGap * (columns - 1)) / columns;
            for (int i = 0; i < dir.Events.Length; i++)
            {
                var e = dir.Events[i];
                var row = new Rect(x + (i % columns) * (colW + gridGap), y + (i / columns) * (rowH + gridGap), colW, rowH);
                bool on = dir.IsIncluded(i);
                SlapUI.Box(row, on ? Color.Lerp(SlapUI.Cream, e.Color, 0.25f) : new Color(0.88f, 0.87f, 0.84f), SlapUI.Ink, 16, 3);
                // The box is as far from the row's left edge as from its top and bottom.
                float inset = (rowH - 46f) / 2f;
                if (SlapUI.Check(new Rect(row.x + inset, row.y, row.width - inset * 2f, rowH), e.Title, on, e.Color, 26, e.Tagline)) dir.SetIncluded(i, !on);
            }

            if (SlapUI.Button(new Rect(cx - doneW / 2f, card.yMax - pad - SlapUI.ButtonLip - doneH, doneW, doneH), "DONE", SlapUI.Leaf, 34)) { eventsOpen = false; frequencyListOpen = false; }
            SlapUI.Inert = false;
            if (frequencyListOpen && Event.current.type == EventType.Repaint) DrawFrequencyList(dropdown, dir);
        }

        void DrawFrequencyList(Rect anchor, MatchEventDirector dir)
        {
            const float rowH = 56f, gap = 6f, inner = 10f;
            var options = MatchEventDirector.Frequencies;
            var panel = new Rect(anchor.x, anchor.yMax + SlapUI.ButtonLip + 4f, anchor.width, options.Length * (rowH + SlapUI.ButtonLip + gap) - gap + inner * 2f);
            SlapUI.Box(new Rect(panel.x, panel.y + 6f, panel.width, panel.height), new Color(0f, 0f, 0f, 0.28f), null, 16, 0);
            SlapUI.Box(panel, SlapUI.Cream, SlapUI.Ink, 16, 4);
            for (int i = 0; i < options.Length; i++)
            {
                var row = new Rect(panel.x + inner, panel.y + inner + i * (rowH + SlapUI.ButtonLip + gap), panel.width - inner * 2f, rowH);
                if (SlapUI.Button(row, options[i].Label, i == dir.Frequency ? SlapUI.Sun : SlapUI.Blue, 26))
                {
                    dir.Frequency = i;
                    frequencyListOpen = false;
                }
            }
            // A click anywhere else just closes it.
            var e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && !panel.Contains(e.mousePosition))
            {
                frequencyListOpen = false;
                e.Use();
            }
        }

        void DrawSettings()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            bool dev = SlapSettings.DevMode;
            var ups = SlapGraphics.Upscalers();
            const float backH = 76f, checkH = 60f;
            // Tall enough for the taller column, whichever rows are showing; BACK sits under it.
            float leftH = 62f + 60f + 3 * 96f + 10f + (dev ? 134f : 64f);
            float rightH = 62f + 60f + 3 * 84f + (ups.Count > 1 ? 2 * 84f + 96f : 0f) + checkH;
            float cardH = Mathf.Max(leftH, rightH) + 24f + backH + SlapUI.ButtonLip + SlapUI.CardPad;
            var card = new Rect(cx - 760, SlapUI.CenteredCardY(cardH), 1520, cardH);
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 220, card.y - 46, 440, 92), "SETTINGS", SlapUI.Teal, -2f, 52);

            // Left column: audio + developer.
            float x = card.x + 50, y = card.y + 62, labelW = 200, sliderW = 380;
            SlapUI.Text(new Rect(x, y, 400, 50), "AUDIO", 26, SlapUI.Tomato, TextAnchor.MiddleLeft, 0);
            y += 60;
            SlapSettings.Master = SettingsSlider(x, ref y, labelW, sliderW, "MASTER", SlapSettings.Master, SlapUI.Tomato);
            SlapSettings.Music = SettingsSlider(x, ref y, labelW, sliderW, "MUSIC", SlapSettings.Music, SlapUI.Sun);
            SlapSettings.Sfx = SettingsSlider(x, ref y, labelW, sliderW, "EFFECTS", SlapSettings.Sfx, SlapUI.Leaf);
            y += 10;
            SlapUI.Text(new Rect(x, y, 400, 64), "DEVELOPER", 28, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            if (SlapUI.Button(new Rect(x + labelW + sliderW - 70, y, 180, 64), dev ? "ON" : "OFF", dev ? SlapUI.Leaf : SlapUI.Grey, 30, true, toggle: true))
            {
                SlapSettings.DevMode = !dev;
                // Saved tuning only counts in developer mode.
                if (!Network.IsListening || Network.IsServer)
                {
                    SlapTuning.LoadLocal();
                    if (Network.IsServer && Lobby != null && Lobby.IsSpawned) Lobby.PublishTuning();
                }
            }
            if (dev)
                SlapUI.Text(new Rect(x, y + 70, labelW + sliderW + 110, 60), DevKeysHint,
                    SlapUI.FitSize(DevKeysHint, 18, labelW + sliderW + 110, false), SlapUI.Ink, TextAnchor.MiddleLeft, 0, false);

            // Right column: video.
            float vx = cx + 40, vw = card.xMax - 50 - vx, vy = card.y + 62;
            SlapUI.Text(new Rect(vx, vy, 400, 50), "VIDEO", 26, SlapUI.Blue, TextAnchor.MiddleLeft, 0);
            vy += 60;

            int graphics = SlapSettings.GraphicsQuality;
            int step = SettingsStepper(vx, ref vy, vw, "GRAPHICS", SlapGraphics.GraphicsLabel(graphics));
            if (step != 0)
            {
                SlapSettings.GraphicsQuality = (graphics + step + SlapGraphics.QualityCount) % SlapGraphics.QualityCount;
                SlapGraphics.ApplyQuality();
            }

            var mode = (FullScreenMode)SlapSettings.DisplayMode;
            int mi = System.Array.IndexOf(SlapGraphics.Modes, mode);
            step = SettingsStepper(vx, ref vy, vw, "DISPLAY", SlapGraphics.ModeLabel(mode));
            if (step != 0)
            {
                SlapSettings.DisplayMode = (int)SlapGraphics.Modes[(Mathf.Max(0, mi) + step + SlapGraphics.Modes.Length) % SlapGraphics.Modes.Length];
                SlapGraphics.ApplyDisplay();
            }

            var resList = SlapGraphics.Resolutions();
            var res = SlapGraphics.CurrentResolution();
            int ri = resList.IndexOf(res);
            step = SettingsStepper(vx, ref vy, vw, "RESOLUTION", $"{res.x} x {res.y}   {SlapGraphics.AspectLabel(res)}");
            if (step != 0)
            {
                var next = resList[Mathf.Clamp((ri < 0 ? resList.Count - 1 : ri) + step, 0, resList.Count - 1)];
                SlapSettings.ResolutionWidth = next.x;
                SlapSettings.ResolutionHeight = next.y;
                SlapGraphics.ApplyDisplay();
            }

            // Only with a TND upscaler plugin installed; without one the rows would have nothing to offer.
            if (ups.Count > 1)
            {
                var up = (TND.Upscaling.Framework.UpscalerName)SlapSettings.Upscaler;
                int ui = Mathf.Max(0, ups.IndexOf(up));
                step = SettingsStepper(vx, ref vy, vw, "UPSCALER", SlapGraphics.UpscalerLabel(ups[ui]));
                if (step != 0)
                {
                    SlapSettings.Upscaler = (int)ups[(ui + step + ups.Count) % ups.Count];
                    SlapGraphics.ApplyUpscaler();
                    SlapGraphics.ApplyQuality(); // an upscaler takes over the render scale
                }

                bool upOn = up != TND.Upscaling.Framework.UpscalerName.None;
                var q = (TND.Upscaling.Framework.UpscalerQuality)SlapSettings.UpscaleQuality;
                int qi = Mathf.Max(0, System.Array.IndexOf(SlapGraphics.Qualities, q));
                step = SettingsStepper(vx, ref vy, vw, "QUALITY", upOn ? SlapGraphics.QualityLabel(SlapGraphics.Qualities[qi]) : "-", upOn);
                if (step != 0)
                {
                    SlapSettings.UpscaleQuality = (int)SlapGraphics.Qualities[Mathf.Clamp(qi + step, 0, SlapGraphics.Qualities.Length - 1)];
                    SlapGraphics.ApplyUpscaler();
                }
                float before = SlapSettings.Sharpness;
                float sharp = SettingsSlider(vx, ref vy, labelW, vw - labelW - 110, "SHARPEN", before, SlapUI.Teal);
                if (!Mathf.Approximately(sharp, before)) { SlapSettings.Sharpness = sharp; SlapGraphics.ApplyUpscaler(); }
            }

            if (SlapUI.Check(new Rect(vx, vy, vw, checkH), "SHOW STARTUP VIDEOS", SlapSettings.ShowStartupVideos, SlapUI.Teal, 28)) SlapSettings.ShowStartupVideos = !SlapSettings.ShowStartupVideos;

            if (SlapUI.Button(new Rect(cx - 150, card.yMax - SlapUI.CardPad - SlapUI.ButtonLip - backH, 300, backH), "BACK", SlapUI.Tomato, 34)) settingsOpen = false;
        }

        const string DevKeysHint = "LAN and test buttons on the main menu.  In play:  F7 tuning panel.  Host / practice:  F8 next event,  F9 bazooka,  F10 bananas,  F11 longest siege,  R reset,  1-5 puppet.";

        static float SettingsSlider(float x, ref float y, float labelW, float sliderW, string label, float value, Color color)
        {
            SlapUI.Text(new Rect(x, y, labelW, 70), label, 28, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            value = SlapUI.Slider(new Rect(x + labelW, y + 14, sliderW, 42), value, color);
            SlapUI.Text(new Rect(x + labelW + sliderW + 10, y, 100, 70), Mathf.RoundToInt(value * 100f) + "%", 26, SlapUI.Ink, TextAnchor.MiddleRight, 0, false);
            y += 96;
            return value;
        }

        /// <summary>LABEL   [-]  value  [+]   row; returns -1 / 0 / +1.</summary>
        static int SettingsStepper(float x, ref float y, float width, string label, string value, bool enabled = true)
        {
            SlapUI.Text(new Rect(x, y, 220, 64), label, 28, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            float bx = x + 230, bw = width - 230;
            int r = 0;
            if (SlapUI.IconButton(new Rect(bx, y, 64, 60), SlapUI.ArrowLeft, SlapUI.Blue, enabled)) r = -1;
            SlapUI.Pill(new Rect(bx + 76, y + 4, bw - 152, 52), value, SlapUI.Ink, 22, enabled ? SlapUI.Sun : SlapUI.Grey);
            if (SlapUI.IconButton(new Rect(bx + bw - 64, y, 64, 60), SlapUI.ArrowRight, SlapUI.Blue, enabled)) r = 1;
            y += 84;
            return r;
        }

        static string GoalTargetLabel(int target) => target <= 0 ? "ENDLESS" : "FIRST TO " + target;

        /// <summary>
        /// Result screen: winners get confetti and a cheer, losers rain and boos. Laid out on an 1800 x 1080
        /// design (shrunk to fit narrower screens) so nothing overlaps:
        ///   top      the final score (SETTINGS top left)
        ///   left     the winning team sheet (with slaps), then the next match's settings (host edits)
        ///   center   the slow-mo highlight reel, in the middle of the screen
        ///   right    the SLAP KING, live (or the top slapper when there was no showdown)
        ///   footer   LOBBY / REMATCH! / MAIN MENU for the host, the wait and LEAVE for everyone else
        /// </summary>
        void DrawMatchEnd()
        {
            float W = SlapUI.Width, H = SlapUI.Height;
            int winner = Lobby.Winner.Value;
            int myTeam = Lobby.TryGetPlayer(Network.LocalClientId, out var me) ? me.Team : LobbyPlayer.NoTeam;
            bool spectator = myTeam == LobbyPlayer.NoTeam || winner < 0;
            bool won = !spectator && myTeam == winner;
            Color winColor = winner == 0 ? SlapUI.Blue : SlapUI.Red;
            var match = MatchManager.Instance;

            PlayResultSound(won || spectator);
            if (won || spectator)
            {
                SlapUI.Backdrop(0.35f);
                SlapUI.Confetti(won ? 90 : 40);
            }
            else
            {
                SlapUI.Backdrop(0.72f);
                SlapUI.Rain(70);
            }

            const float Design = 1800f;
            float s = Mathf.Min(1f, W / Design);
            var m0 = GUI.matrix;
            if (s < 1f) SlapUI.ScaleAround(new Vector2(s, s), new Vector2(W / 2f, 0f));
            float cx = W / 2f, left = cx - 880f, right = cx + 480f;
            const float colW = 400f, top = 350f, bottom = 930f;

            if (SlapUI.Button(new Rect(left, 30, 220, 62), "SETTINGS", SlapUI.Teal, 24)) settingsOpen = true;
            DrawFinalScoreCard(FinalScoreRect, winner, match, endTarget); // the match just played, not the rematch setting

            // The highlight reel, centered, with room for its ribbon under the score card.
            var reel = new Rect(cx - 400, 360, 800, 450);
            SlapUI.Ribbon(new Rect(reel.x - 10, reel.y - 58, 240, 48), "HIGHLIGHTS", SlapUI.Tomato, -3f, 24);
            if (HighlightReel.Instance != null) HighlightReel.Instance.Draw(reel);

            DrawWinners(new Rect(left, top, colW, bottom - top), winner, winColor);
            DrawKing(new Rect(right, top, colW, bottom - top));

            float by = H - 118;
            if (Network.IsServer)
            {
                if (SlapUI.Button(new Rect(cx - 480, by, 300, 84), "LOBBY", SlapUI.Sun, 34))
                {
                    if (OthersConnected) Lobby.TransitionThen(Lobby.EndMatch);
                    else Lobby.EndMatch();
                }
                var re = new Rect(cx - 150, by - 6, 300, 96);
                var m = GUI.matrix;
                SlapUI.ScaleAround(1f + Mathf.Sin(Time.unscaledTime * 4f) * 0.02f, re.center);
                bool again = SlapUI.Button(re, "REMATCH!", SlapUI.Leaf, 40);
                GUI.matrix = m;
                if (again) rematchOpen = true;
                if (ConfirmButton(new Rect(cx + 180, by, 300, 84), "MAIN MENU", SlapUI.Tomato, 28)) LeaveSession();
            }
            else
            {
                var wait = new Rect(cx - 330, by + 10, 400, 64);
                SlapUI.Pill(wait, "", SlapUI.Ink, 24, SlapUI.Cream);
                SlapUI.LoadingText(wait, "Host is choosing", 24, SlapUI.Cream);
                if (ConfirmButton(new Rect(cx + 90, by + 6, 240, 72), "LEAVE", SlapUI.Tomato, 28)) LeaveSession();
            }
            GUI.matrix = m0;
            DrawStatus(W / 2f);
        }

        /// <summary>Where the result screen keeps the score card (ULTIMATE SLAPPER's pre-roll parks it here too).</summary>
        public static Rect FinalScoreRect => new Rect(SlapUI.Width / 2f - 380f, 76f, 760f, 216f);

        /// <summary>Goals as big team tiles; slaps per team and the goal target in one row under them.</summary>
        public static void DrawFinalScoreCard(Rect card, int winner, MatchManager match, int goalTarget)
        {
            int blue = match != null ? match.Score[0] : 0, red = match != null ? match.Score[1] : 0;
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(card.center.x - 150, card.y - 30, 300, 58), "FINAL SCORE", SlapUI.Ink, -2f, 28);
            const float tw = 230f, th = 112f;
            float ty = card.y + 40;
            DrawScoreTile(new Rect(card.x + 40, ty, tw, th), blue, SlapUI.Blue, MatchManager.TeamName(0), winner == 0);
            DrawScoreTile(new Rect(card.xMax - 40 - tw, ty, tw, th), red, SlapUI.Red, MatchManager.TeamName(1), winner == 1);
            SlapUI.Text(new Rect(card.center.x - 80, ty, 160, th), "-", 80, SlapUI.Ink, TextAnchor.MiddleCenter, 0);
            float py = ty + th + 10;
            if (match != null)
            {
                SlapUI.Pill(new Rect(card.x + 40 + (tw - 180) / 2f, py, 180, 34), SlapUI.Slaps(match.Slaps[0]), SlapUI.Ink, 18, SlapUI.Cream);
                SlapUI.Pill(new Rect(card.xMax - 40 - tw + (tw - 180) / 2f, py, 180, 34), SlapUI.Slaps(match.Slaps[1]), SlapUI.Ink, 18, SlapUI.Cream);
            }
            SlapUI.Pill(new Rect(card.center.x - 95, py, 190, 34), GoalTargetLabel(goalTarget), SlapUI.Sun, 18, SlapUI.Ink);
        }

        /// <summary>Winning team sheet, most slaps first.</summary>
        void DrawWinners(Rect card, int winner, Color winColor)
        {
            SlapUI.Card(card, Color.Lerp(SlapUI.Cream, winColor, 0.12f));
            string headline = winner < 0 ? "FULL TIME" : MatchManager.TeamName(winner) + " WINS";
            SlapUI.Ribbon(new Rect(card.x + 30, card.y - 30, card.width - 60, 60), headline, winner < 0 ? SlapUI.Ink : winColor, -2f, SlapUI.FitSize(headline, 30, card.width - 100f));
            var rows = new List<(string name, int slaps, bool me)>();
            foreach (var p in Lobby.Players)
                if (p.Team == winner) rows.Add((MatchManager.ShortName(p.Name.ToString()), SlapsOf(p), p.ClientId == Network.LocalClientId));
            rows.Sort((a, b) => b.slaps.CompareTo(a.slaps));
            float y = card.y + 48;
            int shown = 0;
            foreach (var r in rows)
            {
                if (shown == 6) break;
                var row = new Rect(card.x + 24, y, card.width - 48, 44);
                SlapUI.Box(row, shown == 0 ? SlapUI.Sun : SlapUI.Cream, SlapUI.Ink, 14, 3);
                string label = r.name.ToUpperInvariant() + (r.me ? " (YOU)" : "");
                SlapUI.Text(new Rect(row.x + 16, row.y, row.width - 130, row.height), label, 20, SlapUI.Ink, TextAnchor.MiddleLeft, 0, true);
                if (r.slaps >= 0)
                    SlapUI.Text(new Rect(row.xMax - 130, row.y, 114, row.height), SlapUI.Slaps(r.slaps), 18, SlapUI.Ink, TextAnchor.MiddleRight, 0, false);
                y += 50;
                shown++;
            }
            if (rows.Count > shown)
                SlapUI.Text(new Rect(card.x, y, card.width, 30), $"+{rows.Count - shown} MORE", 18, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            if (rows.Count == 0)
                SlapUI.Text(new Rect(card.x, card.y + 60, card.width, 60), "Nobody's left to celebrate.", 20, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
        }

        /// <summary>Match slaps of a roster entry's character (-1 if they're not on the pitch).</summary>
        static int SlapsOf(LobbyPlayer p)
        {
            foreach (var c in SlapCharacter.All)
            {
                if (c.SquadLeader != null || c.NetLink == null || !c.NetLink.IsSpawned) continue;
                if (c.Team == p.Team && c.NetLink.DisplayName.Value.Equals(p.Name)) return c.SlapCount;
            }
            return -1;
        }

        /// <summary>The crowned SLAP KING, live from the showdown stage; or the match's top slapper.</summary>
        void DrawKing(Rect card)
        {
            var showdown = UltimateSlapper.Instance;
            bool crowned = showdown != null && showdown.HasKing;
            SlapUI.Card(card, SlapUI.Cream);
            float cx = card.center.x;
            if (crowned)
            {
                // A side title in the king's team color: BLUE can win the match while RED holds the crown.
                Color kingColor = showdown.KingTeam == 0 ? SlapUI.Blue : SlapUI.Red;
                SlapUI.Ribbon(new Rect(card.x + 30, card.y - 30, card.width - 60, 60), showdown.IsDuel ? "FASTEST IN THE WEST" : "SLAP KING", kingColor, 3f, showdown.IsDuel ? 26 : 32);
                var pr = new Rect(cx - 165, card.y + 52, 330, 330);
                SlapUI.Portrait(pr, showdown.KingPortrait(), SlapUI.Sun);
                string name = MatchManager.ShortName(showdown.KingName).ToUpperInvariant();
                SlapUI.Ribbon(new Rect(cx - 170, pr.yMax + 20, 340, 64), name, kingColor, -3f + Mathf.Sin(Time.unscaledTime * 3f) * 1.2f, 32);
                string feat = showdown.IsRace ? showdown.RaceFeat
                    : showdown.IsSiege ? showdown.SiegeFeat
                    : !showdown.IsDuel ? $"{SlapUI.Slaps(showdown.KingSlaps)} IN 10 SECONDS"
                    : showdown.KingDetail >= 0 ? $"{showdown.KingDetail / 1000f:0.000}s DRAW" : "";
                if (feat.Length > 0) SlapUI.Pill(new Rect(cx - 160, pr.yMax + 104, 320, 44), feat, SlapUI.Ink, SlapUI.FitSize(feat, 20, 292f, false), SlapUI.Sun);
                return;
            }

            SlapUI.Ribbon(new Rect(card.x + 30, card.y - 30, card.width - 60, 60), "TOP SLAPPER", SlapUI.Tomato, 3f, 32);
            SlapCharacter king = null;
            foreach (var c in SlapCharacter.All) if (c.SquadLeader == null && c.SlapCount > 0 && (king == null || c.SlapCount > king.SlapCount)) king = c;
            var big = new Rect(cx - 150, card.y + 70, 300, 240);
            SlapUI.Box(big, king != null ? (king.Team == 0 ? SlapUI.Blue : SlapUI.Red) : SlapUI.Grey, SlapUI.Ink, 26, 5);
            SlapUI.Text(new Rect(big.x, big.y + 10, big.width, big.height - 70), king != null ? king.SlapCount.ToString() : "0", 120, Color.white, TextAnchor.MiddleCenter, 5);
            SlapUI.Text(new Rect(big.x, big.yMax - 66, big.width, 50), king != null && king.SlapCount == 1 ? "SLAP" : "SLAPS", 28, Color.white, TextAnchor.MiddleCenter, 3);
            string who = king != null ? MatchManager.ShortName(MatchManager.DisplayName(king)).ToUpperInvariant() : "NOBODY?!";
            SlapUI.Ribbon(new Rect(cx - 170, big.yMax + 30, 340, 64), who, SlapUI.Ink, -3f, 30);
            SlapUI.Text(new Rect(card.x + 20, big.yMax + 110, card.width - 40, 60),
                king != null ? "No showdown this time." : "Nobody got slapped. Suspicious.", 20, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
        }

        void PlayResultSound(bool cheer)
        {
            if (resultPlayed) return;
            resultPlayed = true;
            var clip = cheer ? WinClip : LoseClip;
            if (clip == null) return;
            if (resultSfx == null)
            {
                resultSfx = gameObject.AddComponent<AudioSource>();
                resultSfx.playOnAwake = false;
                resultSfx.spatialBlend = 0f;
            }
            resultCheer = cheer;
            resultSfx.clip = clip;
            resultSfx.volume = 0f;
            resultSfx.Play();
        }

        /// <summary>The result sound's level now. The cheer sits under the music, swelling in and dying away over its few seconds.</summary>
        float ResultLevel()
        {
            if (!resultCheer || resultSfx.clip == null) return Mix.Crowd;
            float t = resultSfx.time;
            float envelope = Mathf.Min(Mathf.Clamp01(t / WinCheerFadeIn), Mathf.Clamp01((resultSfx.clip.length - t) / WinCheerFadeOut));
            return WinCheerVolume * Mathf.SmoothStep(0f, 1f, envelope) * Mix.Crowd;
        }

        static void DrawScoreTile(Rect r, int score, Color color, string label, bool winner)
        {
            var m = GUI.matrix;
            if (winner)
            {
                float s = 1.06f + Mathf.Sin(Time.unscaledTime * 5f) * 0.03f;
                SlapUI.ScaleAround(new Vector2(s, s), r.center);
            }
            SlapUI.Box(r, winner ? color : Color.Lerp(color, SlapUI.Grey, 0.55f), SlapUI.Ink, 24, 5);
            float labelH = Mathf.Round(r.height * 0.27f);
            SlapUI.Text(new Rect(r.x, r.y + 2, r.width, r.height - labelH), score.ToString(), Mathf.RoundToInt(r.height * 0.6f), Color.white, TextAnchor.MiddleCenter, 4);
            string tile = winner ? label + " WINS" : label;
            SlapUI.Text(new Rect(r.x, r.yMax - labelH - 6, r.width, labelH), tile, SlapUI.FitSize(tile, Mathf.RoundToInt(labelH * 0.66f), r.width - 16f), Color.white, TextAnchor.MiddleCenter, 2);
            GUI.matrix = m;
        }

        void DrawTeamColumn(Rect r, int team, Color color, LobbyPlayer me)
        {
            SlapUI.Card(r, Color.Lerp(SlapUI.Cream, color, 0.14f));
            string header = MatchManager.TeamName(team);
            int count = Lobby.CountTeam(team);
            string head = $"{header}  {count}/{LobbyManager.MaxPerTeam}";
            SlapUI.Ribbon(new Rect(r.x + 30, r.y - 30, r.width - 60, 66), head, color, team == 0 ? -3f : 3f, SlapUI.FitSize(head, 32, r.width - 100f));

            bool host = Network.IsServer;
            float pad = SlapUI.CompactPad;
            float y = r.y + 56;
            foreach (var p in Lobby.Players)
            {
                if (p.Team != team) continue;
                bool isMe = p.ClientId == Network.LocalClientId;
                var row = new Rect(r.x + pad, y, r.width - pad * 2f, 56);
                SlapUI.Box(row, isMe ? Color.Lerp(SlapUI.Sun, Color.white, 0.35f) : Color.white, SlapUI.Ink, 18, isMe ? 4 : 3);
                var director = p.IsPhone ? CouchDirector.Instance : null;
                bool captain = director != null && director.IsCaptain(p.ClientId);
                string tag = p.IsBot ? "BOT" : captain ? "CAPT" : p.IsPhone ? "" : p.ClientId == NetworkManager.ServerClientId ? "HOST" : isMe ? "YOU" : "";
                float right = row.xMax - 12f;
                if (host && (p.IsBot || director != null))
                {
                    if (SlapUI.IconButton(new Rect(right - 44, row.y + 6, 44, 40), SlapUI.Cross, SlapUI.Grey))
                    {
                        if (p.IsBot) Lobby.RemoveBot(p.ClientId);
                        else director.Kick(p.ClientId);
                    }
                    right -= 52f;
                }
                if (host && !isMe)
                {
                    // Host: send anyone to the other team (you have the JOIN button). A human bumps a bot off a full team.
                    bool room = p.IsBot ? Lobby.CountTeam(1 - team) < LobbyManager.MaxPerTeam : Lobby.CanJoin(1 - team);
                    if (SlapUI.IconButton(new Rect(right - 58, row.y + 6, 58, 40), team == 0 ? SlapUI.ArrowRight : SlapUI.ArrowLeft, team == 0 ? SlapUI.Red : SlapUI.Blue, room)) Lobby.MovePlayer(p.ClientId);
                    right -= 72f; // clear of the tag even when the button grows on hover
                }
                if (host && director != null && !captain)
                {
                    if (SlapUI.Button(new Rect(right - 130, row.y + 8, 130, 36), "MAKE CAPT", SlapUI.Sun, 15)) director.MakeCaptain(p.ClientId);
                    right -= 140f;
                }
                if (tag.Length > 0)
                {
                    SlapUI.Pill(new Rect(right - 74, row.y + 12, 74, 32), tag, p.IsBot ? SlapUI.Teal : SlapUI.Tomato, 16);
                    right -= 82f;
                }
                string name = p.Name.ToString();
                SlapUI.Text(new Rect(row.x + 18, row.y, right - row.x - 22, row.height), name, SlapUI.FitSize(name, 22, right - row.x - 22, false, 14), SlapUI.Ink, TextAnchor.MiddleLeft, 0, false);
                y += 62;
            }

            bool here = me.Team == team;
            bool full = !Lobby.CanJoin(team);
            string label = full ? $"{header} FULL" : $"JOIN {header}";
            bool mayJoin = !here && (!couch || me.Team != LobbyPlayer.NoTeam); // a couch host steps in with PLAY ON THIS PC, not by accident
            if (mayJoin && SlapUI.Button(new Rect(r.x + pad, r.yMax - pad - SlapUI.ButtonLip - SetupButtonH, r.width - pad * 2f, SetupButtonH), label, color, SlapUI.FitSize(label, SetupFont, r.width - pad * 2f - 30f), !full))
                PickTeam(team);
        }

        /// <summary>The INVITE FRIENDS popup: online friends with a button each, plus Steam's own sheet when the overlay is there.</summary>
        void DrawInvitePopup()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            var r = new Rect(cx - 400, SlapUI.CenteredCardY(860f), 800, 860);
            SlapUI.Card(r, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 260, r.y - 44, 520, 88), "INVITE FRIENDS", SlapUI.Tomato, -2f, 44);
            if (Steam == null || !Steam.CurrentLobby.HasValue) { inviteOpen = false; return; }
            if (Time.unscaledTime > friendsRefreshAt)
            {
                friends = Steam.GetOnlineFriends();
                friendsRefreshAt = Time.unscaledTime + 3f;
            }
            bool overlay = Steam.IsOverlayAvailable;
            float pad = SlapUI.CardPad;
            const float buttonH = 76f;
            float by = r.yMax - pad - SlapUI.ButtonLip - buttonH;
            var view = new Rect(r.x + pad, r.y + 62, r.width - pad * 2f, by - 20f - (r.y + 62));
            if (friends.Count == 0)
                SlapUI.Text(new Rect(view.x, view.y + 160, view.width, 100), "None of your friends are online.\nThey'll show up here when they are.", 26, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            else
            {
                const float rowH = 74f;
                var content = new Rect(0, 0, view.width - 4f, friends.Count * rowH + 6f);
                friendScroll = GUI.BeginScrollView(view, friendScroll, content, GUIStyle.none, GUIStyle.none);
                for (int i = 0; i < friends.Count; i++)
                {
                    var f = friends[i];
                    var row = new Rect(2, 4 + i * rowH, content.width - 4, rowH - 10);
                    SlapUI.Box(row, Color.white, SlapUI.Ink, 16, 3);
                    float right = row.xMax - 190f;
                    if (f.IsPlayingThisGame)
                    {
                        SlapUI.Pill(new Rect(right - 120, row.y + 15, 110, 34), "IN GAME", SlapUI.Leaf, 16);
                        right -= 128f;
                    }
                    SlapUI.Text(new Rect(row.x + 18, row.y, right - row.x - 22, row.height), f.Name, SlapUI.FitSize(f.Name, 24, right - row.x - 22, false, 14), SlapUI.Ink, TextAnchor.MiddleLeft, 0, false);
                    bool sent = invitedUntil.TryGetValue(f.Id.Value, out float until) && Time.unscaledTime < until;
                    if (SlapUI.Button(new Rect(row.xMax - 176, row.y + 8, 164, row.height - 16f - SlapUI.ButtonLip), sent ? "SENT!" : "INVITE", sent ? SlapUI.Grey : SlapUI.Blue, 22, !sent))
                    {
                        Steam.InviteFriend(f);
                        invitedUntil[f.Id.Value] = Time.unscaledTime + 10f;
                    }
                }
                GUI.EndScrollView();
            }
            if (overlay && SlapUI.Button(new Rect(r.x + pad, by, 340, buttonH), "STEAM OVERLAY", SlapUI.Teal, 26)) Steam.OpenInviteOverlay();
            if (SlapUI.Button(new Rect(overlay ? r.xMax - pad - 300 : cx - 150, by, 300, buttonH), "CLOSE", SlapUI.Tomato, 30)) inviteOpen = false;
        }

        void DrawDropIn(LobbyPlayer me)
        {
            float cx = SlapUI.Width / 2f;
            var r = new Rect(cx - 400, SlapUI.CenteredCardY(374f), 800, 280); // with LEAVE under it
            SlapUI.Card(r, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 260, r.y - 40, 520, 84), "PICK A TEAM!", SlapUI.Sun, -3f, 44);
            bool blueOk = Lobby.CanJoin(0), redOk = Lobby.CanJoin(1);
            string line = blueOk || redOk ? "Match in progress. Jump in!" : "Both teams are full. You'll get a slot when someone leaves.";
            SlapUI.Text(new Rect(r.x, r.y + 60, r.width, 40), line, 24, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            SlapUI.Text(new Rect(r.x, r.y + 98, r.width, 30), "Mouse: reach to move  ·  swing hard to slap  ·  Click / F: kick", 18, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            string blue = MatchManager.TeamName(0) + (blueOk ? "" : " FULL"), red = MatchManager.TeamName(1) + (redOk ? "" : " FULL");
            float pad = SlapUI.CardPad, half = (r.width - pad * 2f - 20f) / 2f;
            if (SlapUI.Button(new Rect(r.x + pad, r.y + 148, half, 84), blue, SlapUI.Blue, SlapUI.FitSize(blue, 36, half - 30f), blueOk)) PickTeam(0);
            if (SlapUI.Button(new Rect(r.x + pad + half + 20f, r.y + 148, half, 84), red, SlapUI.Red, SlapUI.FitSize(red, 36, half - 30f), redOk)) PickTeam(1);
            if (ConfirmButton(new Rect(cx - 120, r.yMax + 30, 240, 64), "LEAVE", SlapUI.Grey, 26)) LeaveSession();
        }

        float lastPickAt = -10f;

        void PickTeam(int team)
        {
            lastPickAt = Time.unscaledTime;
            Lobby.PickTeamRpc(team);
        }

        /// <summary>Two-step button for destructive actions: first click arms it ("SURE?"), a second click within 3 s confirms.</summary>
        bool ConfirmButton(Rect r, string label, Color color, int size)
        {
            bool isArmed = armed.TryGetValue(label, out float until) && Time.unscaledTime < until;
            if (!SlapUI.Button(r, isArmed ? "SURE?" : label, isArmed ? SlapUI.Red : color, size)) return false;
            if (isArmed) { armed.Remove(label); return true; }
            armed[label] = Time.unscaledTime + 3f;
            return false;
        }

        void ShowNotice(string title, string body)
        {
            noticeTitle = title;
            noticeBody = body;
        }

        void DrawNotice()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            var r = new Rect(cx - 420, SlapUI.CenteredCardY(330f), 840, 330);
            SlapUI.Card(r, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 250, r.y - 44, 500, 88), noticeTitle, SlapUI.Tomato, -3f, 44);
            float pad = SlapUI.CardPad;
            SlapUI.Text(new Rect(r.x + pad, r.y + 56, r.width - pad * 2f, 130), noticeBody ?? "", 26, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            if (SlapUI.Button(new Rect(cx - 130, r.yMax - pad - SlapUI.ButtonLip - 76, 260, 76), "OK", SlapUI.Leaf, 34)) noticeTitle = null;
        }

        void DrawInvitePrompt()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            var r = new Rect(cx - 420, SlapUI.CenteredCardY(330f), 840, 330);
            SlapUI.Card(r, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 260, r.y - 44, 520, 88), "JOIN FRIEND?", SlapUI.Sun, -3f, 44);
            float pad = SlapUI.CardPad, half = (r.width - pad * 2f - 20f) / 2f, by = r.yMax - pad - SlapUI.ButtonLip - 80;
            SlapUI.Text(new Rect(r.x + pad, r.y + 56, r.width - pad * 2f, 130), "You accepted an invite. Joining leaves your current game.", 24, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            if (SlapUI.Button(new Rect(r.x + pad, by, half, 80), "JOIN", SlapUI.Leaf, 34))
            {
                var id = invitePrompt.Value;
                invitePrompt = null;
                if (screen == MenuScreen.Practice) StopPractice();
                if (Network.IsListening) Leave();
                JoinSteam(id);
            }
            if (SlapUI.Button(new Rect(r.xMax - pad - half, by, half, 80), "IGNORE", SlapUI.Grey, 30)) invitePrompt = null;
        }

        void DrawPracticeMenu()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            float pad = SlapUI.CardPad;
            float h = 62 + 3 * 106 + 80 + SlapUI.ButtonLip + pad;
            var r = new Rect(cx - 300, SlapUI.CenteredCardY(h), 600, h);
            SlapUI.Card(r, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 200, r.y - 44, 400, 88), "PRACTICE", SlapUI.Teal, -3f, 44);
            float y = r.y + 62, bx = r.x + pad, bw = r.width - pad * 2f;
            if (SlapUI.Button(new Rect(bx, y, bw, 80), "RESUME", SlapUI.Leaf, 34)) showMenu = false;
            y += 106;
            if (SlapUI.Button(new Rect(bx, y, bw, 80), "HOW TO PLAY", SlapUI.Sun, 30)) howToOpen = true;
            y += 106;
            if (SlapUI.Button(new Rect(bx, y, (bw - 20f) / 2f, 80), "SETTINGS", SlapUI.Teal, 28)) settingsOpen = true;
            if (SlapUI.Button(new Rect(bx + (bw + 20f) / 2f, y, (bw - 20f) / 2f, 80), "CUSTOMIZE", SlapUI.Sun, 28)) customizeOpen = true;
            y += 106;
            if (SlapUI.Button(new Rect(bx, y, bw, 80), "QUIT TO MENU", SlapUI.Tomato, 30)) StopPractice();
        }

        /// <summary>Mix-and-match picker (HAT + FACE) with a live, turning 3D preview of your blob (CustomizePreview).</summary>
        void DrawCustomize()
        {
            float cx = SlapUI.Width / 2f;
            SlapUI.PopupBackdrop();
            float pad = SlapUI.CardPad;
            const float top = 62f, viewSize = 520f, doneH = 80f;
            float cardH = top + viewSize + 24f + doneH + SlapUI.ButtonLip + pad;
            var card = new Rect(cx - 560, SlapUI.CenteredCardY(cardH), 1120, cardH);
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 230, card.y - 46, 460, 92), "CUSTOMIZE", SlapUI.Sun, -3f, 50);

            var cat = HatCatalog.Instance;
            int hat = cat != null ? cat.Clamp(SlapSettings.Hat) : 0;
            int face = cat != null ? cat.ClampFace(SlapSettings.Face) : 0;
            int myTeam = Network.IsListening && Lobby != null && Lobby.IsSpawned && Lobby.TryGetPlayer(Network.LocalClientId, out var me) ? me.Team : 0;
            Color tint = myTeam == 1 ? NetworkSlapCharacter.RedColor : NetworkSlapCharacter.BlueColor;

            // Preview (left).
            var view = new Rect(card.x + pad, card.y + top, viewSize, viewSize);
            SlapUI.Box(view, new Color(0.85f, 0.9f, 0.95f), SlapUI.Ink, 26, 5);
            var preview = CustomizePreview.Instance;
            if (preview != null)
            {
                preview.Show(hat, face, tint);
                if (preview.Texture != null && Event.current.type == EventType.Repaint)
                    GUI.DrawTexture(new Rect(view.x + 10, view.y + 10, view.width - 20, view.height - 20), preview.Texture, ScaleMode.ScaleToFit);
            }

            // Pickers (right).
            float rx = view.xMax + pad, rw = card.xMax - pad - rx, y = card.y + top;
            if (cat != null)
            {
                int h = CosmeticRow(rx, ref y, rw, "HAT", hat, cat.Count, cat.NameOf(hat));
                int f = CosmeticRow(rx, ref y, rw, "FACE", face, cat.FaceCount, cat.FaceNameOf(face));
                if (h != hat || f != face) { SlapSettings.Hat = h; SlapSettings.Face = f; OnCosmeticsPicked(); }
                if (SlapUI.Button(new Rect(rx, y + 10, rw, 70), "RANDOM", SlapUI.Teal, 30))
                {
                    SlapSettings.Hat = cat.Random();
                    SlapSettings.Face = cat.FaceCount > 1 ? Random.Range(0, cat.FaceCount) : 0;
                    OnCosmeticsPicked();
                }
            }
            SlapUI.Text(new Rect(rx, y + 100, rw, 90), "Everyone sees your look in the match.\nBots dress themselves.", 22, SlapUI.Ink, TextAnchor.UpperLeft, 0, false);

            if (SlapUI.Button(new Rect(cx - 150, card.yMax - pad - SlapUI.ButtonLip - doneH, 300, doneH), "DONE", SlapUI.Leaf, 36)) customizeOpen = false;
        }

        /// <summary>"LABEL  [<]  name  [>]" row; returns the new index (wraps).</summary>
        static int CosmeticRow(float x, ref float y, float w, string label, int index, int count, string name)
        {
            SlapUI.Text(new Rect(x, y, w, 46), label, 30, SlapUI.Ink, TextAnchor.MiddleLeft, 0);
            y += 56;
            int r = index;
            if (SlapUI.IconButton(new Rect(x, y, 80, 76), SlapUI.ArrowLeft, SlapUI.Blue)) r = (index - 1 + count) % count;
            SlapUI.Pill(new Rect(x + 96, y + 6, w - 192, 64), name, SlapUI.Ink, 26, SlapUI.Sun);
            if (SlapUI.IconButton(new Rect(x + w - 80, y, 80, 76), SlapUI.ArrowRight, SlapUI.Blue)) r = (index + 1) % count;
            y += 110;
            return r;
        }

        void OnCosmeticsPicked()
        {
            NetworkSlapCharacter.SetLocalCosmetics(SlapSettings.Hat, SlapSettings.Face);
            foreach (var c in SlapCharacter.All) // practice: your own (offline) blob
            {
                var li = c.GetComponent<LocalPlayerInput>();
                if (c.NetLink == null && li != null && li.enabled) { c.SetHat(SlapSettings.Hat); c.SetFace(SlapSettings.Face); }
            }
        }

        void MaybeShowHowTo()
        {
            if (PlayerPrefs.GetInt(SeenHowToKey, 0) == 1) return;
            PlayerPrefs.SetInt(SeenHowToKey, 1);
            PlayerPrefs.Save();
            howToOpen = true;
        }

        /// <summary>The menus' HOW TO PLAY: SLAP SCHOOL's cards on this screen only, gone with GOT IT (or Esc).</summary>
        void DrawHowTo()
        {
            if (howToAt < 0f) howToAt = Time.unscaledTime;
            float now = Time.unscaledTime;
            float exitAge = howToClosingAt >= 0f ? now - howToClosingAt : -1f;
            if (exitAge >= HowToCards.ExitSeconds) { howToOpen = false; return; }
            bool introDone = HowToCards.Draw(now - howToAt, exitAge, couch ? HowToCards.Controls.Phone : HowToCards.Controls.Mouse, HowToPlay.Sound);
            if (exitAge >= 0f || !introDone) return; // GOT IT once all three cards have had their turn
            var e = Event.current;
            bool key = e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter || e.keyCode == KeyCode.Space);
            if (SlapUI.Button(new Rect(SlapUI.Width / 2f - 210f, HowToCards.BottomY, 420f, 92f), "GOT IT!", SlapUI.Leaf, 48) || key)
            {
                if (key) e.Use();
                howToClosingAt = now;
            }
        }
    }
}
