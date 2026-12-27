using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace SlapSoccer.Net
{
    public enum TeamVoteStage : byte { None, Submit, Poll, Reveal, Intro }

    /// <summary>A name somebody suggested for their team, with its live vote count.</summary>
    public struct TeamNameOption : INetworkSerializable, IEquatable<TeamNameOption>
    {
        public byte Team;
        public FixedString4096Bytes Name; // 1000 characters at up to 3 bytes each
        public int Votes;

        public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
        {
            s.SerializeValue(ref Team);
            s.SerializeValue(ref Name);
            s.SerializeValue(ref Votes);
        }

        public bool Equals(TeamNameOption o) => Team == o.Team && Votes == o.Votes && Name.Equals(o.Name);
    }

    /// <summary>
    /// The sequence between START MATCH and kick-off (phase TeamVote, at most 30 s, on the shared clock):
    ///   Submit 10 s   each human suggests a name for their own team (ends early once everyone has)
    ///   Poll   10 s   each human votes on their own team's suggestions (ends early once everyone has)
    ///   Reveal  3 s   the results; a tied team gets "It was a tie!" and becomes LOOSER TEAM, no votes stays BLUE / RED
    ///   Intro   7 s   a camera shot of each team on its spawns, with name tags and the team name
    /// The server runs it; every peer draws it from the replicated stage, its start time and the suggestions.
    /// A team with one human and one suggestion needs no poll, so a solo bot match goes straight from name to intro.
    /// </summary>
    public class TeamNaming : NetworkBehaviour
    {
        public static TeamNaming Instance { get; private set; }

        public const float RevealSeconds = 3f, IntroSeconds = 7f;
        /// <summary>Typing on a phone takes longer than on a keyboard. Both stages still end early once everyone's done.</summary>
        static float SubmitSeconds => SlapNetworkSession.IsCouch ? 25f : 10f;
        static float PollSeconds => SlapNetworkSession.IsCouch ? 15f : 10f;
        /// <summary>Comically long on purpose. Overlays cut it short; the scoreboard lets it run off the screen.</summary>
        public const int MaxNameLength = 1000;
        const string TieName = "LOOSER TEAM";
        const float IntroPerTeam = IntroSeconds / 2f;

        [Header("Audio")]
        public AudioClip TieClip;
        public AudioClip GroanClip;
        public AudioClip CheerClip;
        public AudioClip WooshClip;

        readonly NetworkVariable<TeamVoteStage> stage = new NetworkVariable<TeamVoteStage>();
        readonly NetworkVariable<double> stageStart = new NetworkVariable<double>();
        /// <summary>Bit per team: their poll was a tie.</summary>
        readonly NetworkVariable<byte> ties = new NetworkVariable<byte>();
        /// <summary>Suggestions in so far, across both teams (duplicates count).</summary>
        readonly NetworkVariable<int> submittedCount = new NetworkVariable<int>();
        readonly NetworkVariable<int> voterCount = new NetworkVariable<int>();
        NetworkList<TeamNameOption> options;

        // Server.
        readonly HashSet<ulong> submitted = new HashSet<ulong>();
        readonly Dictionary<ulong, int> votes = new Dictionary<ulong, int>();
        readonly bool[] settled = new bool[2];

        // Every peer, for the local player's popup.
        string draft = "";
        bool sent, focusField;
        int myVote = -1;
        AudioSource sfx;
        int lastIntroTeam = -1;
        bool revealPlayed;

        public TeamVoteStage Stage => stage.Value;
        float Elapsed => (float)(NetAuthority.Now - stageStart.Value);

        // For the phones (CouchDirector).
        public float SecondsLeft => Mathf.Max(0f, (stage.Value == TeamVoteStage.Submit ? SubmitSeconds : stage.Value == TeamVoteStage.Poll ? PollSeconds : 0f) - Elapsed);
        public int OptionCount => options.Count;
        public TeamNameOption Option(int index) => options[index];
        public bool HasSubmitted(ulong player) => submitted.Contains(player);
        public int VoteOf(ulong player) => votes.TryGetValue(player, out int option) ? option : -1;

        void Awake()
        {
            Instance = this;
            options = new NetworkList<TeamNameOption>();
        }

        public override void OnNetworkSpawn()
        {
            stage.OnValueChanged += OnStageChanged;
            if (IsServer)
            {
                // In-scene NetworkVariables keep their values across Shutdown -> StartHost: start clean.
                stage.Value = TeamVoteStage.None;
                options.Clear();
                ties.Value = 0;
            }
            ResetLocal();
        }

        public override void OnNetworkDespawn()
        {
            stage.OnValueChanged -= OnStageChanged;
            IsoCameraFollow.ClearShot();
        }

        void OnStageChanged(TeamVoteStage _, TeamVoteStage now)
        {
            if (now == TeamVoteStage.Submit) ResetLocal();
            if (now != TeamVoteStage.Intro) IsoCameraFollow.ClearShot();
        }

        void ResetLocal()
        {
            draft = "";
            sent = false;
            focusField = true;
            myVote = -1;
            lastIntroTeam = -1;
            revealPlayed = false;
        }

        // ---------- Server ----------

        /// <summary>Server: START MATCH was pressed; the players are spawned and frozen.</summary>
        public void Begin()
        {
            if (!IsServer) return;
            options.Clear();
            submitted.Clear();
            votes.Clear();
            settled[0] = settled[1] = false;
            ties.Value = 0;
            submittedCount.Value = 0;
            Enter(TeamVoteStage.Submit);
        }

        /// <summary>Server: the host backed out to the lobby.</summary>
        public void Cancel()
        {
            if (IsServer) stage.Value = TeamVoteStage.None;
        }

        /// <summary>Host: skip the rest, keeping whatever names are settled.</summary>
        public void Skip()
        {
            if (!IsServer || stage.Value == TeamVoteStage.None) return;
            stage.Value = TeamVoteStage.None;
            LobbyManager.Instance.Kickoff();
        }

        void Enter(TeamVoteStage next)
        {
            stageStart.Value = NetAuthority.Now;
            stage.Value = next;
        }

        void Update()
        {
            if (!IsSpawned) return;
            UpdateCameraAndSound();
            if (!IsServer || stage.Value == TeamVoteStage.None) return;
            var lobby = LobbyManager.Instance;
            if (lobby == null || lobby.Phase.Value != GamePhase.TeamVote) return;
            voterCount.Value = CountVoters(lobby, -1);
            float t = Elapsed;
            switch (stage.Value)
            {
                case TeamVoteStage.Submit:
                    if (t >= SubmitSeconds || EveryoneSubmitted(lobby)) EndSubmit(lobby);
                    break;
                case TeamVoteStage.Poll:
                    if (t >= PollSeconds || EveryoneVoted(lobby)) EndPoll(lobby);
                    break;
                case TeamVoteStage.Reveal:
                    if (t >= RevealSeconds) AfterNames(lobby);
                    break;
                case TeamVoteStage.Intro:
                    if (t >= IntroSeconds)
                    {
                        stage.Value = TeamVoteStage.None;
                        lobby.Kickoff();
                    }
                    break;
            }
        }

        static int CountVoters(LobbyManager lobby, int team)
        {
            int n = 0;
            foreach (var p in lobby.Players)
                if (!p.IsBot && p.Team != LobbyPlayer.NoTeam && (team < 0 || p.Team == team)) n++;
            return n;
        }

        bool EveryoneSubmitted(LobbyManager lobby)
        {
            foreach (var p in lobby.Players)
                if (!p.IsBot && p.Team != LobbyPlayer.NoTeam && !submitted.Contains(p.ClientId)) return false;
            return true;
        }

        bool EveryoneVoted(LobbyManager lobby)
        {
            foreach (var p in lobby.Players)
                if (!p.IsBot && p.Team != LobbyPlayer.NoTeam && !settled[p.Team] && !votes.ContainsKey(p.ClientId)) return false;
            return true;
        }

        int CountOptions(int team)
        {
            int n = 0;
            foreach (var o in options) if (o.Team == team) n++;
            return n;
        }

        void EndSubmit(LobbyManager lobby)
        {
            bool needPoll = false;
            for (int team = 0; team < 2; team++)
            {
                int count = CountOptions(team), humans = CountVoters(lobby, team);
                if (count == 0 || humans == 0) settled[team] = true; // nothing to vote on: stays BLUE / RED
                else if (count == 1 && humans == 1)
                {
                    // Nobody to disagree with.
                    foreach (var o in options) if (o.Team == team) lobby.SetTeamName(team, o.Name.ToString());
                    settled[team] = true;
                }
                else needPoll = true;
            }
            if (needPoll) Enter(TeamVoteStage.Poll);
            else if (options.Count > 0) Enter(TeamVoteStage.Reveal);
            else AfterNames(lobby);
        }

        /// <summary>The team intros, unless the map's own kickoff tour is about to do them.</summary>
        void AfterNames(LobbyManager lobby)
        {
            if (!MapIntro.ActiveMapHasIntro) { Enter(TeamVoteStage.Intro); return; }
            stage.Value = TeamVoteStage.None;
            lobby.Kickoff();
        }

        void EndPoll(LobbyManager lobby)
        {
            byte tied = 0;
            for (int team = 0; team < 2; team++)
            {
                if (settled[team]) continue;
                int best = 0, atBest = 0;
                string winner = null;
                foreach (var o in options)
                {
                    if (o.Team != team || o.Votes <= 0) continue;
                    if (o.Votes > best) { best = o.Votes; atBest = 1; winner = o.Name.ToString(); }
                    else if (o.Votes == best) atBest++;
                }
                if (best == 0) continue; // nobody voted: stays BLUE / RED
                if (atBest > 1) { tied |= (byte)(1 << team); lobby.SetTeamName(team, TieName); }
                else lobby.SetTeamName(team, winner);
            }
            ties.Value = tied;
            Enter(TeamVoteStage.Reveal);
        }

        /// <summary>Names are drawn in every font the game has, so keep them to plain characters and capitals.</summary>
        static string Clean(string raw)
        {
            var chars = new System.Text.StringBuilder(MaxNameLength);
            foreach (char c in raw)
            {
                if (chars.Length == MaxNameLength) break;
                if (char.IsLetterOrDigit(c) || c == ' ' || c == '!' || c == '?' || c == '.' || c == '\'') chars.Append(c);
            }
            return chars.ToString().Trim().ToUpperInvariant();
        }

        [Rpc(SendTo.Server)]
        void SubmitNameRpc(FixedString4096Bytes name, RpcParams rpc = default) => ServerSubmit(rpc.Receive.SenderClientId, name.ToString());

        /// <summary>Server: a player (over netcode or from a phone) suggests a name.</summary>
        public void ServerSubmit(ulong sender, string name)
        {
            var lobby = LobbyManager.Instance;
            if (stage.Value != TeamVoteStage.Submit || !lobby.TryGetPlayer(sender, out var me) || me.Team == LobbyPlayer.NoTeam) return;
            if (!submitted.Add(sender)) return; // one suggestion each
            submittedCount.Value = submitted.Count;
            string clean = Clean(name);
            if (clean.Length == 0) return;
            foreach (var o in options)
                if (o.Team == me.Team && o.Name.ToString() == clean) return; // same idea: one entry
            options.Add(new TeamNameOption { Team = (byte)me.Team, Name = new FixedString4096Bytes(clean) });
        }

        [Rpc(SendTo.Server)]
        void VoteRpc(int option, RpcParams rpc = default) => ServerVote(rpc.Receive.SenderClientId, option);

        /// <summary>Server: a player (over netcode or from a phone) votes.</summary>
        public void ServerVote(ulong sender, int option)
        {
            var lobby = LobbyManager.Instance;
            if (stage.Value != TeamVoteStage.Poll || option < 0 || option >= options.Count) return;
            if (!lobby.TryGetPlayer(sender, out var me) || options[option].Team != me.Team) return;
            if (votes.TryGetValue(sender, out int old))
            {
                if (old == option) return;
                var previous = options[old];
                previous.Votes--;
                options[old] = previous;
            }
            votes[sender] = option;
            var chosen = options[option];
            chosen.Votes++;
            options[option] = chosen;
        }

        // ---------- Camera and sound (every peer) ----------

        int IntroTeam(float t) => t < IntroPerTeam ? 0 : 1;

        void UpdateCameraAndSound()
        {
            var now = stage.Value;
            if (now == TeamVoteStage.Reveal && !revealPlayed && stageStart.Value > 0)
            {
                revealPlayed = true;
                if (ties.Value != 0) { Play(TieClip, 0.9f); Play(GroanClip, 0.8f, true); }
                else Play(CheerClip, 0.7f, true);
            }
            if (now != TeamVoteStage.Intro) return;

            float t = Mathf.Max(0f, Elapsed);
            int team = IntroTeam(t);
            float k = t - (team == 0 ? 0f : IntroPerTeam);
            if (team != lastIntroTeam)
            {
                lastIntroTeam = team;
                Play(WooshClip, 0.8f);
                Crowd.Cheer(0.8f, 1.5f);
            }

            LineUpPose(team, k, IntroPerTeam, out var pos, out var rot, out float fov);
            IsoCameraFollow.SetShot(pos, rot, fov);
        }

        /// <summary>k seconds into a team's seconds-long intro: whip in from high over the center, then a slow push toward the line-up (the teams face the center spot).</summary>
        public static void LineUpPose(int team, float k, float seconds, out Vector3 pos, out Quaternion rot, out float fov)
        {
            float side = team == 0 ? -1f : 1f;
            float e = 1f - Mathf.Pow(1f - Mathf.Clamp01(k / 0.7f), 3f);
            Vector3 start = new Vector3(side * -3f, 7f, -9f), end = new Vector3(side * 0.2f, 2.2f, 0f);
            pos = Vector3.Lerp(start, end, e) + Vector3.right * (side * 0.6f * k / seconds);
            Vector3 look = new Vector3(side * 9f, 1f, 0f);
            rot = Quaternion.LookRotation(look - pos);
            fov = Mathf.Lerp(66f, 58f, e);
        }

        /// <summary>The whoosh as a team's intro starts, for a map's tour.</summary>
        public void PlayLineUpWoosh() => Play(WooshClip, 0.8f);

        void LateUpdate()
        {
            if (!IsSpawned) return;
            var match = MatchManager.Instance;
            int team;
            float k;
            if (stage.Value == TeamVoteStage.Intro)
            {
                float t = Mathf.Max(0f, Elapsed);
                team = IntroTeam(t);
                k = t - (team == 0 ? 0f : IntroPerTeam);
            }
            else if (match == null || !MapIntro.TeamBeat(match.IntroTime, out team, out k)) return;
            int i = 0;
            foreach (var c in SlapCharacter.All)
            {
                if (c.Team != team || c.SquadLeader != null || c.Visual == null) continue;
                // Each one hops as their name tag pops up.
                float into = k - TagDelay(i++);
                if (into > 0f && into < 0.45f) c.Visual.localPosition += Vector3.up * (Mathf.Sin(into / 0.45f * Mathf.PI) * 0.5f);
            }
        }

        static float TagDelay(int index) => 0.55f + index * 0.16f;

        /// <summary>crowd: the groan and the cheer are the crowd's, so they follow its level.</summary>
        void Play(AudioClip clip, float volume, bool crowd = false)
        {
            if (clip == null) return;
            if (sfx == null)
            {
                sfx = gameObject.AddComponent<AudioSource>();
                sfx.playOnAwake = false;
                sfx.spatialBlend = 0f;
            }
            sfx.PlayOneShot(clip, volume * (crowd ? Mix.Crowd : Mix.Sfx));
        }

        // ---------- UI (drawn by SlapNetworkSession) ----------

        /// <summary>myTeam: the local player's team (NoTeam on the bench).</summary>
        public void Draw(int myTeam)
        {
            switch (stage.Value)
            {
                case TeamVoteStage.Submit: DrawSubmit(myTeam); break;
                case TeamVoteStage.Poll: DrawPoll(myTeam); break;
                case TeamVoteStage.Reveal: DrawReveal(); break;
                case TeamVoteStage.Intro: DrawIntro(); break;
            }
        }

        static Color TeamColor(int team) => team == 0 ? SlapUI.Blue : team == 1 ? SlapUI.Red : SlapUI.Grey;

        void DrawTimer(Rect r, float seconds)
        {
            float left = Mathf.Clamp01(1f - Elapsed / seconds);
            SlapUI.Box(r, Color.Lerp(SlapUI.Grey, Color.white, 0.5f), SlapUI.Ink, (int)(r.height / 2f), 3);
            if (left > 0.02f)
                SlapUI.Box(new Rect(r.x, r.y, Mathf.Max(r.height, r.width * left), r.height), left < 0.3f ? SlapUI.Tomato : SlapUI.Sun, SlapUI.Ink, (int)(r.height / 2f), 3);
            int s = Mathf.CeilToInt(left * seconds);
            SlapUI.Text(r, s.ToString(), Mathf.RoundToInt(r.height * 0.8f), SlapUI.Ink, TextAnchor.MiddleCenter, 0);
        }

        // Vote popups: same width and padding; the height comes from what's in them.
        const float PopupWidth = 960f, PopupTop = 64f, TimerH = 34f;

        Rect VoteCard(float contentHeight, int myTeam, string title, int titleSize, out float x, out float w, out float y, float seconds)
        {
            float cx = SlapUI.Width / 2f, pad = SlapUI.CardPad;
            float h = PopupTop + contentHeight + 24f + TimerH + pad;
            SlapUI.Backdrop(0.55f);
            var card = new Rect(cx - PopupWidth / 2f, SlapUI.CenteredCardY(h), PopupWidth, h);
            SlapUI.Card(card, SlapUI.Cream);
            SlapUI.Ribbon(new Rect(cx - 310, card.y - 46, 620, 92), title, TeamColor(myTeam), -2f, titleSize);
            x = card.x + pad;
            w = card.width - pad * 2f;
            y = card.y + PopupTop;
            DrawTimer(new Rect(x, card.yMax - pad - TimerH, w, TimerH), seconds);
            return card;
        }

        void DrawSubmit(int myTeam)
        {
            const float lineH = 40f, fieldH = 84f, countH = 34f;
            if (myTeam == LobbyPlayer.NoTeam)
            {
                VoteCard(100f, myTeam, "NAME YOUR TEAM!", 50, out float bx, out float bw, out float by, SubmitSeconds);
                SlapUI.Text(new Rect(bx, by, bw, 100f), "The teams are picking their names...", 32, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
                return;
            }
            VoteCard(lineH + 16f + fieldH + SlapUI.ButtonLip + 12f + countH, myTeam, "NAME YOUR TEAM!", 50, out float x, out float w, out float y, SubmitSeconds);
            if (sent)
            {
                SlapUI.Text(new Rect(x, y, w, 90f), "SENT!", 64, SlapUI.Leaf, TextAnchor.MiddleCenter, 4);
                SlapUI.Text(new Rect(x, y + 100f, w, 50f), $"Waiting for the others...  {submittedCount.Value} / {voterCount.Value}", 28, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
                return;
            }
            string team = MatchManager.TeamName(myTeam);
            SlapUI.Text(new Rect(x, y, w, lineH), $"You're on {team}. Suggest a name for your team:", 28, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            y += lineH + 16f;

            const float sendW = 240f, gap = 20f;
            var field = new Rect(x, y, w - sendW - gap, fieldH);
            var e = Event.current;
            bool enter = e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter);
            if (enter) e.Use();
            GUI.SetNextControlName("TeamNameField");
            draft = SlapUI.TextField(field, draft, MaxNameLength);
            if (focusField) { GUI.FocusControl("TeamNameField"); focusField = false; }
            bool hasText = Clean(draft).Length > 0;
            bool send = SlapUI.Button(new Rect(field.xMax + gap, y, sendW, fieldH), "SEND", SlapUI.Leaf, 36, hasText);
            // Out of time with something typed: send it anyway rather than lose it.
            if ((send || (enter && hasText) || (hasText && Elapsed > SubmitSeconds - 0.3f)) && !sent) SendDraft();
            y += fieldH + SlapUI.ButtonLip + 12f;
            SlapUI.Text(new Rect(x, y, w, countH), $"{submittedCount.Value} / {voterCount.Value} names in", 22, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
        }

        /// <summary>NetSmokeTest: what the popup's SEND button does.</summary>
        internal void TestSubmit(string name)
        {
            draft = name;
            SendDraft();
        }

        /// <summary>NetSmokeTest: vote for the option with this name.</summary>
        internal void TestVoteOwn(string name)
        {
            for (int i = 0; i < options.Count; i++)
                if (options[i].Name.ToString() == Clean(name)) { myVote = i; VoteRpc(i); return; }
        }

        void SendDraft()
        {
            sent = true;
            SubmitNameRpc(new FixedString4096Bytes(Clean(draft)));
        }

        void DrawPoll(int myTeam)
        {
            int mine = 0;
            for (int i = 0; i < options.Count; i++) if (options[i].Team == myTeam) mine++;
            if (mine == 0)
            {
                VoteCard(100f, myTeam, "VOTE!", 54, out float bx, out float bw, out float by, PollSeconds);
                string line = myTeam == LobbyPlayer.NoTeam ? "The teams are voting..." : "No names to vote on. Waiting for the other team...";
                SlapUI.Text(new Rect(bx, by, bw, 100f), line, 30, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
                return;
            }
            const float lineH = 40f, rowH = 68f, rowGap = 16f + SlapUI.ButtonLip;
            VoteCard(lineH + 16f + mine * rowH + (mine - 1) * rowGap + SlapUI.ButtonLip, myTeam, "VOTE!", 54, out float x, out float w, out float y, PollSeconds);
            SlapUI.Text(new Rect(x, y, w, lineH), "Pick your team's name. Ties get punished.", 26, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            y += lineH + 16f;
            for (int i = 0; i < options.Count; i++)
            {
                var o = options[i];
                if (o.Team != myTeam) continue;
                bool chosen = i == myVote;
                var row = new Rect(x, y, w, rowH);
                string option = MatchManager.Shorten(o.Name.ToString(), 60);
                if (SlapUI.Button(row, option, chosen ? SlapUI.Sun : TeamColor(myTeam), SlapUI.FitSize(option, 32, row.width - 120f, true, 16)) && !chosen)
                {
                    myVote = i;
                    VoteRpc(i);
                }
                if (o.Votes > 0) SlapUI.Pill(new Rect(row.xMax - 72, row.y + 12, 60, 44), o.Votes.ToString(), SlapUI.Ink, 24, SlapUI.Cream);
                y += rowH + rowGap;
            }
        }

        void DrawReveal()
        {
            float cx = SlapUI.Width / 2f, t = Mathf.Max(0f, Elapsed);
            SlapUI.Backdrop(0.55f);
            float y = SlapUI.CenteredCardY(460f);
            DrawRevealCard(new Rect(cx - 760, y, 730, 460), 0, t);
            DrawRevealCard(new Rect(cx + 30, y, 730, 460), 1, t);
        }

        void DrawRevealCard(Rect card, int team, float t)
        {
            SlapUI.Card(card, Color.Lerp(SlapUI.Cream, TeamColor(team), 0.12f));
            SlapUI.Ribbon(new Rect(card.x + 90, card.y - 34, card.width - 180, 72), team == 0 ? "BLUE TEAM" : "RED TEAM", TeamColor(team), team == 0 ? -2f : 2f, 36);
            bool tie = (ties.Value & (1 << team)) != 0;
            bool custom = MatchManager.HasTeamName(team);
            float mid = card.center.y;
            if (tie)
            {
                // One line per second, each knocking the last one aside.
                string[] lines = { "It was a tie!", "So indecisive", "Looser Team it is..." };
                int beat = Mathf.Clamp(Mathf.FloorToInt(t), 0, lines.Length - 1);
                float local = t - beat;
                float s = local < 0.18f ? Mathf.Lerp(0.3f, 1.12f, local / 0.18f) : Mathf.Lerp(1.12f, 1f, Mathf.Clamp01((local - 0.18f) / 0.12f));
                var r = new Rect(card.x, mid - 90, card.width, 90);
                var m = GUI.matrix;
                SlapUI.ScaleAround(new Vector2(s, s), r.center);
                GUIUtility.RotateAroundPivot(beat % 2 == 0 ? -3f : 3f, SlapUI.ScreenPoint(r.center));
                SlapUI.Text(r, lines[beat], 56, SlapUI.Ink, TextAnchor.MiddleCenter, 0);
                GUI.matrix = m;
                if (t >= 2f) DrawNameSlam(new Rect(card.x + 40, mid + 20, card.width - 80, 110), TieName, team, t - 2f);
                return;
            }
            if (custom)
            {
                SlapUI.Text(new Rect(card.x, mid - 110, card.width, 60), "YOU ARE NOW", 30, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
                DrawNameSlam(new Rect(card.x + 40, mid - 40, card.width - 80, 130), MatchManager.TeamName(team, 60), team, t);
                return;
            }
            SlapUI.Text(new Rect(card.x, mid - 70, card.width, 60), "Nobody voted.", 32, SlapUI.Ink, TextAnchor.MiddleCenter, 0, false);
            SlapUI.Text(new Rect(card.x, mid, card.width, 60), team == 0 ? "Still just BLUE." : "Still just RED.", 32, TeamColor(team), TextAnchor.MiddleCenter, 3);
        }

        static void DrawNameSlam(Rect r, string name, int team, float age)
        {
            float s = age < 0.2f ? Mathf.Lerp(2f, 0.94f, age / 0.2f) : Mathf.Lerp(0.94f, 1f, Mathf.Clamp01((age - 0.2f) / 0.12f));
            int size = SlapUI.FitSize(name, 64, r.width - 50f, true, 20);
            SlapUI.Ribbon(r, name, TeamColor(team), -2f + Mathf.Sin(Time.unscaledTime * 3f), size, s);
        }

        void DrawIntro()
        {
            float t = Mathf.Max(0f, Elapsed);
            int team = IntroTeam(t);
            DrawLineUpCard(team, t - (team == 0 ? 0f : IntroPerTeam));
        }

        /// <summary>k seconds into a team's intro: the letterbox, its name, and a name tag popping up over each player.</summary>
        public void DrawLineUpCard(int team, float k)
        {
            float W = SlapUI.Width, H = SlapUI.Height;

            // Letterbox.
            float bars = Mathf.Lerp(0f, 110f, Mathf.Clamp01(k / 0.25f));
            SlapUI.Fill(new Rect(0, 0, W, bars), SlapUI.Ink);
            SlapUI.Fill(new Rect(0, H - bars, W, bars), SlapUI.Ink);

            var cam = IsoCameraFollow.CameraFor(gameObject);
            int i = 0;
            if (cam != null)
            {
                foreach (var c in SlapCharacter.All)
                {
                    if (c.Team != team || c.SquadLeader != null) continue;
                    float into = k - TagDelay(i++);
                    if (into < 0f) continue;
                    DrawNameTag(cam, c, team, into);
                }
            }
            if (i == 0)
                SlapUI.Text(new Rect(0, H * 0.5f - 60, W, 120), "...NOBODY? AWKWARD.", 64, Color.white, TextAnchor.MiddleCenter, 5);

            // The team's name slams in over the top bar.
            if (k >= 0.2f)
            {
                string name = MatchManager.TeamName(team, 60);
                float age = k - 0.2f;
                float s = age < 0.2f ? Mathf.Lerp(2.2f, 0.95f, age / 0.2f) : Mathf.Lerp(0.95f, 1f, Mathf.Clamp01((age - 0.2f) / 0.12f));
                int size = SlapUI.FitSize(name, 110, W - 300f, true, 28);
                float w = SlapUI.Measure(name, size).x + size * 1.4f;
                SlapUI.Ribbon(new Rect(W / 2f - w / 2f, 46, w, size * 1.6f), name, TeamColor(team), team == 0 ? -3f : 3f, size, s);
            }
        }

        void DrawNameTag(Camera cam, SlapCharacter c, int team, float age)
        {
            Vector3 sp = cam.WorldToScreenPoint(c.transform.position + Vector3.up * (2.05f * c.transform.lossyScale.y));
            if (sp.z < 0f) return;
            Vector2 v = SlapUI.FromScreen(sp);
            string label = MatchManager.ShortName(MatchManager.DisplayName(c)).ToUpperInvariant();
            bool me = HandHeld.IsLocalHuman(c);
            float w = SlapUI.Measure(label, 28, false).x + 44f;
            float pop = age < 0.15f ? Mathf.Lerp(0.3f, 1.15f, age / 0.15f) : Mathf.Lerp(1.15f, 1f, Mathf.Clamp01((age - 0.15f) / 0.1f));
            var r = new Rect(v.x - w / 2f, v.y - 60f, w, 50f);
            var m = GUI.matrix;
            SlapUI.ScaleAround(new Vector2(pop, pop), r.center);
            if (me)
            {
                SlapUI.Box(r, SlapUI.Ink, SlapUI.Sun, 20, 4);
                SlapUI.Text(r, label, 28, SlapUI.Sun, TextAnchor.MiddleCenter, 0, false);
            }
            else SlapUI.Pill(r, label, TeamColor(team), 28, Color.white);
            GUI.matrix = m;
        }
    }
}
