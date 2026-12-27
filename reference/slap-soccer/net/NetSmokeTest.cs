using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>
    /// Automated LAN run of a real build, only with the command line flag (see Tools/slaptest.sh):
    ///   SlapSoccer.exe -slaptest host -slapclients 11 -slapshots DIR
    ///   SlapSoccer.exe -slaptest join -slapindex 0 -slapshots DIR
    /// Hosts, joins, adds bots, runs the team name vote (host and client 0 tie on purpose), plays every event once,
    /// scores the winning goal with the slap battle off, and reports to the log with the prefix [SlapTest].
    /// With -slapnobots: client 0 sends client 1 a bump and then a slap over the network, and client 1 reports what arrived.
    /// </summary>
    public class NetSmokeTest : MonoBehaviour
    {
        const string Tag = "[SlapTest] ";
        static string Arg(string name, string fallback = null)
        {
            var args = System.Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++) if (args[i] == name) return args[i + 1];
            return fallback;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            if (Arg("-slaptest") != null) new GameObject("NetSmokeTest").AddComponent<NetSmokeTest>();
        }

        SlapNetworkSession session;
        LobbyManager Lobby => session.Lobby;
        string shotDir;
        int errors;
        int shotCount;

        void Start()
        {
            Application.runInBackground = true;
            shotDir = Arg("-slapshots", Application.temporaryCachePath);
            Directory.CreateDirectory(shotDir);
            Application.logMessageReceived += (msg, stack, type) =>
            {
                if (type == LogType.Exception || type == LogType.Error) errors++;
            };
            StartCoroutine(Arg("-slaptest") == "host" ? Host() : Join());
        }

        void Shot(string name)
        {
            if (Application.isBatchMode) return;
            string role = Arg("-slaptest") == "host" ? "host" : "client" + Arg("-slapindex", "0");
            ScreenCapture.CaptureScreenshot(Path.Combine(shotDir, $"{role}_{++shotCount:00}_{name}.png"));
            Debug.Log(Tag + "shot " + name);
        }

        static IEnumerator Wait(float seconds) { yield return new WaitForSecondsRealtime(seconds); }

        static bool NoBots => System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-slapnobots") >= 0;

        static SlapCharacter Own()
        {
            foreach (var c in SlapCharacter.All) if (c.NetLink != null && c.NetLink.IsOwner && !c.NetLink.IsBot.Value) return c;
            return null;
        }

        /// <summary>Client 0: a bump, then a full slap, on client 1, through the real owner -> server -> owner path.</summary>
        IEnumerator SendHits()
        {
            yield return Wait(9f); // kick-off countdown over
            var me = Own();
            SlapCharacter victim = null;
            foreach (var c in SlapCharacter.All) if (c != me && c.NetLink != null && !c.NetLink.IsBot.Value && c.Team != me.Team) victim = c;
            if (victim == null) { Debug.Log(Tag + "no human victim for the hit test"); yield break; }
            // Walk over there: the server rejects hits from out of reach.
            Vector3 next = victim.transform.position + Vector3.right * -2f;
            me.Body.position = next;
            me.transform.position = next;
            yield return Wait(1f);
            Debug.Log(Tag + "sending a bump");
            me.NetLink.ReportBump(victim, new Vector3(5f, 0.5f, 0f));
            yield return Wait(2f);
            Debug.Log(Tag + "sending a slap");
            victim.Flinch(Vector3.right, 1f);
            me.NetLink.ReportSlap(victim, Vector3.right, victim.transform.position);
        }

        /// <summary>Client 1: what actually happens to my own character from those hits.</summary>
        IEnumerator WatchOwnCharacter()
        {
            yield return Wait(6f);
            var me = Own();
            if (me == null) yield break;
            float until = Time.unscaledTime + 12f, downAt = -1f, sentAt = Time.unscaledTime;
            bool bumped = false, up = false;
            while (Time.unscaledTime < until && me != null)
            {
                Vector3 v = me.Body.linearVelocity; v.y = 0f;
                if (!bumped && downAt < 0f && v.magnitude > 1.5f && me.State == CharacterState.Active)
                {
                    bumped = true;
                    Debug.Log($"{Tag}victim: bump arrived, pushed at {v.magnitude:0.0} m/s, still standing");
                }
                if (downAt < 0f && me.State != CharacterState.Active)
                {
                    downAt = Time.unscaledTime;
                    Debug.Log($"{Tag}victim: slap arrived, knocked down");
                }
                if (downAt >= 0f && !up && me.State == CharacterState.Active)
                {
                    up = true;
                    Debug.Log($"{Tag}victim: back up {Time.unscaledTime - downAt:0.00} s later (1.5 s down + 0.6 s getting up)");
                }
                yield return null;
            }
            Debug.Log($"{Tag}victim: bumped {bumped}, knocked down {downAt >= 0f}, got up {up}");
        }

        IEnumerator UntilRegistered()
        {
            float until = Time.unscaledTime + 30f;
            while (Time.unscaledTime < until && (Lobby == null || !Lobby.IsSpawned || !Lobby.TryGetPlayer(session.Network.LocalClientId, out _)))
                yield return null;
            Debug.Log(Tag + "registered: " + (Lobby != null && Lobby.IsSpawned));
        }

        IEnumerator Host()
        {
            yield return Wait(4f);
            session = FindAnyObjectByType<SlapNetworkSession>();
            Shot("main_menu");
            yield return Wait(0.5f);
            session.HostLan();
            yield return UntilRegistered();
            if (!NoBots)
            {
                Lobby.AddBot(0);
                Lobby.AddBot(0);
                Lobby.AddBot(1);
                Lobby.AddBot(1);
            }
            Lobby.SetTeam(session.Network.LocalClientId, 0);
            Lobby.ToggleSlapBattle(); // off: the result screen comes straight after the match
            yield return Wait(1f);
            Shot("lobby_host");
            yield return Wait(0.3f);
            session.TestOpen("events");
            yield return Wait(0.5f);
            Shot("event_picker");
            yield return Wait(0.3f);
            session.TestOpen("howto");
            yield return Wait(0.5f);
            Shot("how_to_play");
            yield return Wait(0.3f);
            session.TestOpen("settings");
            yield return Wait(0.5f);
            Shot("settings");
            yield return Wait(0.3f);
            session.TestOpen(null);

            int clients = int.Parse(Arg("-slapclients", "1"));
            float until = Time.unscaledTime + 150f;
            while (Time.unscaledTime < until && session.Network.ConnectedClientsIds.Count < clients + 1) yield return null;
            Debug.Log(Tag + "clients connected: " + (session.Network.ConnectedClientsIds.Count - 1));
            yield return Wait(8f); // the clients' lobby screenshots
            Shot("lobby_full");
            yield return Wait(0.3f);
            Lobby.StartMatch();
            yield return Vote(0);
            yield return Play();
        }

        IEnumerator Join()
        {
            int index = int.Parse(Arg("-slapindex", "0"));
            yield return Wait(12f + index * 1.5f); // the machine is loading a dozen of these
            session = FindAnyObjectByType<SlapNetworkSession>();
            for (int attempt = 0; attempt < 4; attempt++)
            {
                session.JoinLan();
                yield return UntilRegistered();
                if (Lobby != null && Lobby.IsSpawned) break;
                session.Leave();
                yield return Wait(3f);
            }
            yield return Wait(1f);
            Lobby.PickTeamRpc(index == 10 ? 1 : index % 2); // humans bump bots off a full team: 6 v 6 with 11 clients
            yield return Wait(2f);
            Shot("lobby_client");
            while (Lobby.IsSpawned && Lobby.Phase.Value == GamePhase.Lobby) yield return null;
            yield return Vote(index);
            if (NoBots && index == 0) StartCoroutine(SendHits());
            if (NoBots && index == 1) StartCoroutine(WatchOwnCharacter());
            yield return SampleHands();
            float until = Time.unscaledTime + 600f;
            while (Time.unscaledTime < until && session.Network.IsListening) yield return Wait(1f);
            Finish();
        }

        /// <summary>Suggests a name and votes for it; team-mates doing the same is a tie by design.</summary>
        IEnumerator Vote(int index)
        {
            var naming = TeamNaming.Instance;
            var seen = new HashSet<TeamVoteStage>();
            float until = Time.unscaledTime + 40f;
            float enteredAt = Time.unscaledTime;
            var last = TeamVoteStage.None;
            bool sent = false, voted = false, secondIntro = false, redIntro = false;
            while (Time.unscaledTime < until && Lobby.Phase.Value != GamePhase.Playing)
            {
                var stage = naming.Stage;
                if (stage != last)
                {
                    Debug.Log($"{Tag}stage {stage} after {Time.unscaledTime - enteredAt:0.0}s; names: {MatchManager.TeamName(0)} / {MatchManager.TeamName(1)}");
                    last = stage;
                    enteredAt = Time.unscaledTime;
                    seen.Add(stage);
                }
                float age = Time.unscaledTime - enteredAt;
                if (stage == TeamVoteStage.Submit && !sent && age > 1.5f)
                {
                    sent = true;
                    Shot("vote_submit");
                    naming.TestSubmit("TEST TEAM " + (index == 0 ? "A" : "B") + Arg("-slapindex", "H"));
                }
                if (stage == TeamVoteStage.Poll && !voted && age > 1f)
                {
                    voted = true;
                    Shot("vote_poll");
                    naming.TestVoteOwn("TEST TEAM " + (index == 0 ? "A" : "B") + Arg("-slapindex", "H"));
                }
                if (stage == TeamVoteStage.Reveal && age > 2.4f && !seen.Contains(TeamVoteStage.None)) { seen.Add(TeamVoteStage.None); Shot("vote_reveal"); }
                if (stage == TeamVoteStage.Intro && age > 1.6f && !secondIntro) { secondIntro = true; Shot("team_intro_blue"); }
                if (stage == TeamVoteStage.Intro && age > 5.2f && !redIntro) { redIntro = true; Shot("team_intro_red"); }
                yield return null;
            }
            Debug.Log($"{Tag}kick-off; final names: {MatchManager.TeamName(0)} / {MatchManager.TeamName(1)}; phase {Lobby.Phase.Value}");
            yield return Wait(1f);
            Shot("kickoff_intro");
        }

        /// <summary>Client: do remote hands really arrive? Counts distinct positions of one bot's hand.</summary>
        IEnumerator SampleHands()
        {
            yield return Wait(9f);
            SlapCharacter bot = null;
            foreach (var c in SlapCharacter.All) if (c.NetLink != null && c.NetLink.IsBot.Value) { bot = c; break; }
            if (bot == null) { Debug.Log(Tag + "no bot to sample"); yield break; }
            var seen = new HashSet<Vector3>();
            float until = Time.unscaledTime + 10f;
            while (Time.unscaledTime < until && bot != null)
            {
                seen.Add(bot.Arm.ServerHandLocal);
                yield return null;
            }
            Debug.Log($"{Tag}bot hand: {seen.Count} distinct positions in 10 s (25 Hz batches would be up to 250)");
            Shot("in_match_client");
        }

        /// <summary>Host: anyone off the pitch at any moment, on this peer's view of them?</summary>
        IEnumerator WatchBounds()
        {
            int breaches = 0;
            float worst = 0f;
            var wait = new WaitForFixedUpdate();
            while (Lobby.IsSpawned && Lobby.Phase.Value == GamePhase.Playing)
            {
                foreach (var c in SlapCharacter.All)
                {
                    Vector3 p = c.transform.position;
                    // Inside the walls, goal pockets included (a pocket can close on someone, who then gets walked out).
                    float over = Mathf.Max(Mathf.Abs(p.x) - (FieldBounds.HalfLength + FieldBounds.GoalDepth), Mathf.Abs(p.z) - FieldBounds.HalfWidth);
                    if (over > 0.25f) { breaches++; worst = Mathf.Max(worst, over); }
                }
                yield return wait;
            }
            Debug.Log($"{Tag}bounds: {breaches} samples off the pitch, worst {worst:0.00} m past the wall");
        }

        IEnumerator Play()
        {
            int slaps = 0;
            SlapArm.OnSlapEvent += e => { if (e.Type == SlapEventType.Slap) slaps++; };
            RocketEvent.Blasted += (victim, rocket) =>
            {
                float nearest = float.MaxValue;
                foreach (var c in SlapCharacter.All) if (rocket != null) nearest = Mathf.Min(nearest, Vector3.Distance(c.transform.position, rocket.transform.position));
                Debug.Log($"{Tag}BAZOOKA: blast at {(rocket != null ? rocket.transform.position.ToString() : "?")}, victim {(victim != null ? victim.name : "none")}, nearest player {nearest:0.0} m");
            };
            yield return Wait(NoBots ? 24f : 9f); // intro over (and the clients' hit test)
            Shot("in_match");
            Debug.Log($"{Tag}slaps validated by the server so far: {slaps}");

            StartCoroutine(WatchBounds());
            var director = MatchEventDirector.Instance;
            var played = new List<string>();
            for (int i = 0; i < director.Events.Length + 3; i++)
            {
                director.ForceNext();
                var ev = director.Active;
                string title = ev != null ? ev.Title : "(none)";
                played.Add(title);
                float started = Time.unscaledTime;
                bool shot = false, rocketShot = false, ballsTested = false;
                float rocketPeak = 0f;
                int down = 0;
                while (director.Active == ev && ev != null && Time.unscaledTime - started < 40f)
                {
                    float age = Time.unscaledTime - started;
                    if (!shot && age > 2.6f) { shot = true; Shot("event_" + i); }
                    if (ev is RocketEvent)
                    {
                        var flame = FindAnyObjectByType<RocketFlame>();
                        if (flame != null)
                        {
                            rocketPeak = Mathf.Max(rocketPeak, flame.transform.position.y);
                            if (!rocketShot && flame.transform.position.y > 7f) { rocketShot = true; Shot("rocket_climb"); }
                        }
                    }
                    if (ev is GoalieEvent && !ballsTested && age > 2f)
                    {
                        // Two bonus goals in a row: only the first may score.
                        ballsTested = true;
                        var extras = new List<SoccerBall>();
                        foreach (var b in SoccerBall.All) if (b.Extra) extras.Add(b);
                        int before = MatchManager.Instance.Score[0];
                        if (extras.Count >= 2)
                        {
                            MatchManager.Instance.BonusGoal(0, extras[0]);
                            MatchManager.Instance.BonusGoal(0, extras[1]);
                        }
                        Debug.Log($"{Tag}BALLS: {extras.Count} balls out; two bonus goals added {MatchManager.Instance.Score[0] - before} point(s)");
                    }
                    yield return null;
                }
                if (ev is RocketEvent)
                {
                    yield return Wait(0.5f); // their owners run the fall; the state takes a moment to come back
                    foreach (var c in SlapCharacter.All) if (c.State != CharacterState.Active) down++;
                    Debug.Log($"{Tag}BAZOOKA: rocket peak {rocketPeak:0.0} m; {down} of {SlapCharacter.All.Count} players down 0.5 s after it ended");
                }
                Debug.Log($"{Tag}event {i}: {title} ran {Time.unscaledTime - started:0.0}s; score {MatchManager.Instance.Score[0]}-{MatchManager.Instance.Score[1]}");
                yield return Wait(1.5f);
            }
            int distinct = new HashSet<string>(played.GetRange(0, director.Events.Length)).Count;
            Debug.Log($"{Tag}queue: first {director.Events.Length} events had {distinct} distinct: {string.Join(", ", played)}");
            Debug.Log($"{Tag}bots: {slaps} slaps, {SlapArm.BumpCount} bumps");

            Lobby.GoalTarget.Value = 1;
            MatchManager.Instance.GoalScored(0);
            float until = Time.unscaledTime + 15f;
            while (Time.unscaledTime < until && Lobby.Phase.Value == GamePhase.Playing) yield return null;
            Debug.Log($"{Tag}after the winning goal, slap battle off: phase {Lobby.Phase.Value}");
            yield return Wait(2.5f);
            Shot("result_screen");
            yield return Wait(1f);
            session.Leave();
            yield return Wait(1f);
            Finish();
        }

        void Finish()
        {
            Debug.Log($"{Tag}done; errors logged: {errors}");
            Application.Quit();
        }
    }
}
