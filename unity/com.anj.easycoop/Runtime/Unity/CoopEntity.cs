using System;
using System.Collections.Generic;
using UnityEngine;

namespace EasyCoop
{
    /// <summary>
    /// Put this on a prefab or a scene object that every PC must agree about: players, enemies, pickups, doors. The PC that owns
    /// it runs it; on the others it follows. Prefabs are found by their name, scene objects by their place in the scene.
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(-9000)]
    public sealed class CoopEntity : MonoBehaviour
    {
        [Tooltip("Scripts that move or decide for this object: a player's controller, an enemy's AI. They're switched off on the PCs that only watch it.")]
        public List<Behaviour> ownerOnly = new List<Behaviour>();
        [Tooltip("Animator parameters to send along (floats, ints and bools; up to 8). For triggers call Shout, and play it in Heard.")]
        public List<string> animatorParameters = new List<string>();
        [Tooltip("Off for things that never move (doors, chests): only their values are sent.")]
        public bool syncTransform = true;
        [Tooltip("Colour these with the player's colour.")]
        public List<Renderer> tinted = new List<Renderer>();

        public CoopThing Thing { get; private set; }
        /// <summary>The player this belongs to, null for the host's things (enemies, pickups).</summary>
        public Seat Seat => Thing != null && Thing.Seat != 0 ? Coop.Session.Seats.Find(Thing.Seat) : null;
        /// <summary>This PC runs it. Always true for enemies on the host, and for a player on their own PC.</summary>
        public bool IsMine => Thing == null || Thing.Mine;
        /// <summary>The controls of the player it belongs to. Nothing pressed for anything else.</summary>
        public CoopInput Input { get { var s = Seat; return s != null && Coop.Running ? s.Input : default; } }

        /// <summary>
        /// Was this pressed since it was last taken? For FixedUpdate, which runs none, one or several times a frame, so
        /// Input.WasPressed there misses taps and doubles them.
        /// </summary>
        public bool TakePress(CoopButton b) { var s = Seat; return s != null && Coop.Running && s.Controls.TakePress(b); }

        /// <summary>It's known to every PC now, with its owner (a good Start for co-op).</summary>
        public event Action Spawned;
        /// <summary>A value the host set has changed, here too.</summary>
        public event Action<string, double> ValueChanged;
        /// <summary>Host only: some PC asked for something. (what, value, the PC it came from)</summary>
        public event Action<string, double, int> Asked;
        /// <summary>Something happened to it, on every PC: play the sound or the effect.</summary>
        public event Action<string, double> Heard;

        Animator animator;
        readonly List<AnimatorControllerParameter> parameters = new List<AnimatorControllerParameter>();
        float[] extras = Array.Empty<float>();
        Rigidbody body;
        Rigidbody2D body2D;
        CharacterController character;
        bool wasKinematic, wasMine;
        RigidbodyType2D wasType;
        readonly Dictionary<Behaviour, bool> wasEnabled = new Dictionary<Behaviour, bool>();
        readonly HashSet<Behaviour> stopped = new HashSet<Behaviour>();

        // ---------- For the game ----------

        public double Get(string value, double fallback = 0) => Thing != null ? Thing.Num(value, fallback) : fallback;
        /// <summary>Host only: a number every PC should know (health, open, team). Kept for anyone who joins later.</summary>
        public void Set(string value, double to) => Coop.Session.World.Set(Thing, value, to);
        /// <summary>Ask the host to do something to this: enemy.Ask("hit", 5). Works the same on the host itself.</summary>
        public void Ask(string what, double value = 0) => Thing.Ask(what, value);
        /// <summary>Something happened, for every PC to see and hear: player.Shout("shoot"). Only from the PC that runs it, or the host.</summary>
        public void Shout(string what, double value = 0) => Thing.Shout(what, value);

        /// <summary>Host only: put it somewhere at once, whoever runs it.</summary>
        public void Teleport(Vector3 to, Quaternion turned) => Coop.Session.World.Teleport(Thing, ToPose(to, turned));

        // ---------- The rest is the kit's ----------

        void Awake()
        {
            animator = GetComponentInChildren<Animator>();
            body = GetComponent<Rigidbody>();
            body2D = GetComponent<Rigidbody2D>();
            character = GetComponent<CharacterController>();
            if (body != null) wasKinematic = body.isKinematic;
            if (body2D != null) wasType = body2D.bodyType;
            foreach (var b in ownerOnly) if (b != null) wasEnabled[b] = b.enabled;
            if (animator == null) return;
            foreach (string name in animatorParameters)
                foreach (var p in animator.parameters)
                    if (p.name == name && p.type != AnimatorControllerParameterType.Trigger && parameters.Count < CoopThing.MaxExtras) parameters.Add(p);
            extras = new float[parameters.Count];
        }

        internal void Attach(CoopThing thing)
        {
            Thing = thing;
            thing.Tag = this;
            thing.Changed += (key, v) => ValueChanged?.Invoke(key, v.Num());
            thing.Asked += (what, value, peer) => Asked?.Invoke(what, value, peer);
            thing.Heard += (what, value) => Heard?.Invoke(what, value);
            ApplyOwner();
            if (Seat != null && ColorUtility.TryParseHtmlString(Seat.ColorHex, out var color))
                foreach (var r in tinted) if (r != null) r.material.color = color;
        }

        internal void RaiseSpawned()
        {
            Spawned?.Invoke();
            // Values that came before there was a scene to put this in.
            foreach (var v in new List<KeyValuePair<string, Json>>(Thing.All)) ValueChanged?.Invoke(v.Key, v.Value.Num());
        }

        /// <summary>A scene object between games: on hold, and not known to the session.</summary>
        internal void Detach() => Thing = null;

        /// <summary>
        /// Stop a script for a while (they're down, stunned, in a menu). Use this in place of enabled for anything in ownerOnly, or
        /// it's switched back on when its player drops out and the host takes over.
        /// </summary>
        public void Stop(Behaviour script, bool stop)
        {
            if (script == null) return;
            if (stop) stopped.Add(script); else stopped.Remove(script);
            Settle(script);
        }

        void Settle(Behaviour b)
        {
            if (b != null) b.enabled = !stopped.Contains(b) && (!ownerOnly.Contains(b) || (IsMine && (!wasEnabled.TryGetValue(b, out bool on) || on)));
        }

        void ApplyOwner()
        {
            wasMine = Thing.Mine;
            foreach (var b in ownerOnly) Settle(b);
            // Followers are placed, not simulated: physics and the character controller would fight that.
            if (syncTransform && body != null) body.isKinematic = !wasMine || wasKinematic;
            if (syncTransform && body2D != null) body2D.bodyType = wasMine ? wasType : RigidbodyType2D.Kinematic;
            if (syncTransform && character != null) character.enabled = wasMine;
        }

        void Update()
        {
            if (Thing == null || Thing.Gone) return;
            if (Thing.Mine != wasMine) ApplyOwner(); // its player dropped out, or is back
            if (wasMine) return;
            if (syncTransform)
            {
                var p = Thing.Smoothed(Coop.Session.HostTime);
                transform.SetPositionAndRotation(new Vector3(p.X, p.Y, p.Z), new Quaternion(p.Qx, p.Qy, p.Qz, p.Qw));
            }
            for (int i = 0; i < parameters.Count && i < Thing.Extras.Length; i++)
            {
                var a = parameters[i];
                float v = Thing.Extras[i];
                if (a.type == AnimatorControllerParameterType.Float) animator.SetFloat(a.nameHash, v);
                else if (a.type == AnimatorControllerParameterType.Int) animator.SetInteger(a.nameHash, Mathf.RoundToInt(v));
                else animator.SetBool(a.nameHash, v > 0.5f);
            }
        }

        void LateUpdate()
        {
            if (Thing == null || Thing.Gone || !Thing.Mine) return;
            for (int i = 0; i < parameters.Count; i++)
            {
                var a = parameters[i];
                extras[i] = a.type == AnimatorControllerParameterType.Float ? animator.GetFloat(a.nameHash)
                    : a.type == AnimatorControllerParameterType.Int ? animator.GetInteger(a.nameHash) : animator.GetBool(a.nameHash) ? 1f : 0f;
            }
            if (syncTransform || parameters.Count > 0) Thing.Move(ToPose(transform.position, transform.rotation), extras);
        }

        internal void SnapTo(in CoopPose p)
        {
            var at = new Vector3(p.X, p.Y, p.Z);
            var turned = new Quaternion(p.Qx, p.Qy, p.Qz, p.Qw);
            bool on = character != null && character.enabled;
            if (on) character.enabled = false; // it puts itself back otherwise
            transform.SetPositionAndRotation(at, turned);
            if (on) character.enabled = true;
            if (body != null) { body.position = at; body.rotation = turned; }
            if (body2D != null) body2D.position = at;
        }

        internal static CoopPose ToPose(Vector3 p, Quaternion q) => new CoopPose { X = p.x, Y = p.y, Z = p.z, Qx = q.x, Qy = q.y, Qz = q.z, Qw = q.w };

        void OnDestroy()
        {
            // Destroyed with plain Destroy: on the host that's a despawn for everyone. A scene change or quitting isn't.
            if (Thing == null || Thing.Gone || !Coop.Available || !Coop.Playing || !Coop.IsHost || !gameObject.scene.isLoaded) return;
            Thing.Tag = null;
            Coop.Session.World.Despawn(Thing);
        }
    }
}
