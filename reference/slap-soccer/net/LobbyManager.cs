using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>
    /// Showdown = the final whistle went and the top two slappers are in ULTIMATE SLAPPER; then
    /// Ended = the result screen shows until the host picks rematch or lobby.
    /// TeamVote = the players are on the pitch, frozen, for the pre-match team name vote and team intros (TeamNaming).
    /// HowTo = before that, on a lobby's first match: SLAP SCHOOL, the how-to-play cards everyone has to press GOT IT on (HowToPlay).
    /// New values go on the end: the phones and peers read these by number and by name.
    /// </summary>
    public enum GamePhase : byte { Lobby, Playing, Ended, Showdown, TeamVote, HowTo }

    public struct LobbyPlayer : INetworkSerializable, IEquatable<LobbyPlayer>
    {
        public const int NoTeam = -1;

        public ulong ClientId;
        public FixedString64Bytes Name;
        public int Team;
        public bool IsBot;
        /// <summary>Plays from a phone: a human with no netcode connection, whose character lives on the host. ClientId is made up.</summary>
        public bool IsPhone;

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref ClientId);
            s.SerializeValue(ref Name);
            s.SerializeValue(ref Team);
            s.SerializeValue(ref IsBot);
            s.SerializeValue(ref IsPhone);
        }

        public bool Equals(LobbyPlayer o) => ClientId == o.ClientId && Name.Equals(o.Name) && Team == o.Team && IsBot == o.IsBot && IsPhone == o.IsPhone;
    }

    /// <summary>
    /// Server-owned lobby: roster (name + chosen team), game phase, and spawning of player
    /// characters when the host starts the match. Players pick their own team; late joiners
    /// drop into a running match as soon as they pick one.
    /// </summary>
    public class LobbyManager : NetworkBehaviour
    {
        public static LobbyManager Instance { get; private set; }

        public const int MaxPerTeam = 6;
        const ulong BotIdBase = ulong.MaxValue - 1000;
        const ulong PhoneIdBase = ulong.MaxValue - 2000;

        public GameObject CharacterPrefab;

        public readonly NetworkVariable<GamePhase> Phase = new NetworkVariable<GamePhase>(GamePhase.Lobby);
        public NetworkList<LobbyPlayer> Players;
        /// <summary>Goals needed to win (0 = endless). Host picks it in the lobby.</summary>
        public readonly NetworkVariable<int> GoalTarget = new NetworkVariable<int>(5);
        /// <summary>Host setting: when off, teammates' slaps don't land.</summary>
        public readonly NetworkVariable<bool> FriendlyFire = new NetworkVariable<bool>(true);
        /// <summary>Host setting: players suggest and vote on team names before kick-off.</summary>
        public readonly NetworkVariable<bool> VoteTeamNames = new NetworkVariable<bool>(true);
        /// <summary>Host setting, per lobby: the top two slappers settle it in ULTIMATE SLAPPER after the match. Off = straight to the results.</summary>
        public readonly NetworkVariable<bool> SlapBattle = new NetworkVariable<bool>(true);
        /// <summary>The host's pick: a map index, or MapDirector.MapCount for RANDOM.</summary>
        public readonly NetworkVariable<byte> MapChoice = new NetworkVariable<byte>();
        /// <summary>The map on show (RANDOM is rolled at each match's start).</summary>
        public readonly NetworkVariable<byte> ActiveMap = new NetworkVariable<byte>();
        /// <summary>Custom team names ("" = plain BLUE / RED). Set by the vote, cleared back in the lobby.</summary>
        public readonly NetworkVariable<FixedString4096Bytes> TeamNameBlue = new NetworkVariable<FixedString4096Bytes>();
        public readonly NetworkVariable<FixedString4096Bytes> TeamNameRed = new NetworkVariable<FixedString4096Bytes>();
        /// <summary>SlapTuning as JSON: the host's numbers for everyone. Owners work out their own hits, so all peers must agree.</summary>
        public readonly NetworkVariable<FixedString4096Bytes> Tuning = new NetworkVariable<FixedString4096Bytes>();
        /// <summary>Winning team of the last match (valid while Phase is Ended).</summary>
        public readonly NetworkVariable<int> Winner = new NetworkVariable<int>(-1);
        /// <summary>Server time the kickoff intro starts (BLUES VS REDS, 3-2-1, GO). Same instant on every peer.</summary>
        public readonly NetworkVariable<double> IntroStart = new NetworkVariable<double>(-1);
        [Tooltip("Lead time so every client has the intro start before it begins (keeps the music beat in sync).")]
        public float IntroLead = 0.35f;

        /// <summary>Lobby choices for GoalTarget, in stepper order (0 = endless).</summary>
        public static readonly int[] GoalTargetOptions = { 1, 2, 3, 5, 7, 10, 15, 20, 25, 0 };

        readonly Dictionary<ulong, NetworkObject> spawned = new Dictionary<ulong, NetworkObject>();
        int botCount, phoneCount;
        /// <summary>Server: the host's PC is just the TV (a couch session). It stays off the teams unless it joins one.</summary>
        [System.NonSerialized] public bool HostWatches;

        void Awake()
        {
            Instance = this;
            Players = new NetworkList<LobbyPlayer>();
        }

        public override void OnNetworkSpawn()
        {
            if (IsServer)
            {
                // In-scene NetworkVariables keep their values across Shutdown -> StartHost: start clean.
                Phase.Value = GamePhase.Lobby;
                Players.Clear();
                Winner.Value = -1;
                IntroStart.Value = -1;
                botCount = phoneCount = 0;
                lastTeamPick.Clear();
                spawned.Clear();
                ClearTeamNames();
                PublishTuning();
                // The host's last settings.
                GoalTarget.Value = Array.IndexOf(GoalTargetOptions, SlapSettings.HostGoalTarget) >= 0 ? SlapSettings.HostGoalTarget : 5;
                FriendlyFire.Value = SlapSettings.HostFriendlyFire;
                VoteTeamNames.Value = SlapSettings.HostVoteTeamNames;
                SlapBattle.Value = true; // on for every new lobby
                if (MatchEventDirector.Instance != null) MatchEventDirector.Instance.IncludeAll(); // so are all the events
                MapChoice.Value = (byte)(SlapSettings.HostMap == SlapSettings.RandomMap ? MapDirector.MapCount : Mathf.Clamp(SlapSettings.HostMap, 0, MapDirector.MapCount - 1));
                RollMap();
                NetworkManager.OnClientDisconnectCallback += OnClientDisconnected;
                MatchManager.MatchWon += FinishMatch;
            }
            GoalTarget.OnValueChanged += OnGoalTargetChanged;
            ApplyGoalTarget(GoalTarget.Value);
            IntroStart.OnValueChanged += OnIntroChanged;
            ApplyIntro(IntroStart.Value);
            FriendlyFire.OnValueChanged += OnFriendlyFireChanged;
            MatchManager.FriendlyFire = FriendlyFire.Value;
            TeamNameBlue.OnValueChanged += OnBlueNameChanged;
            TeamNameRed.OnValueChanged += OnRedNameChanged;
            MatchManager.SetTeamName(0, TeamNameBlue.Value.ToString());
            MatchManager.SetTeamName(1, TeamNameRed.Value.ToString());
            if (!IsServer)
            {
                Tuning.OnValueChanged += OnTuningChanged;
                SlapTuning.ApplyFromHost(Tuning.Value.ToString());
            }
            // Every peer with a local player (host included) introduces itself.
            if (IsClient) RegisterRpc(SlapNetworkSession.LocalPlayerName);
        }

        public override void OnNetworkDespawn()
        {
            StopAllCoroutines();
            transitionPending = false;
            if (NetworkManager != null) NetworkManager.OnClientDisconnectCallback -= OnClientDisconnected;
            MatchManager.MatchWon -= FinishMatch;
            GoalTarget.OnValueChanged -= OnGoalTargetChanged;
            IntroStart.OnValueChanged -= OnIntroChanged;
            FriendlyFire.OnValueChanged -= OnFriendlyFireChanged;
            MatchManager.FriendlyFire = true;
            TeamNameBlue.OnValueChanged -= OnBlueNameChanged;
            TeamNameRed.OnValueChanged -= OnRedNameChanged;
            MatchManager.SetTeamName(0, null);
            MatchManager.SetTeamName(1, null);
            if (!IsServer)
            {
                Tuning.OnValueChanged -= OnTuningChanged;
                SlapTuning.LoadLocal();
            }
            ApplyGoalTarget(0);
            ApplyIntro(-1);
            spawned.Clear();
        }

        public bool TryGetPlayer(ulong clientId, out LobbyPlayer player)
        {
            foreach (var p in Players) if (p.ClientId == clientId) { player = p; return true; }
            player = default;
            return false;
        }

        /// <summary>Server: is this player here, over netcode or on a connected phone?</summary>
        public bool IsPresent(ulong player) =>
            NetworkManager.ConnectedClients.ContainsKey(player) || (CouchDirector.Instance != null && CouchDirector.Instance.IsHere(player));

        void OnGoalTargetChanged(int _, int v) => ApplyGoalTarget(v);
        void OnIntroChanged(double _, double v) => ApplyIntro(v);
        void OnFriendlyFireChanged(bool _, bool v) => MatchManager.FriendlyFire = v;
        void OnBlueNameChanged(FixedString4096Bytes _, FixedString4096Bytes v) => MatchManager.SetTeamName(0, v.ToString());
        void OnRedNameChanged(FixedString4096Bytes _, FixedString4096Bytes v) => MatchManager.SetTeamName(1, v.ToString());
        void OnTuningChanged(FixedString4096Bytes _, FixedString4096Bytes v) => SlapTuning.ApplyFromHost(v.ToString());

        /// <summary>Host: send the current SlapTuning to everyone (the panel throttles this while a slider drags).</summary>
        public void PublishTuning()
        {
            if (IsServer) Tuning.Value = new FixedString4096Bytes(SlapTuning.ToJson());
        }

        /// <summary>Host: flip friendly fire (lobby / result screen only).</summary>
        public void ToggleFriendlyFire()
        {
            if (!IsServer || Phase.Value == GamePhase.Playing) return;
            FriendlyFire.Value = !FriendlyFire.Value;
            SlapSettings.HostFriendlyFire = FriendlyFire.Value;
        }

        /// <summary>Host: turn the pre-match team name vote on or off.</summary>
        public void ToggleVoteTeamNames()
        {
            if (!IsServer || Phase.Value == GamePhase.Playing) return;
            VoteTeamNames.Value = !VoteTeamNames.Value;
            SlapSettings.HostVoteTeamNames = VoteTeamNames.Value;
        }

        bool transitionPending;

        /// <summary>
        /// Server: a move everyone makes. They all get the ScreenTransition, and the change happens under it, just before the page opens.
        /// Ignored while one's already on its way.
        /// </summary>
        public void TransitionThen(Action change)
        {
            if (!IsServer || transitionPending) return;
            transitionPending = true;
            TransitionRpc();
            StartCoroutine(TransitionRoutine(change));
        }

        [Rpc(SendTo.ClientsAndHost)]
        void TransitionRpc()
        {
            // The change reaches a client some time after the host makes it: its page waits for it, instead of opening on the old screen for a moment.
            var from = Phase.Value;
            if (IsServer) ScreenTransition.Play();
            else ScreenTransition.Play(holdWhile: () => IsSpawned && Phase.Value == from);
        }

        /// <summary>
        /// Server: the host's closing the session on everyone. Same page as TransitionThen, but a client's page doesn't count on the
        /// disconnect arriving before it opens (over Steam it can take a while): under its page, the client leaves by itself.
        /// </summary>
        public void CloseSessionThen(Action leave)
        {
            if (!IsServer || transitionPending) return;
            transitionPending = true;
            ScreenTransition.Play();
            SessionClosingRpc();
            StartCoroutine(TransitionRoutine(leave));
        }

        [Rpc(SendTo.NotServer)]
        void SessionClosingRpc() => SlapNetworkSession.HostIsClosing();

        System.Collections.IEnumerator TransitionRoutine(Action change)
        {
            yield return new WaitForSecondsRealtime(ScreenTransition.SwapAfter);
            transitionPending = false;
            change();
        }

        /// <summary>Host: the map for the next match (a map index, or MapDirector.MapCount for RANDOM).</summary>
        public void ChooseMap(int choice)
        {
            if (!IsServer || Phase.Value == GamePhase.Playing || Phase.Value == GamePhase.Showdown) return;
            MapChoice.Value = (byte)Mathf.Clamp(choice, 0, MapDirector.MapCount);
            SlapSettings.HostMap = MapChoice.Value >= MapDirector.MapCount ? SlapSettings.RandomMap : MapChoice.Value;
            // On the result screen it waits for the rematch: the highlight reel plays over the live scenery.
            if (Phase.Value == GamePhase.Lobby) RollMap();
        }

        void RollMap()
        {
            int count = MapDirector.MapCount;
            ActiveMap.Value = (byte)(MapChoice.Value >= count ? UnityEngine.Random.Range(0, count) : MapChoice.Value);
        }

        /// <summary>Host: turn the end-of-match slap battle on or off.</summary>
        public void ToggleSlapBattle()
        {
            if (IsServer && Phase.Value != GamePhase.Playing) SlapBattle.Value = !SlapBattle.Value;
        }

        /// <summary>Server: the vote's result ("" = back to plain BLUE / RED).</summary>
        public void SetTeamName(int team, string name)
        {
            if (!IsServer) return;
            var value = new FixedString4096Bytes(name ?? "");
            if (team == 0) TeamNameBlue.Value = value;
            else TeamNameRed.Value = value;
        }

        void ClearTeamNames()
        {
            SetTeamName(0, "");
            SetTeamName(1, "");
        }

        static void ApplyIntro(double start)
        {
            if (MatchManager.Instance != null) MatchManager.Instance.IntroStart = start;
        }

        static void ApplyGoalTarget(int target)
        {
            if (MatchManager.Instance != null) MatchManager.Instance.GoalTarget = target;
        }

        public int CountTeam(int team)
        {
            int n = 0;
            foreach (var p in Players) if (p.Team == team) n++;
            return n;
        }

        // ---------- Client requests ----------

        /// <summary>Called by each client right after connecting.</summary>
        [Rpc(SendTo.Server)]
        public void RegisterRpc(FixedString64Bytes playerName, RpcParams rpc = default)
        {
            ulong id = rpc.Receive.SenderClientId;
            if (TryGetPlayer(id, out _)) return;
            Players.Add(new LobbyPlayer { ClientId = id, Name = playerName, Team = LobbyPlayer.NoTeam });
            Toast($"{playerName} joined");
            if (Phase.Value == GamePhase.Lobby) BalanceUnassigned(); // straight onto the smaller team; they can swap
        }

        readonly Dictionary<ulong, float> lastTeamPick = new Dictionary<ulong, float>();

        /// <summary>Clients pick freely in the lobby; mid-match they go team -> bench -> team, rate limited.</summary>
        [Rpc(SendTo.Server)]
        public void PickTeamRpc(int team, RpcParams rpc = default) => ServerPickTeam(rpc.Receive.SenderClientId, team);

        /// <summary>Server: a player (over netcode or from a phone) wants this team.</summary>
        public void ServerPickTeam(ulong id, int team)
        {
            bool inMatch = Phase.Value != GamePhase.Lobby;
            // Each mid-match switch respawns the player, so it's rate limited (the UI shows the cooldown).
            if (lastTeamPick.TryGetValue(id, out float t) && Time.unscaledTime - t < (inMatch ? TeamSwitchCooldown : 0.25f)) return;
            lastTeamPick[id] = Time.unscaledTime;
            SetTeam(id, team);
        }

        // ---------- Host actions ----------

        public const float TeamSwitchCooldown = 2f;

        int IndexOf(ulong clientId)
        {
            for (int i = 0; i < Players.Count; i++) if (Players[i].ClientId == clientId) return i;
            return -1;
        }

        public bool TeamHasBot(int team)
        {
            foreach (var p in Players) if (p.IsBot && p.Team == team) return true;
            return false;
        }

        /// <summary>A team a human can still join (free slot, or a bot to bump).</summary>
        public bool CanJoin(int team) => CountTeam(team) < MaxPerTeam || TeamHasBot(team);

        bool RemoveBot(int team)
        {
            for (int i = Players.Count - 1; i >= 0; i--)
            {
                if (!Players[i].IsBot || Players[i].Team != team) continue;
                Despawn(Players[i].ClientId);
                Players.RemoveAt(i);
                return true;
            }
            return false;
        }

        public void SetTeam(ulong clientId, int team)
        {
            if (!IsServer || team < LobbyPlayer.NoTeam || team > 1) return;
            int i = IndexOf(clientId);
            if (i < 0) return;
            var p = Players[i];
            if (p.Team == team) return;
            if (team != LobbyPlayer.NoTeam && CountTeam(team) >= MaxPerTeam)
            {
                // Humans take a bot's place; bots never bump anyone.
                if (p.IsBot || !RemoveBot(team)) return;
                i = IndexOf(clientId);
                p = Players[i];
            }
            p.Team = team;
            Players[i] = p;

            if (Phase.Value != GamePhase.Lobby)
            {
                Despawn(clientId);
                if (team != LobbyPlayer.NoTeam) Spawn(p);
                if (!p.IsBot) Toast(team == LobbyPlayer.NoTeam ? $"{p.Name} sat out" : $"{p.Name} joined {MatchManager.TeamName(team)}");
            }
        }

        void Toast(string text)
        {
            var match = MatchManager.Instance;
            if (match != null && match.Sync != null) match.Sync.BroadcastToast(text);
        }

        /// <summary>Step the goal target through GoalTargetOptions (not mid-match).</summary>
        public void StepGoalTarget(int dir)
        {
            if (!IsServer || Phase.Value == GamePhase.Playing) return;
            int i = Array.IndexOf(GoalTargetOptions, GoalTarget.Value);
            if (i < 0) i = 2;
            GoalTarget.Value = GoalTargetOptions[Mathf.Clamp(i + dir, 0, GoalTargetOptions.Length - 1)];
            SlapSettings.HostGoalTarget = GoalTarget.Value;
        }

        /// <summary>Host: add a bot to a team (-1 = the smaller team).</summary>
        public void AddBot(int team = -1)
        {
            if (!IsServer) return;
            if (team < 0) team = CountTeam(0) <= CountTeam(1) ? 0 : 1;
            if (CountTeam(team) >= MaxPerTeam) return;
            botCount++;
            var bot = new LobbyPlayer { ClientId = BotIdBase + (ulong)botCount, Name = $"Bot {botCount}", Team = team, IsBot = true };
            Players.Add(bot);
            if (Phase.Value != GamePhase.Lobby) Spawn(bot);
        }

        /// <summary>Server: a phone joined. PlacePhone gives it a team once CouchDirector knows it, since a match may spawn it right away.</summary>
        public ulong AddPhone(string playerName)
        {
            phoneCount++;
            ulong id = PhoneIdBase + (ulong)phoneCount;
            Players.Add(new LobbyPlayer { ClientId = id, Name = playerName, Team = LobbyPlayer.NoTeam, IsPhone = true });
            Toast($"{playerName} joined");
            return id;
        }

        /// <summary>Server: a team like anyone who walks in: balanced in the lobby, dropped in mid-match, else benched until the next match.</summary>
        public void PlacePhone(ulong id)
        {
            if (Phase.Value == GamePhase.Lobby) BalanceUnassigned();
            else if (Phase.Value == GamePhase.Playing) SetTeam(id, CountTeam(0) <= CountTeam(1) ? 0 : 1);
        }

        /// <summary>Server: a phone changed its name.</summary>
        public void RenamePhone(ulong id, string playerName)
        {
            int i = IndexOf(id);
            if (i < 0) return;
            var p = Players[i];
            p.Name = playerName;
            Players[i] = p;
            if (spawned.TryGetValue(id, out var no) && no != null && no.TryGetComponent(out NetworkSlapCharacter net)) net.DisplayName.Value = playerName;
        }

        /// <summary>Server: a phone is gone for good.</summary>
        public void RemovePhone(ulong id)
        {
            int i = IndexOf(id);
            if (i < 0) return;
            Toast($"{Players[i].Name} left");
            Despawn(id);
            Players.RemoveAt(i);
        }

        /// <summary>Host: send a player or bot to the other team (if that team has room; a human bumps a bot).</summary>
        public void MovePlayer(ulong clientId)
        {
            if (!IsServer || !TryGetPlayer(clientId, out var player) || player.Team == LobbyPlayer.NoTeam) return;
            SetTeam(clientId, 1 - player.Team);
        }

        /// <summary>Host: remove one bot.</summary>
        public void RemoveBot(ulong clientId)
        {
            if (!IsServer) return;
            int i = IndexOf(clientId);
            if (i < 0 || !Players[i].IsBot) return;
            Despawn(clientId);
            Players.RemoveAt(i);
        }

        public void RemoveBots()
        {
            if (!IsServer) return;
            for (int i = Players.Count - 1; i >= 0; i--)
            {
                if (!Players[i].IsBot) continue;
                Despawn(Players[i].ClientId);
                Players.RemoveAt(i);
            }
        }

        /// <summary>
        /// Anyone without a team goes on the smaller one (bumping bots if needed); if both teams are truly full of
        /// humans they stay on the bench and can drop in when a slot opens.
        /// </summary>
        void BalanceUnassigned()
        {
            var auto = new List<ulong>();
            foreach (var p in Players)
                if (p.Team == LobbyPlayer.NoTeam && !p.IsBot && !(HostWatches && p.ClientId == NetworkManager.ServerClientId)) auto.Add(p.ClientId);
            foreach (var id in auto)
            {
                int first = CountTeam(0) <= CountTeam(1) ? 0 : 1;
                int pick = CountTeam(first) < MaxPerTeam ? first : CountTeam(1 - first) < MaxPerTeam ? 1 - first : -1;
                if (pick < 0) pick = TeamHasBot(first) ? first : TeamHasBot(1 - first) ? 1 - first : -1;
                if (pick >= 0) SetTeam(id, pick);
            }
        }

        /// <summary>
        /// Host: everyone onto the pitch. On a lobby's first match (or the first bot match on this PC), SLAP SCHOOL comes first.
        /// With team names on (and not skipVote: rematches keep their names), the vote and team intros run next, and TeamNaming
        /// calls Kickoff when they're done. skipVote also skips SLAP SCHOOL: rematches and the developer's tests.
        /// </summary>
        public void StartMatch(bool skipVote = false)
        {
            if (!IsServer || Phase.Value != GamePhase.Lobby) return;

            BalanceUnassigned();
            Winner.Value = -1;
            RollMap();
            if (UltimateSlapper.Instance != null) UltimateSlapper.Instance.ClearResult();
            foreach (var p in Players) Spawn(p);
            if (SteamSession.Instance != null) SteamSession.Instance.SetGameStarted(true);

            var howTo = HowToPlay.Instance;
            if (!skipVote && howTo != null && howTo.Due(SlapNetworkSession.IsBotMatch))
            {
                IntroStart.Value = -1;
                Phase.Value = GamePhase.HowTo;
                howTo.Begin();
                return;
            }
            ContinueToMatch(skipVote);
        }

        /// <summary>Server: everyone pressed GOT IT (or the host started anyway). On to the team vote or the kickoff.</summary>
        public void ContinueFromHowTo()
        {
            if (!IsServer || Phase.Value != GamePhase.HowTo) return;
            if (HowToPlay.Instance != null) HowToPlay.Instance.Finish();
            ContinueToMatch(false);
        }

        void ContinueToMatch(bool skipVote)
        {
            var naming = TeamNaming.Instance;
            if (!skipVote && VoteTeamNames.Value && naming != null)
            {
                IntroStart.Value = -1;
                Phase.Value = GamePhase.TeamVote;
                naming.Begin();
            }
            else Kickoff();
        }

        /// <summary>Server: fresh score, the 3-2-1 intro, play.</summary>
        public void Kickoff()
        {
            if (!IsServer) return;
            Phase.Value = GamePhase.Playing;
            IntroStart.Value = NetAuthority.Now + IntroLead;
            var match = MatchManager.Instance;
            if (match != null)
            {
                match.BeginMatch();
                if (match.Sync != null) match.Sync.SetScore(0, 0);
                match.ResetRound();
            }
        }

        /// <summary>Rematch from the result screen: same teams and team names, fresh score.</summary>
        public void Rematch()
        {
            if (!IsServer || Phase.Value != GamePhase.Ended) return;
            Phase.Value = GamePhase.Lobby;
            StartMatch(skipVote: true);
        }

        /// <summary>Server: a team reached the goal target. The top two slappers settle SLAP KING first (if there are two).</summary>
        void FinishMatch(int team)
        {
            if (!IsServer || Phase.Value != GamePhase.Playing || transitionPending) return;
            Winner.Value = team;
            var showdown = UltimateSlapper.Instance;
            // The showdown's pre-roll plays its own transition into the minigame; straight to the results needs one here.
            if (SlapBattle.Value && showdown != null && showdown.TryBegin()) Phase.Value = GamePhase.Showdown;
            else TransitionThen(() => Phase.Value = GamePhase.Ended);
            if (SoccerBall.Instance != null) SoccerBall.Instance.ResetBall();
        }

        /// <summary>Server (developer test from the main menu): skip the match, straight into a showdown in that mode.</summary>
        public void DevShowdown(ShowdownMode mode, bool botsOnly = false)
        {
            if (!IsServer || Phase.Value != GamePhase.Playing) return;
            Winner.Value = 0;
            var showdown = UltimateSlapper.Instance;
            Phase.Value = showdown != null && showdown.TryBegin(mode, botsOnly) ? GamePhase.Showdown : GamePhase.Ended;
            if (SoccerBall.Instance != null) SoccerBall.Instance.ResetBall();
        }

        /// <summary>Server: ULTIMATE SLAPPER is over (or skipped); on to the result screen.</summary>
        public void FinishShowdown()
        {
            if (!IsServer || Phase.Value != GamePhase.Showdown) return;
            Phase.Value = GamePhase.Ended;
        }

        public void EndMatch()
        {
            if (!IsServer || Phase.Value == GamePhase.Lobby) return;
            foreach (var id in new List<ulong>(spawned.Keys)) Despawn(id);
            Phase.Value = GamePhase.Lobby;
            ClearTeamNames();
            if (TeamNaming.Instance != null) TeamNaming.Instance.Cancel();
            if (HowToPlay.Instance != null) HowToPlay.Instance.Finish();
            BalanceUnassigned(); // whoever sat out or joined during the match
            if (SoccerBall.Instance != null) SoccerBall.Instance.ResetBall();
            if (SteamSession.Instance != null) SteamSession.Instance.SetGameStarted(false);
        }

        // ---------- Spawning ----------

        void Spawn(LobbyPlayer p)
        {
            if (p.Team == LobbyPlayer.NoTeam || spawned.ContainsKey(p.ClientId)) return;

            int slot = 0;
            foreach (var other in Players)
            {
                if (other.ClientId == p.ClientId) break;
                if (other.Team == p.Team) slot++;
            }
            GetSpawn(p.Team, slot, out var pos, out var rot);

            var go = Instantiate(CharacterPrefab, pos, rot);
            go.GetComponent<SlapCharacter>().SetSpawn(pos, rot);
            var net = go.GetComponent<NetworkSlapCharacter>();
            net.Team.Value = p.Team;
            net.IsBot.Value = p.IsBot;
            net.DisplayName.Value = p.Name;

            if (p.IsPhone && CouchDirector.Instance != null) CouchDirector.Instance.AttachInput(go, p.ClientId);

            var no = go.GetComponent<NetworkObject>();
            if (p.IsBot || p.IsPhone) no.Spawn(true);
            else no.SpawnAsPlayerObject(p.ClientId, true);
            if (p.IsPhone && CouchDirector.Instance != null) CouchDirector.Instance.ApplyLook(p.ClientId, net);
            spawned[p.ClientId] = no;
        }

        void Despawn(ulong clientId)
        {
            if (!spawned.TryGetValue(clientId, out var no)) return;
            spawned.Remove(clientId);
            if (no != null && no.IsSpawned) no.Despawn(true);
        }

        /// <summary>Team 0 (blue) starts on the left half, team 1 (red) on the right; fanned out on Z.</summary>
        public static void GetSpawn(int team, int slot, out Vector3 pos, out Quaternion rot)
        {
            float side = team == 0 ? -1f : 1f;
            float[] zs = { 0f, 3.5f, -3.5f, 7f, -7f, 1.75f };
            float[] xs = { 6f, 8f, 8f, 10f, 10f, 12f };
            int i = Mathf.Clamp(slot, 0, zs.Length - 1);
            pos = new Vector3(side * xs[i], 0.02f, zs[i]);
            rot = Quaternion.Euler(0f, team == 0 ? 90f : -90f, 0f);
        }

        void OnClientDisconnected(ulong clientId)
        {
            if (TryGetPlayer(clientId, out var leaving) && clientId != NetworkManager.ServerClientId) Toast($"{leaving.Name} left");
            Despawn(clientId);
            lastTeamPick.Remove(clientId);
            for (int i = Players.Count - 1; i >= 0; i--)
                if (Players[i].ClientId == clientId) Players.RemoveAt(i);
        }
    }
}
