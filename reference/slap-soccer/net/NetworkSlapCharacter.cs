using Unity.Netcode;
using UnityEngine;

namespace SlapSoccer.Net
{
    /// <summary>
    /// Network glue for a SlapCharacter. Owner-authoritative players, server-authoritative everything else:
    /// - each player simulates their own body, hand, knockdown and size locally (instant input); NetworkTransform
    ///   (owner authority) replicates the body, NetworkVariables (owner write) the state and recoil; hands go unreliably
    ///   to the server and come back in one batch per send (NetworkMatchSync.HandsRpc);
    /// - the owner detects slaps, bumps, clashes and ball hits and reports them; the server validates (range, cooldown,
    ///   states), applies them (ball velocity, scoring, popups) and tells a victim's owner to fall (KnockdownRpc) or
    ///   stumble (PushRpc);
    /// - during events that need it (MatchEvent.MirrorsInput) the server also receives the owner's input
    ///   (jitter-buffered, one sample per step): CLONES copy their leader, FULL-AUTO and BAZOOKA aim and fire;
    /// - server resets / knockdowns of a player go to its owner as RPCs.
    /// Bots and clones are server-owned, so the server is their owner and simulates them.
    /// </summary>
    [RequireComponent(typeof(SlapCharacter))]
    public class NetworkSlapCharacter : NetworkBehaviour, ICharacterInputRelay
    {
        public static readonly Color BlueColor = new Color(0.22f, 0.45f, 0.95f);
        public static readonly Color RedColor = new Color(0.92f, 0.28f, 0.22f);

        /// <summary>One physics step of owner input (hand target XZ + buttons).</summary>
        public struct InputSample : INetworkSerializable
        {
            public Vector2 Target;
            public byte Flags; // 1 = has target, 2 = fire, 4 = kick

            public void NetworkSerialize<T>(BufferSerializer<T> s) where T : IReaderWriter
            {
                s.SerializeValue(ref Target);
                s.SerializeValue(ref Flags);
            }
        }

