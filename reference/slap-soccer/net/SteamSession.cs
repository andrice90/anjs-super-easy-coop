using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Data;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>
    /// Facepunch.Steamworks lifecycle + lobby create/join.
    /// Network sockets live on FacepunchTransport; this owns Steam client + matchmaking.
    /// App ID 480 (Spacewar) until a real Steam app id.
    /// Ported from sloppy-farm (battle-tested invite / cold-start join handling).
    /// "in_farm" lobby key = host has started the match (late joiners drop in).
    /// </summary>
    [DefaultExecutionOrder(50)]
    public sealed class SteamSession : MonoBehaviour
    {
        public const string LobbyGameKey = "game";
        public const string LobbyGameValue = "slap_soccer";
        public const string LobbyVersionKey = "v";
        /// <summary>Bump for every test build that changes network messages: mismatched builds refuse to connect, and old builds don't list new lobbies.</summary>
        public const ushort ProtocolVersion = 25; // 25: a siege climber says whether a spectator sent it (it's hurled in over the camera). 24: a siege slap carries up to three knocked peasants. 23: the showdown vote's tally is one packed ulong (UltimateSlapper.Battles), a fourth map (SLAP ROYALTY), SIEGE OF SLAPS
        static readonly string LobbyVersion = ProtocolVersion.ToString();
        /// <summary>Lobby metadata: "0" = waiting room, "1" = host started farm (drop-in ok).</summary>
        public const string LobbyInFarmKey = "in_farm";
        /// <summary>Lobby metadata: the host's SteamId and how many players are in (a client can't read those from outside the lobby).</summary>
        const string LobbyHostKey = "host", LobbyPlayersKey = "players";

        public static SteamSession Instance { get; private set; }

        [SerializeField] uint steamAppId = 480;
        [SerializeField] int maxPlayers = 12;
        [SerializeField] bool dontDestroyOnLoad = true;
        [SerializeField] bool initOnAwake = true;

        public bool IsAvailable { get; private set; }
        public string StatusMessage { get; private set; } = "Steam not initialized.";
        public Lobby? CurrentLobby { get; private set; }
        public SteamId LocalSteamId => SteamClient.IsValid ? SteamClient.SteamId : default;
        public string LocalPersonaName =>
            SteamClient.IsValid ? SteamClient.Name : "Offline";

        public event Action<string> StatusChanged;
        public event Action LobbyChanged;
        /// <summary>Fired when user accepts a Steam game invite (overlay / client toast).</summary>
        public event Action PendingInviteReceived;

        void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }

            Instance = this;
            if (dontDestroyOnLoad)
                DontDestroyOnLoad(gameObject);

            if (initOnAwake)
                EnsureInitialized();
        }

        void Update()
        {
            if (IsAvailable && SteamClient.IsValid)
                SteamClient.RunCallbacks();
        }

        void OnDestroy()
        {
            if (Instance == this)
                Instance = null;

            UnhookCallbacks();
            LeaveLobbyImmediate();
            // Do not Shutdown Steam here if Domain reload — OnApplicationQuit handles full exit.
        }

        void OnApplicationQuit()
        {
            // Network first — FacepunchTransport must close sockets while Steam is still valid.
            NetworkShutdown.TryShutdown();

            LeaveLobbyImmediate();
            if (SteamClient.IsValid)
            {
                try
                {
                    SteamClient.Shutdown();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[SteamSession] Shutdown: {e.Message}");
                }
            }

            IsAvailable = false;
        }

        public bool EnsureInitialized()
        {
            if (IsAvailable && SteamClient.IsValid)
                return true;

            try
            {
                // asyncCallbacks: false — we pump RunCallbacks ourselves.
                SteamClient.Init(steamAppId, asyncCallbacks: false);
                IsAvailable = SteamClient.IsValid;
                if (!IsAvailable)
                {
                    SetStatus("Steam init failed (is Steam running? app id 480 Spacewar).");
                    return false;
                }

                SteamNetworkingUtils.InitRelayNetworkAccess();
                HookCallbacks();
                // Cold-start: Steam launches with +connect_lobby when accepting an invite
                // while the game was not running. OnGameLobbyJoinRequested alone is not enough.
                TryParseConnectLobbyCommandLine();
                SetStatus($"Steam ready: {LocalPersonaName} ({LocalSteamId})");
                Debug.Log($"[SteamSession] Init OK app={steamAppId} user={LocalPersonaName} id={LocalSteamId}");
                return true;
            }
            catch (Exception e)
            {
                IsAvailable = false;
                SetStatus($"Steam unavailable: {e.Message}");
                Debug.LogWarning($"[SteamSession] Init failed: {e.Message}");
                return false;
            }
        }

        void HookCallbacks()
        {
            SteamMatchmaking.OnLobbyMemberJoined += OnLobbyMemberJoined;
            SteamMatchmaking.OnLobbyMemberLeave += OnLobbyMemberLeave;
            SteamMatchmaking.OnLobbyMemberDisconnected += OnLobbyMemberLeave; // crashed or lost Steam, instead of leaving
            SteamMatchmaking.OnLobbyMemberKicked += OnLobbyMemberRemoved;
            SteamMatchmaking.OnLobbyEntered += OnLobbyEntered;
            SteamMatchmaking.OnLobbyDataChanged += OnLobbyDataChanged;
            SteamFriends.OnGameLobbyJoinRequested += OnGameLobbyJoinRequested;
            SteamFriends.OnGameRichPresenceJoinRequested += OnRichPresenceJoinRequested;
            SteamFriends.OnFriendRichPresenceUpdate += OnFriendPresenceChanged;
        }

        void UnhookCallbacks()
        {
            SteamMatchmaking.OnLobbyMemberJoined -= OnLobbyMemberJoined;
            SteamMatchmaking.OnLobbyMemberLeave -= OnLobbyMemberLeave;
            SteamMatchmaking.OnLobbyMemberDisconnected -= OnLobbyMemberLeave;
            SteamMatchmaking.OnLobbyMemberKicked -= OnLobbyMemberRemoved;
            SteamMatchmaking.OnLobbyEntered -= OnLobbyEntered;
            SteamMatchmaking.OnLobbyDataChanged -= OnLobbyDataChanged;
            SteamFriends.OnGameLobbyJoinRequested -= OnGameLobbyJoinRequested;
            SteamFriends.OnGameRichPresenceJoinRequested -= OnRichPresenceJoinRequested;
            SteamFriends.OnFriendRichPresenceUpdate -= OnFriendPresenceChanged;
        }

        public async Task<bool> CreateHostLobbyAsync()
        {
            if (!EnsureInitialized())
                return false;

            LeaveLobbyImmediate();

            int max = GetMaxPlayers();
            SetStatus("Opening lobby…");
            try
            {
                var result = await SteamMatchmaking.CreateLobbyAsync(max);
                if (!result.HasValue)
                {
                    SetStatus("CreateLobby failed.");
                    return false;
                }

                var lobby = result.Value;
                lobby.SetJoinable(true);
                // Public so the FRIENDS list's search can find it and a friend of a guest can use Join Game (friends-only
                // lobbies are hidden from searches). The menu only ever lists friends' lobbies, and only clients that
                // join the lobby can connect (FacepunchTransport checks membership).
                lobby.SetPublic();
                lobby.SetData(LobbyGameKey, LobbyGameValue);
                lobby.SetData(LobbyVersionKey, LobbyVersion);
                lobby.SetData(LobbyInFarmKey, "0"); // waiting room until host Start Game
                lobby.SetData(LobbyHostKey, LocalSteamId.Value.ToString());
                lobby.SetData(LobbyPlayersKey, "1");
                CurrentLobby = lobby;
                ApplyLobbyRichPresence(lobby, inFarm: false);
                SetStatus("Lobby ready. Invite your friends!");
                LobbyChanged?.Invoke();
                Debug.Log($"[SteamSession] Host lobby {lobby.Id} owner={lobby.Owner.Id}");
                return true;
            }
            catch (Exception e)
            {
                SetStatus($"CreateLobby error: {e.Message}");
                Debug.LogError($"[SteamSession] {e}");
                return false;
            }
        }

        public async Task<bool> JoinLobbyAsync(SteamId lobbyId)
        {
            if (!EnsureInitialized())
                return false;

            LeaveLobbyImmediate();
            SetStatus("Joining lobby…");
            try
            {
                var result = await SteamMatchmaking.JoinLobbyAsync(lobbyId);
                if (!result.HasValue)
                {
                    SetStatus("JoinLobby failed.");
                    return false;
                }

                CurrentLobby = result.Value;
                ApplyLobbyRichPresence(result.Value, inFarm: false); // friends of clients can join too
                SetStatus("Joined lobby. Connecting to host…");
                LobbyChanged?.Invoke();
                return true;
            }
            catch (Exception e)
            {
                SetStatus($"JoinLobby error: {e.Message}");
                Debug.LogError($"[SteamSession] {e}");
                return false;
            }
        }

        // ---------- Friend lobbies (the main menu's FRIENDS list) ----------

        /// <summary>A Slap Soccer lobby a Steam friend is in.</summary>
        public struct FriendLobby
        {
            public SteamId Id;
            public string FriendName;
            public int Members, MaxMembers;
            public bool InMatch;
        }

        public readonly List<FriendLobby> FriendLobbies = new List<FriendLobby>();
        const float FriendScanSeconds = 2f, LobbyQuerySeconds = 8f;
        float nextFriendScan, nextLobbyQuery;
        bool queryRunning;
        readonly List<Lobby> queryHits = new List<Lobby>();
        readonly Dictionary<ulong, float> dataRequestedAt = new Dictionary<ulong, float>();
        readonly Dictionary<ulong, string> friendNames = new Dictionary<ulong, string>();
        readonly HashSet<ulong> listedLobbies = new HashSet<ulong>();

        /// <summary>Call while the menu shows the list: throttled, so friends' new lobbies pop up by themselves within a few seconds.</summary>
        public void PollFriendLobbies()
        {
            if (!IsAvailable || !SteamClient.IsValid) { FriendLobbies.Clear(); return; }
            if (Time.unscaledTime >= nextLobbyQuery && !queryRunning) _ = QueryLobbiesAsync();
            if (Time.unscaledTime >= nextFriendScan) ScanFriendLobbies();
        }

        /// <summary>
        /// Two sources. Friends' own presence is instant, but only shows the lobbies Steam reports for them. The lobby
        /// search catches the rest: every open lobby publishes its host, which we match against the friends list.
        /// </summary>
        void ScanFriendLobbies()
        {
            nextFriendScan = Time.unscaledTime + FriendScanSeconds;
            FriendLobbies.Clear();
            listedLobbies.Clear();
            friendNames.Clear();
            try
            {
                foreach (var f in SteamFriends.GetFriends())
                {
                    if (f.IsMe || f.IsBlocked) continue;
                    friendNames[f.Id.Value] = f.Name;
                    if (!f.IsPlayingThisGame) continue;
                    ulong id = LobbyOf(f);
                    if (id == 0) continue;
                    var lobby = new Lobby(id);
                    // App 480 is shared: the data says whether this is a Slap Soccer lobby. It arrives a moment after the request.
                    if (lobby.GetData(LobbyGameKey) == LobbyGameValue) AddFriendLobby(lobby, f.Name);
                    else RequestLobbyData(lobby);
                }
                foreach (var lobby in queryHits)
                    if (ulong.TryParse(lobby.GetData(LobbyHostKey), out ulong host) && friendNames.TryGetValue(host, out string name))
                        AddFriendLobby(lobby, name);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SteamSession] Friend lobbies: {e.Message}");
            }
            FriendLobbies.Sort((a, b) => string.CompareOrdinal(a.FriendName, b.FriendName));
        }

        static ulong LobbyOf(Friend f)
        {
            var game = f.GameInfo;
            if (game.HasValue && game.Value.Lobby.HasValue) return game.Value.Lobby.Value.Id.Value;
            return TryParseConnectString(f.GetRichPresence("connect"), out ulong id) ? id : 0;
        }

        void RequestLobbyData(Lobby lobby)
        {
            ulong id = lobby.Id.Value;
            if (dataRequestedAt.TryGetValue(id, out float at) && Time.unscaledTime - at < 4f) return;
            dataRequestedAt[id] = Time.unscaledTime;
            lobby.Refresh();
        }

        void AddFriendLobby(Lobby lobby, string friendName)
        {
            if (lobby.GetData(LobbyVersionKey) != LobbyVersion || !listedLobbies.Add(lobby.Id.Value)) return;
            if (!int.TryParse(lobby.GetData(LobbyPlayersKey), out int members)) members = lobby.MemberCount;
            // GetData reads Steam's local copy, which only lobby members get updates to. Ask again, or the list keeps the count from when it was first seen.
            RequestLobbyData(lobby);
            FriendLobbies.Add(new FriendLobby
            {
                Id = lobby.Id,
                FriendName = friendName,
                Members = members,
                MaxMembers = lobby.MaxMembers > 0 ? lobby.MaxMembers : GetMaxPlayers(),
                InMatch = lobby.GetData(LobbyInFarmKey) == "1",
            });
        }

        async Task QueryLobbiesAsync()
        {
            queryRunning = true;
            nextLobbyQuery = Time.unscaledTime + LobbyQuerySeconds;
            try
            {
                var list = await SteamMatchmaking.LobbyList
                    .FilterDistanceWorldwide()
                    .WithKeyValue(LobbyGameKey, LobbyGameValue)
                    .WithKeyValue(LobbyVersionKey, LobbyVersion)
                    .WithSlotsAvailable(1)
                    .WithMaxResults(50)
                    .RequestAsync();
                queryHits.Clear();
                if (list != null) queryHits.AddRange(list);
                nextFriendScan = 0f;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SteamSession] Lobby search: {e.Message}");
            }
            finally { queryRunning = false; }
        }

        void OnFriendPresenceChanged(Friend friend) => nextFriendScan = 0f;

        /// <summary>The Steam overlay is only there when Steam launched the game (not in the editor or a double-clicked exe).</summary>
        public bool IsOverlayAvailable
        {
            get
            {
                try { return SteamClient.IsValid && SteamUtils.IsOverlayEnabled; }
                catch (Exception e) { Debug.LogWarning($"[SteamSession] IsOverlayEnabled: {e.Message}"); return false; }
            }
        }

        /// <summary>Steam's own invite sheet. Without the overlay this API would pop the desktop client, so check IsOverlayAvailable first.</summary>
        public void OpenInviteOverlay()
        {
            if (!CurrentLobby.HasValue || !IsOverlayAvailable) return;
            SteamFriends.OpenGameInviteOverlay(CurrentLobby.Value.Id);
        }

        /// <summary>Steam's friends list (Join Game lives there), same overlay caveat.</summary>
        public void OpenFriendsOverlay()
        {
            if (IsOverlayAvailable) SteamFriends.OpenOverlay("friends");
        }

        /// <summary>Direct Steam lobby invite (no overlay). Friend gets a Steam toast / Join.</summary>
        public bool InviteFriend(SteamId friendId)
        {
            if (!CurrentLobby.HasValue || !SteamClient.IsValid)
            {
                SetStatus("No active lobby to invite into.");
                return false;
            }

            try
            {
                bool ok = CurrentLobby.Value.InviteFriend(friendId);
                string who = new Friend(friendId).Name;
                SetStatus(ok ? $"Invite sent to {who}." : $"Couldn't invite {who} (is Steam connected?).");
                Debug.Log($"[SteamSession] InviteFriend {friendId} → {ok}");
                return ok;
            }
            catch (Exception e)
            {
                SetStatus($"InviteFriend error: {e.Message}");
                return false;
            }
        }

        public bool InviteFriend(Friend friend) => InviteFriend(friend.Id);

        /// <summary>Online / available friends for in-menu invite buttons.</summary>
        public List<Friend> GetOnlineFriends(int max = 32)
        {
            var result = new List<Friend>();
            if (!SteamClient.IsValid)
                return result;

            try
            {
                foreach (var f in SteamFriends.GetFriends())
                {
                    if (f.IsMe || f.IsBlocked)
                        continue;
                    if (!(f.IsOnline || f.IsAway || f.IsBusy || f.IsSnoozing || f.IsPlayingThisGame))
                        continue;
                    result.Add(f);
                    if (result.Count >= max)
                        break;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SteamSession] GetOnlineFriends: {e.Message}");
            }

            // Whoever's already in the game first, then by name.
            result.Sort((a, b) => a.IsPlayingThisGame != b.IsPlayingThisGame
                ? (a.IsPlayingThisGame ? -1 : 1)
                : string.CompareOrdinal(a.Name, b.Name));
            return result;
        }

        void ApplyLobbyRichPresence(Lobby lobby, bool inFarm)
        {
            try
            {
                // Lets friends use Join Game from the Steam friends list when overlay works.
                // Keep +connect_lobby while in farm so cold-start mid-match joins work.
                SteamFriends.SetRichPresence(
                    "status",
                    inFarm ? "Slap Soccer — in match (joinable)" : "Slap Soccer lobby");
                SteamFriends.SetRichPresence("connect", $"+connect_lobby {lobby.Id}");
                SteamFriends.SetRichPresence("steam_display", "#StatusFull");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SteamSession] Rich presence: {e.Message}");
            }
        }

        /// <summary>
        /// Steam cold-start: process was launched because user accepted an invite / Join Game.
        /// Args look like: <c>+connect_lobby 10977…</c>
        /// </summary>
        public bool TryParseConnectLobbyCommandLine()
        {
            var args = System.Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.IsNullOrEmpty(a))
                    continue;

                // +connect_lobby <id>
                if (a == "+connect_lobby" || a == "connect_lobby")
                {
                    if (i + 1 < args.Length &&
                        ulong.TryParse(args[i + 1].Trim(), out ulong id) &&
                        id != 0)
                    {
                        QueuePendingJoin(id, "command-line +connect_lobby");
                        return true;
                    }
                }

                // +connect_lobby=<id> or connect_lobby=<id>
                const string prefixPlus = "+connect_lobby=";
                const string prefixBare = "connect_lobby=";
                if (a.StartsWith(prefixPlus, StringComparison.OrdinalIgnoreCase) ||
                    a.StartsWith(prefixBare, StringComparison.OrdinalIgnoreCase))
                {
                    int eq = a.IndexOf('=');
                    if (eq >= 0 &&
                        ulong.TryParse(a.Substring(eq + 1).Trim(), out ulong id2) &&
                        id2 != 0)
                    {
                        QueuePendingJoin(id2, "command-line connect_lobby=");
                        return true;
                    }
                }
            }

            return false;
        }

        void QueuePendingJoin(SteamId lobbyId, string source)
        {
            // Do not steal a host out of their own lobby into another Spacewar session.
            if (CurrentLobby.HasValue && CurrentLobby.Value.Id == lobbyId)
            {
                Debug.Log($"[SteamSession] Pending join {lobbyId} ignored — already in that lobby ({source}).");
                return;
            }

            PendingJoinLobbyId = lobbyId;
            SetStatus("Invite accepted. Joining…");
            Debug.Log($"[SteamSession] Pending join lobby={lobbyId} source={source}");
            try
            {
                PendingInviteReceived?.Invoke();
            }
            catch (Exception e)
            {
                Debug.LogError($"[SteamSession] PendingInviteReceived handler: {e}");
            }
        }

        /// <summary>The "+connect_lobby 1097…" form our rich presence publishes.</summary>
        static bool TryParseConnectString(string connect, out ulong lobbyId)
        {
            lobbyId = 0;
            if (string.IsNullOrEmpty(connect)) return false;
            int space = connect.LastIndexOf(' ');
            return connect.Contains("connect_lobby") && ulong.TryParse(connect.Substring(space + 1).Trim(), out lobbyId) && lobbyId != 0;
        }

        public void LeaveLobby()
        {
            LeaveLobbyImmediate();
            SetStatus("Left lobby.");
            LobbyChanged?.Invoke();
        }

        void LeaveLobbyImmediate()
        {
            if (CurrentLobby.HasValue)
            {
                try
                {
                    CurrentLobby.Value.Leave();
                }
                catch
                {
                    // ignored
                }

                CurrentLobby = null;
                try { SteamFriends.ClearRichPresence(); } catch { /* Steam gone */ } // no dead "Join Game" for friends
            }
        }

        public SteamId? GetHostSteamId()
        {
            if (!CurrentLobby.HasValue)
                return null;
            var owner = CurrentLobby.Value.Owner;
            if (owner.Id == 0)
                return null;
            return owner.Id;
        }

        void OnLobbyMemberJoined(Lobby lobby, Friend friend)
        {
            Debug.Log($"[SteamSession] Lobby member joined: {friend.Name}");
            if (CurrentLobby.HasValue && lobby.Id == CurrentLobby.Value.Id)
            {
                CurrentLobby = lobby;
                PublishPlayerCount(lobby);
                LobbyChanged?.Invoke();
            }
        }

        void OnLobbyMemberLeave(Lobby lobby, Friend friend)
        {
            Debug.Log($"[SteamSession] Lobby member left: {friend.Name}");
            if (CurrentLobby.HasValue && lobby.Id == CurrentLobby.Value.Id)
            {
                CurrentLobby = lobby;
                PublishPlayerCount(lobby);
                LobbyChanged?.Invoke();
            }
        }

        void OnLobbyMemberRemoved(Lobby lobby, Friend friend, Friend by) => OnLobbyMemberLeave(lobby, friend);

        void PublishPlayerCount(Lobby lobby)
        {
            if (lobby.Owner.Id == LocalSteamId) lobby.SetData(LobbyPlayersKey, lobby.MemberCount.ToString());
        }

        void OnLobbyEntered(Lobby lobby)
        {
            CurrentLobby = lobby;
            LobbyChanged?.Invoke();
        }

        void OnLobbyDataChanged(Lobby lobby)
        {
            if (!CurrentLobby.HasValue || lobby.Id != CurrentLobby.Value.Id)
                return;
            CurrentLobby = lobby;
            LobbyChanged?.Invoke();
        }

        /// <summary>True when host has pressed Start Game (farm live; mid-session join allowed).</summary>
        public bool IsGameStarted
        {
            get
            {
                if (!CurrentLobby.HasValue)
                    return false;
                string v = CurrentLobby.Value.GetData(LobbyInFarmKey);
                return v == "1" || v == "true";
            }
        }

        /// <summary>Host only: mark farm session started so waiting clients (and late joiners) enter the farm.</summary>
        public void SetGameStarted(bool started)
        {
            if (!CurrentLobby.HasValue || !SteamClient.IsValid)
                return;

            try
            {
                var lobby = CurrentLobby.Value;
                if (lobby.Owner.Id != LocalSteamId)
                {
                    Debug.LogWarning("[SteamSession] SetGameStarted ignored — not lobby owner.");
                    return;
                }

                // Keep late Steam joins working after Start Game.
                lobby.SetJoinable(true);
                lobby.SetData(LobbyInFarmKey, started ? "1" : "0");
                CurrentLobby = lobby;
                ApplyLobbyRichPresence(lobby, inFarm: started);
                LobbyChanged?.Invoke();
                Debug.Log($"[SteamSession] Lobby in_farm={started} joinable=true");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SteamSession] SetGameStarted: {e.Message}");
            }
        }

        /// <summary>Steam lobby members for the waiting-room roster (name + id).</summary>
        public List<(string name, SteamId id, bool isHost)> GetLobbyMembers()
        {
            var result = new List<(string, SteamId, bool)>();
            if (!CurrentLobby.HasValue)
                return result;

            try
            {
                var lobby = CurrentLobby.Value;
                var ownerId = lobby.Owner.Id;
                foreach (var member in lobby.Members)
                {
                    result.Add((member.Name, member.Id, member.Id == ownerId));
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SteamSession] GetLobbyMembers: {e.Message}");
            }

            return result;
        }

        /// <summary>Refresh CurrentLobby from Steam and notify UI (member list / in_farm).</summary>
        public void RefreshCurrentLobbySnapshot()
        {
            if (!CurrentLobby.HasValue || !SteamClient.IsValid)
                return;
            try
            {
                // Facepunch Lobby is a struct; re-read via Id if needed — Members/GetData use live state.
                LobbyChanged?.Invoke();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SteamSession] RefreshCurrentLobbySnapshot: {e.Message}");
            }
        }

        void OnGameLobbyJoinRequested(Lobby lobby, SteamId friendId)
        {
            Debug.Log($"[SteamSession] GameLobbyJoinRequested lobby={lobby.Id} from={friendId}");

            // Host of a live lobby must not jump into another Spacewar lobby (App 480 is shared).
            if (CurrentLobby.HasValue &&
                CurrentLobby.Value.Owner.Id == LocalSteamId &&
                CurrentLobby.Value.Id != lobby.Id)
            {
                Debug.LogWarning(
                    $"[SteamSession] Ignoring join request for {lobby.Id} — we own lobby {CurrentLobby.Value.Id}.");
                SetStatus("Ignored an invite: you're hosting a lobby right now.");
                return;
            }

            QueuePendingJoin(lobby.Id, $"invite from {friendId}");
        }

        /// <summary>Join Game on a friend in the Steam overlay while the game runs: Steam hands us our own connect string.</summary>
        void OnRichPresenceJoinRequested(Friend friend, string connect)
        {
            Debug.Log($"[SteamSession] Rich presence join from {friend.Name}");
            if (TryParseConnectString(connect, out ulong id)) QueuePendingJoin(id, $"join game on {friend.Name}");
        }

        /// <summary>Set when user accepts a Steam invite; menu/session consumes it.</summary>
        public SteamId? PendingJoinLobbyId { get; set; }

        /// <summary>
        /// Read live <c>in_farm</c> from the current lobby (may lag a moment after JoinLobby).
        /// </summary>
        public bool RefreshIsGameStarted()
        {
            if (!CurrentLobby.HasValue)
                return false;
            try
            {
                // GetData hits Steam live state; re-read key explicitly.
                string v = CurrentLobby.Value.GetData(LobbyInFarmKey);
                bool started = v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
                Debug.Log($"[SteamSession] RefreshIsGameStarted in_farm='{v}' → {started}");
                return started;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SteamSession] RefreshIsGameStarted: {e.Message}");
                return IsGameStarted;
            }
        }

        void SetStatus(string msg)
        {
            StatusMessage = msg;
            StatusChanged?.Invoke(msg);
            Debug.Log($"[SteamSession] {msg}");
        }

        int GetMaxPlayers() => Mathf.Clamp(maxPlayers, 2, 12);

#if UNITY_EDITOR
        public void EditorSetAppId(uint appId) => steamAppId = appId;
#endif
    }
}
