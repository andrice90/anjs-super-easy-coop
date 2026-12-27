using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Data;
using UnityEngine;

namespace EasyCoop.Steam
{
    /// <summary>
    /// Steam lobbies, invites and friends' games. Adapted from Slap Soccer. Works with app 480 (Valve's Spacewar) until the game
    /// has an ID of its own; every PC needs its own Steam account, and one account can't join itself.
    /// </summary>
    public sealed class SteamLobbies : ICoopOnlineService
    {
        const string GameKey = "game", VersionKey = "v", PlayingKey = "playing", HostKey = "host", PlayersKey = "players";
        const float ScanSeconds = 2f, SearchSeconds = 8f, AskAgainSeconds = 4f;

        readonly Dictionary<ulong, float> askedAt = new Dictionary<ulong, float>();
        readonly Dictionary<ulong, string> friendNames = new Dictionary<ulong, string>();
        readonly List<CoopFriendGame> games = new List<CoopFriendGame>();
        readonly List<Lobby> found = new List<Lobby>();
        Lobby? lobby;
        ulong pendingJoin;
        int attempt; // counts hosts, joins and leaves, so a slow answer from Steam to an old one is dropped
        float nextScan, nextSearch;
        bool searching, hosting, startedSteam;
        string published = "";

        public string Name => "STEAM";
        public bool Ready { get; private set; }
        public string Status { get; private set; } = "";
        public string PlayerName => Ready ? SteamClient.Name : "";
        public bool InLobby => lobby.HasValue;
        static string Version => Coop.Config.Protocol.ToString();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            if (!Coop.Available || !Coop.Config.Steam) return;
            var steam = new SteamLobbies();
            Coop.OnlineService = steam;
            steam.Init();
            Application.quitting += steam.Quit;
        }