        public readonly NetworkVariable<int> Team = new NetworkVariable<int>();
        public readonly NetworkVariable<bool> IsBot = new NetworkVariable<bool>();
        public readonly NetworkVariable<Unity.Collections.FixedString64Bytes> DisplayName = new NetworkVariable<Unity.Collections.FixedString64Bytes>();
        readonly NetworkVariable<CharacterState> state =
            new NetworkVariable<CharacterState>(default, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        readonly NetworkVariable<bool> recoiling =
            new NetworkVariable<bool>(default, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        readonly NetworkVariable<float> targetSize = new NetworkVariable<float>(1f);
        public readonly NetworkVariable<int> Slaps = new NetworkVariable<int>();
        /// <summary>Hat choice: written by the owner (players from their settings; the server picks for bots / clones).</summary>
        public readonly NetworkVariable<int> Hat =
            new NetworkVariable<int>(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        public readonly NetworkVariable<int> Face =
            new NetworkVariable<int>(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

        [Tooltip("Remote input older than this is dropped (a crashed client's character stops instead of running on).")]
        public float StaleInputSeconds = 0.5f;

        /// <summary>Who plays this character: its netcode owner, or on the host, the phone behind it (which has no connection of its own).</summary>
        public ulong PlayerId => ServerInput is PhoneInput phone ? phone.PlayerId : OwnerClientId;

        SlapCharacter character;
        LocalPlayerInput localInput;
        PuppetInput botInput;
        /// <summary>Server-side input that overrides everything (CLONES copy their leader).</summary>
        [HideInInspector] public CharacterInputSource ServerInput;

        // Owner: last three samples, resent every step.
        uint sendSeq;
        InputSample s0, s1, s2;

        // Server: jitter buffer.
        const int BufferSize = 32;
        readonly InputSample[] ring = new InputSample[BufferSize];
        readonly uint[] ringSeq = new uint[BufferSize];
        bool started;
        uint lastConsumed, newest;
        float lastReceive;
        float lastConsumeStep = -1f;
        SlapInput remoteInput;

        // Server: validation of owner-reported hits.
        float nextServerSlap, nextServerBump, lastClash;
        Collider bodyCollider;

        // Hand in body space (yaw/tilt of the body, no scale), in centimeters. Owner: measured each step, sent at
        // every HandSendSeconds. Server: the latest from the owner, and what it last batched out to the clients.
        const float HandSendSeconds = 0.04f, HandRefreshSeconds = 0.25f;
        short handX, handY, handZ;
        short sentX, sentY, sentZ;
        float nextHandSend, handRefreshAt;
        readonly System.Collections.Generic.HashSet<SoccerBall> ignoredBalls = new System.Collections.Generic.HashSet<SoccerBall>();

        void Awake()
        {
            character = GetComponent<SlapCharacter>();
            localInput = GetComponent<LocalPlayerInput>();
            botInput = GetComponent<PuppetInput>();
            bodyCollider = GetComponent<Collider>();
        }

        public override void OnNetworkSpawn()
        {
            character.NetLink = this;
            character.Simulate = IsOwner;          // players simulate themselves; the server owns bots and clones
            character.Arm.ResolveHits = IsOwner;
            character.Arm.UseProxy = !IsOwner;
            character.Arm.ReconcileOwner = false;
            character.InputSource = GetComponent<RelayInputSource>();
            if (localInput != null) localInput.enabled = IsOwner && !IsBot.Value && ServerInput == null;
            if (botInput != null) botInput.enabled = IsServer && IsBot.Value;

            Team.OnValueChanged += OnTeamChanged;
            ApplyTeam(Team.Value);
            Hat.OnValueChanged += OnHatChanged;
            Face.OnValueChanged += OnFaceChanged;
            if (IsOwner && ServerInput == null)
            {
                var cat = HatCatalog.Instance;
                Hat.Value = cat == null ? 0 : IsBot.Value ? cat.Random() : cat.Clamp(SlapSettings.Hat);
                Face.Value = cat == null ? 0 : IsBot.Value ? cat.RandomFace() : cat.ClampFace(SlapSettings.Face);
            }
            character.SetHat(Hat.Value);
            character.SetFace(Face.Value);
            name = $"{DisplayName.Value} ({(Team.Value == 0 ? "Blue" : "Red")})";

            if (IsOwner && !IsBot.Value && ServerInput == null) // a phone's character lives on the host, but it isn't the host's player
            {
                var cam = IsoCameraFollow.CameraFor(gameObject);
                if (cam != null)
                {
                    var follow = cam.GetComponent<IsoCameraFollow>();
                    if (follow != null && !SlapNetworkSession.IsCouch) { follow.Target = transform; follow.Snap(); } // a couch session's camera shows the whole pitch
                    if (localInput != null) localInput.Cam = cam;
                }
                // Dropped into a running match: say which side you're on.
                var match = MatchManager.Instance;
                if (match != null && match.IntroTime > MatchManager.IntroEnd)
                    match.ShowBanner($"YOU'RE ON {MatchManager.TeamName(Team.Value)}!", 1.6f);
            }
        }

        public override void OnNetworkDespawn()
        {
            Team.OnValueChanged -= OnTeamChanged;
            Hat.OnValueChanged -= OnHatChanged;
            Face.OnValueChanged -= OnFaceChanged;
            if (character != null && character.NetLink == this) character.NetLink = null;
        }

        void Update()
        {
            // A client's own body is dynamic but the balls it sees are kinematic copies: colliding locally would stop
            // you dead against the ball. Pass through locally; the server's copy of your body shoves the real ball.
            if (!IsSpawned || !IsOwner || IsServer || bodyCollider == null) return;
            foreach (var b in SoccerBall.All)
            {
                if (b == null || ignoredBalls.Contains(b)) continue;
                foreach (var c in b.GetComponentsInChildren<Collider>()) if (!c.isTrigger) Physics.IgnoreCollision(bodyCollider, c, true);
                ignoredBalls.Add(b);
            }
        }

        void OnTeamChanged(int _, int t) => ApplyTeam(t);
        void OnHatChanged(int _, int h) => character.SetHat(h);
        void OnFaceChanged(int _, int f) => character.SetFace(f);

        /// <summary>The local player changed cosmetics in CUSTOMIZE mid-session.</summary>
        public static void SetLocalCosmetics(int hat, int face)
        {
            foreach (var c in SlapCharacter.All)
                if (c.NetLink != null && c.NetLink.IsOwner && !c.NetLink.IsBot.Value && c.NetLink.ServerInput == null)
                {
                    c.NetLink.Hat.Value = hat;
                    c.NetLink.Face.Value = face;
                }
        }

        void ApplyTeam(int team)
        {
            character.Team = team;
            character.ApplyTeamColor(team == 0 ? BlueColor : RedColor);
        }

        /// <summary>Input for this step, depending on who we are.</summary>
        public SlapInput ReadRelayedInput()
        {
            if (!IsSpawned) return default;
            if (IsServer && ServerInput != null) return ServerInput.ReadInput(character);
            if (IsServer && IsBot.Value && botInput != null) return botInput.ReadInput(character);
            if (IsOwner && localInput != null) return localInput.ReadInput(character);
            if (IsServer) return ConsumeRemoteInput();
            return default;
        }

        void FixedUpdate()
        {
            if (!IsSpawned) return;

            var activeEvent = MatchEventDirector.Instance != null ? MatchEventDirector.Instance.Active : null;
            if (IsOwner && !IsServer && localInput != null && activeEvent != null && activeEvent.MirrorsInput)
            {
                // Mirrored on the server only while an event reads it; our own movement never waits on it.
                var i = localInput.ReadInput(character);
                s2 = s1; s1 = s0;
                s0 = new InputSample
                {
                    Target = new Vector2(i.HandTarget.x, i.HandTarget.z),
                    Flags = (byte)((i.HasHandTarget ? 1 : 0) | (i.Fire ? 2 : 0) | (i.Kick ? 4 : 0)),
                };
                SubmitInputRpc(++sendSeq, s0, s1, s2);
            }

            if (IsOwner)
            {
                state.Value = character.State;
                recoiling.Value = character.Arm.IsRecoiling;
                MeasureHand();
                if (!IsServer && Time.time >= nextHandSend) SendOwnHand();
            }
            else
            {
                if (character.State != state.Value) character.SetReplicatedState(state.Value);
                character.Arm.RemoteRecoil = recoiling.Value;
            }

            if (IsServer)
            {
                targetSize.Value = character.TargetSize;
                Slaps.Value = character.SlapCount;
            }
            else
            {
                character.SetTargetSize(targetSize.Value);
                character.SlapCount = Slaps.Value;
            }
        }

        // ---------- Hand replication (unreliable and compact: 12 hands at 25 Hz must not clog the reliable lane) ----------

        void MeasureHand()
        {
            Vector3 hand = Quaternion.Inverse(transform.rotation) * (character.Arm.PhysicsHandPosition - transform.position);
            handX = ToCm(hand.x);
            handY = ToCm(hand.y);
            handZ = ToCm(hand.z);
        }

        static short ToCm(float meters) => (short)Mathf.Clamp(Mathf.RoundToInt(meters * 100f), short.MinValue, short.MaxValue);

        bool HandDue => handX != sentX || handY != sentY || handZ != sentZ || Time.time >= handRefreshAt;

        void MarkHandSent()
        {
            sentX = handX; sentY = handY; sentZ = handZ;
            handRefreshAt = Time.time + HandRefreshSeconds; // a lost packet can't leave a hand wrong for long
        }

        void SendOwnHand()
        {
            nextHandSend = Time.time + HandSendSeconds;
            if (!HandDue) return;
            MarkHandSent();
            HandRpc(handX, handY, handZ);
        }

        [Rpc(SendTo.Server, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Owner)]
        void HandRpc(short x, short y, short z)
        {
            handX = x; handY = y; handZ = z;
            ApplyHand(x, y, z);
        }

        void ApplyHand(short x, short y, short z) => character.Arm.ServerHandLocal = new Vector3(x, y, z) * 0.01f;

        /// <summary>Server: this character's hand for the next batch, if it changed (or is due a refresh).</summary>
        public bool TakeHandEntry(out NetworkMatchSync.HandEntry entry)
        {
            entry = default;
            if (!HandDue) return false;
            MarkHandSent();
            entry = new NetworkMatchSync.HandEntry { Id = (ushort)NetworkObjectId, X = handX, Y = handY, Z = handZ };
            return true;
        }

        /// <summary>Client: a hand from the server's batch (your own hand is yours).</summary>
        public void ReceiveHand(in NetworkMatchSync.HandEntry e)
        {
            if (!IsOwner) ApplyHand(e.X, e.Y, e.Z);
        }

        // ---------- Server -> owner (the owner simulates its character) ----------

        public void OwnerKnockdown(Vector3 direction, float force, float lift = -1f, bool slip = false) { if (IsServer) KnockdownRpc(direction, force, lift, slip); }
        public void OwnerPush(Vector3 velocityChange, bool bump = false) { if (IsServer) PushRpc(velocityChange, bump); }
        public void OwnerReset(Vector3 position, Quaternion rotation) { if (IsServer) ResetRpc(position, rotation); }
        public void OwnerRecoil() { if (IsServer) RecoilRpc(); }

        [Rpc(SendTo.Owner, InvokePermission = RpcInvokePermission.Server)]
        void KnockdownRpc(Vector3 direction, float force, float lift, bool slip) => character.Knockdown(direction, force, lift, slip);

        [Rpc(SendTo.Owner, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Server)]
        void PushRpc(Vector3 velocityChange, bool bump) => character.Push(velocityChange, bump);

        [Rpc(SendTo.Owner, InvokePermission = RpcInvokePermission.Server)]
        void ResetRpc(Vector3 position, Quaternion rotation)
        {
            character.SetSpawn(position, rotation);
            character.ResetToSpawn();
        }

        [Rpc(SendTo.Owner, InvokePermission = RpcInvokePermission.Server)]
        void RecoilRpc() => character.Arm.ForceRecoil();

        // ---------- Owner -> server (hits detected where the input is) ----------

        public void ReportSlap(SlapCharacter victim, Vector3 dir, Vector3 point)
        {
            if (victim != null && victim.TryGetComponent(out NetworkObject vno) && vno.IsSpawned) SlapRpc(vno, dir, point);
        }

        public void ReportBump(SlapCharacter victim, Vector3 shove)
        {
            if (victim != null && victim.TryGetComponent(out NetworkObject vno) && vno.IsSpawned) BumpRpc(vno, shove);
        }

        public void ReportClash(SlapCharacter other, Vector3 point)
        {
            if (other != null && other.TryGetComponent(out NetworkObject ono) && ono.IsSpawned) ClashRpc(ono, point);
        }

        public void SendBallHit(SoccerBall ball, Vector3 velocity, bool important)
        {
            if (ball == null || !ball.TryGetComponent(out NetworkObject bno) || !bno.IsSpawned) return;
            if (important) BallShotRpc(bno, velocity);
            else BallHitRpc(bno, velocity);
        }

        /// <summary>A sweep renewed this player's carry of the ball.</summary>
        public void SendBallControl(SoccerBall ball)
        {
            if (ball != null && ball.TryGetComponent(out NetworkObject bno) && bno.IsSpawned) BallControlRpc(bno);
        }

        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        void BallControlRpc(NetworkObjectReference ballRef, RpcParams rpc = default)
        {
            if (!ballRef.TryGet(out var bno) || !bno.TryGetComponent(out SoccerBall ball) || !character.CanAct) return;
            if ((ball.transform.position - transform.position).magnitude > HitRange + 2f) return;
            ball.GiveControl(character);
        }

        /// <summary>The kick's hip bump, for everyone else's screen. Cosmetic: unreliable.</summary>
        public void ReportKickBump(Vector3 direction)
        {
            if (!IsSpawned) return;
            if (IsServer) KickBumpClientsRpc(direction);
            else KickBumpServerRpc(direction);
        }

        [Rpc(SendTo.Server, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Owner)]
        void KickBumpServerRpc(Vector3 direction, RpcParams rpc = default)
        {
            if (!IsFinite(direction.x) || !IsFinite(direction.z)) return;
            character.PlayKickBump(direction);
            KickBumpClientsRpc(direction);
        }

        [Rpc(SendTo.NotServer, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Server)]
        void KickBumpClientsRpc(Vector3 direction)
        {
            if (!IsOwner) character.PlayKickBump(direction);
        }

        float HitRange => SlapArm.UnlimitedReach ? 1000f : character.Arm.MaxReach * character.SizeScale + 3f; // generous: positions lag

        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        void SlapRpc(NetworkObjectReference victimRef, Vector3 dir, Vector3 point, RpcParams rpc = default)
        {
            if (!victimRef.TryGet(out var vno) || !vno.TryGetComponent(out SlapCharacter victim)) return;
            if (victim == character || victim.Squad == character.Squad || !character.CanAct || !victim.Slappable) return;
            if (!MatchManager.FriendlyFire && victim.Team == character.Team) return;
            if (Time.time < nextServerSlap) return;
            if ((victim.transform.position - transform.position).magnitude > HitRange) return;
            nextServerSlap = Time.time + 0.3f;
            if (!IsFinite(dir.x) || !IsFinite(dir.z)) dir = victim.transform.position - transform.position;
            if (!IsFinite(point.x) || !IsFinite(point.y) || !IsFinite(point.z)) point = victim.transform.position;
            SoccerBall.ReleaseCarry(character);
            victim.Knockdown(dir, SlapTuning.V.SlapForce * SlapArm.SlapForceMultiplier);
            SlapArm.RaiseValidated(new SlapEvent { Type = SlapEventType.Slap, Attacker = character, Victim = victim, Point = point, Exclude = OwnerClientId });
        }

        /// <summary>A bump is repeatable and cosmetic enough that a lost one doesn't matter: unreliable, rate limited, clamped.</summary>
        [Rpc(SendTo.Server, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Owner)]
        void BumpRpc(NetworkObjectReference victimRef, Vector3 shove, RpcParams rpc = default)
        {
            if (!victimRef.TryGet(out var vno) || !vno.TryGetComponent(out SlapCharacter victim)) return;
            if (victim == character || victim.Squad == character.Squad || !character.CanAct || !victim.CanAct) return;
            if (!MatchManager.FriendlyFire && victim.Team == character.Team) return;
            if (Time.time < nextServerBump || (victim.transform.position - transform.position).magnitude > HitRange) return;
            if (!IsFinite(shove.x) || !IsFinite(shove.y) || !IsFinite(shove.z)) return;
            nextServerBump = Time.time + SlapTuning.V.BumpCooldown * 0.6f;
            victim.Push(Vector3.ClampMagnitude(shove, SlapTuning.V.BumpMaxShove + 1f), bump: true);
        }

        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        void ClashRpc(NetworkObjectReference otherRef, Vector3 point, RpcParams rpc = default)
        {
            if (SlapArm.ClashesDisabled) return; // BIG HANDS
            if (!otherRef.TryGet(out var ono) || !ono.TryGetComponent(out SlapCharacter other) || other == character) return;
            var otherNet = other.NetLink;
            // Both sides usually detect the same clash: count it once.
            if (Time.time - lastClash < 0.3f || (otherNet != null && Time.time - otherNet.lastClash < 0.3f)) return;
            lastClash = Time.time;
            if (otherNet != null && !otherNet.IsOwner) otherNet.OwnerRecoil(); // their owner bounces too
            else other.Arm.ForceRecoil();
            if (!IsFinite(point.x) || !IsFinite(point.y) || !IsFinite(point.z)) point = transform.position;
            SlapArm.RaiseValidated(new SlapEvent { Type = SlapEventType.Clash, Attacker = character, Victim = other, Point = point, Exclude = OwnerClientId });
        }

        [Rpc(SendTo.Server, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Owner)]
        void BallHitRpc(NetworkObjectReference ballRef, Vector3 velocity, RpcParams rpc = default) => ServerBallHit(ballRef, velocity, false);

        /// <summary>A kick or a hand slap: reliable, a dropped shot would feel like a bug.</summary>
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        void BallShotRpc(NetworkObjectReference ballRef, Vector3 velocity, RpcParams rpc = default) => ServerBallHit(ballRef, velocity, true);

        void ServerBallHit(NetworkObjectReference ballRef, Vector3 velocity, bool important)
        {
            if (!ballRef.TryGet(out var bno) || !bno.TryGetComponent(out SoccerBall ball)) return;
            if (!IsFinite(velocity.x) || !IsFinite(velocity.y) || !IsFinite(velocity.z)) return;
            if ((ball.transform.position - transform.position).magnitude > HitRange + 2f) return;
            ball.ApplyHit(velocity, character, important); // clamps speed, credits the touch; a shot ends its own dribble
        }

        static bool IsFinite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        [Rpc(SendTo.Server, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Owner)]
        void SubmitInputRpc(uint seq, InputSample a, InputSample b, InputSample c, RpcParams rpc = default)
        {
            // Only the owning client may drive this character (bots are server-driven).
            if (rpc.Receive.SenderClientId != OwnerClientId || IsBot.Value) return;
            lastReceive = Time.time;
            Store(seq, a);
            if (seq > 1) Store(seq - 1, b);
            if (seq > 2) Store(seq - 2, c);
            if (!started) { started = true; lastConsumed = seq > 2 ? seq - 2 : 0; } // start two steps behind
            if (seq > newest) newest = seq;
        }

        void Store(uint seq, InputSample s)
        {
            if (started && seq <= lastConsumed) return;
            // Reject NaN/Inf; physics downstream is not NaN-safe.
            if (!IsFinite(s.Target.x) || !IsFinite(s.Target.y)) return;
            ring[seq % BufferSize] = s;
            ringSeq[seq % BufferSize] = seq;
        }

        /// <summary>Server: exactly one buffered sample per physics step (repeat the last one if starving).</summary>
        SlapInput ConsumeRemoteInput()
        {
            if (!started || Time.time - lastReceive > StaleInputSeconds) { started = false; remoteInput = default; return remoteInput; }
            if (Mathf.Approximately(lastConsumeStep, Time.fixedTime)) return remoteInput;
            lastConsumeStep = Time.fixedTime;

            if (newest > lastConsumed + 6) lastConsumed = newest - 2; // fell behind (clock drift / burst): catch up
            uint next = lastConsumed + 1;
            if (ringSeq[next % BufferSize] == next)
            {
                var s = ring[next % BufferSize];
                lastConsumed = next;
                Vector3 t = new Vector3(s.Target.x, transform.position.y, s.Target.y);
                remoteInput = new SlapInput
                {
                    HandTarget = transform.position + Vector3.ClampMagnitude(t - transform.position, 200f),
                    HasHandTarget = (s.Flags & 1) != 0,
                    Fire = (s.Flags & 2) != 0,
                    Kick = (s.Flags & 4) != 0,
                };
            }
            else if (newest > next) lastConsumed = next; // a sample was lost even with redundancy: skip it
            return remoteInput;
        }
    }
}