        void Init()
        {
            try
            {
                if (!SteamClient.IsValid) // a game that had Steam already keeps its own start, callbacks and shutdown
                {
                    SteamClient.Init(Coop.Config.SteamAppId, asyncCallbacks: false); // Tick runs the callbacks, on the main thread
                    startedSteam = true;
                }
                Ready = SteamClient.IsValid;
                SteamNetworkingUtils.InitRelayNetworkAccess();
            }
            catch (Exception e)
            {
                Status = "STEAM ISN'T RUNNING";
                CoopLog.Warn("Steam: " + e.Message);
                return;
            }
            SteamMatchmaking.OnLobbyMemberJoined += OnMember;
            SteamMatchmaking.OnLobbyMemberLeave += OnMember;
            SteamMatchmaking.OnLobbyMemberDisconnected += OnMember; // crashed or lost Steam, rather than leaving
            SteamFriends.OnGameLobbyJoinRequested += OnInvite;
            SteamFriends.OnGameRichPresenceJoinRequested += OnJoinGame;
            // Accepting an invite while the game isn't running starts it with the lobby on the command line.
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out ulong id)) pendingJoin = id;
        }

        void Quit()
        {
            if (!Ready) return;
            SteamMatchmaking.OnLobbyMemberJoined -= OnMember;
            SteamMatchmaking.OnLobbyMemberLeave -= OnMember;
            SteamMatchmaking.OnLobbyMemberDisconnected -= OnMember;
            SteamFriends.OnGameLobbyJoinRequested -= OnInvite;
            SteamFriends.OnGameRichPresenceJoinRequested -= OnJoinGame;
            // The network first: its sockets have to close while Steam is still there.
            if (Coop.Available) Coop.Session.LeaveOnline();
            Leave();
            Ready = false;
            if (startedSteam) SteamClient.Shutdown();
        }

        public void Tick()
        {
            if (!Ready) return;
            if (startedSteam) SteamClient.RunCallbacks();
            if (pendingJoin != 0) { ulong id = pendingJoin; pendingJoin = 0; Join(id); }
            if (!hosting || !lobby.HasValue) return;
            var s = Coop.Session;
            string now = s.Seats.Count + (s.Phase == CoopPhase.Playing ? "1" : "0");
            if (now == published) return;
            published = now;
            lobby.Value.SetData(PlayersKey, s.Seats.Count.ToString());
            lobby.Value.SetData(PlayingKey, s.Phase == CoopPhase.Playing ? "1" : "0");
        }

        // ---------- Hosting and joining ----------

        public async void Host()
        {
            if (!Ready || !Coop.Session.IsHost) return;
            Leave();
            int mine = ++attempt;
            Status = "OPENING A LOBBY...";
            try
            {
                var made = await SteamMatchmaking.CreateLobbyAsync(Coop.Config.MaxPlayers);
                if (mine != attempt) { made?.Leave(); return; }
                if (!made.HasValue) { Status = "STEAM COULDN'T OPEN A LOBBY"; return; }
                var l = made.Value;
                lobby = l;
                hosting = true;
                published = "";
                // Public, so friends' games can be searched for and a friend of a friend can use Join Game. The menu only lists
                // friends' lobbies, and only accounts in the lobby may connect.
                l.SetPublic();
                l.SetJoinable(true);
                l.SetData(GameKey, Coop.Config.GameId); // app 480 is shared by every game in testing: this tells ours apart
                l.SetData(VersionKey, Version);
                l.SetData(HostKey, SteamClient.SteamId.Value.ToString());
                if (!Coop.Session.HostOnline(SteamTransport.Host(IsMember), out string error)) { Leave(); Status = error; return; }
                ShowJoinGame();
                Status = "INVITE YOUR FRIENDS";
            }
            catch (Exception e) { Failed("open a lobby", e); }
        }

        public async void Join(ulong id)
        {
            if (!Ready || (hosting && lobby.HasValue && lobby.Value.Id == id)) return;
            Coop.Session.LeaveOnline();
            Leave();
            int mine = ++attempt;
            Status = "JOINING...";
            try
            {
                var joined = await SteamMatchmaking.JoinLobbyAsync(id);
                if (mine != attempt) { joined?.Leave(); return; }
                if (!joined.HasValue) { Status = "THAT GAME ISN'T THERE ANY MORE"; return; }
                var l = joined.Value;
                lobby = l;
                if (l.GetData(GameKey) != Coop.Config.GameId || l.GetData(VersionKey) != Version)
                {
                    bool other = l.GetData(GameKey) != Coop.Config.GameId;
                    Leave();
                    Status = other ? "THAT'S A DIFFERENT GAME" : "DIFFERENT VERSIONS OF THE GAME";
                    return;
                }
                var host = ulong.TryParse(l.GetData(HostKey), out ulong h) ? (SteamId)h : l.Owner.Id;
                if (host == SteamClient.SteamId) { Leave(); Status = "THAT'S YOUR OWN GAME"; return; }
                if (!Coop.Session.JoinOnline(SteamTransport.Join(host), out string error)) { Leave(); Status = error; return; }
                ShowJoinGame();
                Status = "";
            }
            catch (Exception e) { Failed("join", e); }
        }

        void Failed(string what, Exception e)
        {
            CoopLog.Error("Steam couldn't " + what + ": " + e);
            Leave();
            Status = "STEAM ISN'T ANSWERING";
        }

        public void Leave()
        {
            attempt++;
            hosting = false;
            Status = "";
            if (!lobby.HasValue) return;
            var l = lobby.Value;
            lobby = null;
            if (!SteamClient.IsValid) return;
            l.Leave();
            SteamFriends.ClearRichPresence(); // or friends keep a Join Game button that goes nowhere
        }

        bool IsMember(SteamId who)
        {
            if (!lobby.HasValue) return false;
            foreach (var m in lobby.Value.Members) if (m.Id == who) return true;
            return false;
        }

        void ShowJoinGame()
        {
            SteamFriends.SetRichPresence("status", Coop.Config.Title);
            SteamFriends.SetRichPresence("connect", "+connect_lobby " + lobby.Value.Id);
        }

        void OnMember(Lobby l, Friend who) { if (lobby.HasValue && lobby.Value.Id == l.Id) lobby = l; }

        void OnInvite(Lobby l, SteamId from)
        {
            // Hosting already: an accepted invite shouldn't end the game for everyone else.
            if (hosting && Coop.Session.PeerCount > 0) { Status = "CLOSE YOUR OWN GAME FIRST"; return; }
            pendingJoin = l.Id;
        }

        void OnJoinGame(Friend from, string connect)
        {
            if (LobbyIn(connect, out ulong id) && !(hosting && Coop.Session.PeerCount > 0)) pendingJoin = id;
        }

        static bool LobbyIn(string connect, out ulong id)
        {
            id = 0;
            if (string.IsNullOrEmpty(connect) || !connect.Contains("connect_lobby")) return false;
            return ulong.TryParse(connect.Substring(connect.LastIndexOf(' ') + 1), out id) && id != 0;
        }

        // ---------- Friends ----------

        public bool HasInviteWindow => Ready && SteamUtils.IsOverlayEnabled;
        public void OpenInvite() { if (lobby.HasValue && HasInviteWindow) SteamFriends.OpenGameInviteOverlay(lobby.Value.Id); }
        public void Invite(ulong friend) { if (lobby.HasValue) Status = lobby.Value.InviteFriend(friend) ? "INVITED " + new Friend(friend).Name : "THE INVITE DIDN'T GO OUT"; }

        public List<CoopFriend> Friends()
        {
            var list = new List<CoopFriend>();
            if (!Ready) return list;
            foreach (var f in SteamFriends.GetFriends())
                if (!f.IsMe && !f.IsBlocked && f.IsOnline) list.Add(new CoopFriend { Id = f.Id, Name = f.Name, InGame = f.IsPlayingThisGame });
            list.Sort((a, b) => a.InGame != b.InGame ? (a.InGame ? -1 : 1) : string.CompareOrdinal(a.Name, b.Name));
            return list;
        }

        /// <summary>Friends' open games. Call it while the list is on screen: it looks again every few seconds.</summary>
        public List<CoopFriendGame> Games()
        {
            if (!Ready) return games;
            if (Time.unscaledTime >= nextSearch && !searching) Search();
            if (Time.unscaledTime >= nextScan) Scan();
            return games;
        }

        /// <summary>
        /// Two sources: a friend's presence is instant but doesn't always say which lobby they're in; the search is slower, and
        /// every open lobby there names its host.
        /// </summary>
        void Scan()
        {
            nextScan = Time.unscaledTime + ScanSeconds;
            games.Clear();
            friendNames.Clear();
            var listed = new HashSet<ulong>();
            foreach (var f in SteamFriends.GetFriends())
            {
                if (f.IsMe || f.IsBlocked) continue;
                friendNames[f.Id] = f.Name;
                if (!f.IsPlayingThisGame) continue;
                var at = f.GameInfo?.Lobby;
                ulong id = at.HasValue ? at.Value.Id.Value : LobbyIn(f.GetRichPresence("connect"), out ulong c) ? c : 0;
                if (id != 0) List(new Lobby(id), f.Name, listed);
            }
            foreach (var l in found)
                if (ulong.TryParse(l.GetData(HostKey), out ulong host) && friendNames.TryGetValue(host, out string name)) List(l, name, listed);
            games.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        }

        void List(Lobby l, string friend, HashSet<ulong> listed)
        {
            // From outside a lobby its data is a copy that goes stale: keep asking for a new one.
            if (!askedAt.TryGetValue(l.Id, out float asked) || Time.unscaledTime - asked > AskAgainSeconds) { askedAt[l.Id] = Time.unscaledTime; l.Refresh(); }
            if (l.GetData(GameKey) != Coop.Config.GameId || l.GetData(VersionKey) != Version || !listed.Add(l.Id)) return;
            int.TryParse(l.GetData(PlayersKey), out int players);
            games.Add(new CoopFriendGame { Lobby = l.Id, Name = friend, Players = players, MaxPlayers = Coop.Config.MaxPlayers, Playing = l.GetData(PlayingKey) == "1" });
        }

        async void Search()
        {
            searching = true;
            nextSearch = Time.unscaledTime + SearchSeconds;
            try
            {
                var list = await SteamMatchmaking.LobbyList.FilterDistanceWorldwide().WithKeyValue(GameKey, Coop.Config.GameId).WithKeyValue(VersionKey, Version).WithMaxResults(50).RequestAsync();
                found.Clear();
                if (list != null) found.AddRange(list);
                nextScan = 0f;
            }
            catch (Exception e) { CoopLog.Warn("Steam's lobby search: " + e.Message); }
            finally { searching = false; }
        }
    }
}
