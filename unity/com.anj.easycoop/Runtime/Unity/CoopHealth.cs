using System;
using UnityEngine;

namespace EasyCoop
{
    /// <summary>
    /// A player's health, by the config's "death" rule: revived by a friend standing close, back after a while, one pool for all,
    /// or out until the next round. Hurt it from any PC; the host decides and everyone sees it. A game with its own health script
    /// can keep that and call these from it.
    /// </summary>
    [RequireComponent(typeof(CoopEntity))]
    public sealed class CoopHealth : MonoBehaviour
    {
        public float max = 100f;
        [Tooltip("How close a friend has to be to help this one up.")]
        public float helpReach = 2f;
        [Tooltip("Scripts that stop while they're down: movement, shooting.")]
        public Behaviour[] stopWhenDown = Array.Empty<Behaviour>();

        CoopEntity entity;
        PartyRules party;
        bool added;

        public float Health => (float)entity.Get("hp", max);
        public float Max => (float)entity.Get("hpMax", max);
        public PartyLife Life => (PartyLife)(int)entity.Get("life");
        public bool IsUp => Life == PartyLife.Up;
        /// <summary>0 to 1 while a friend helps them up.</summary>
        public float Revive => (float)entity.Get("revive");
        /// <summary>On every PC: down, up again, or out.</summary>
        public event Action<PartyLife> LifeChanged;
        public event Action<float, float> HealthChanged;

        static PartyRules Party => Coop.Manager.Party;

        void Awake()
        {
            entity = GetComponent<CoopEntity>();
            entity.Spawned += OnSpawned;
            entity.ValueChanged += OnValue;
            entity.Asked += (what, value, from) => { if (what == "hurt") HurtHere((float)value); else if (what == "heal") HealHere((float)value); };
        }

        public void Hurt(float amount) { if (Coop.IsHost) HurtHere(amount); else entity.Ask("hurt", amount); }
        public void Heal(float amount) { if (Coop.IsHost) HealHere(amount); else entity.Ask("heal", amount); }

        void HurtHere(float amount) { if (added) Party.Damage(entity.Thing.Seat, amount); }
        void HealHere(float amount) { if (added) Party.Heal(entity.Thing.Seat, amount); }

        void OnSpawned()
        {
            if (!Coop.IsHost || Party == null || entity.Thing.Seat == 0) return;
            added = true;
            party = Party;
            party.HealthChanged += OnPartyHealth;
            party.WentDown += OnDown;
            party.GotUp += OnUp;
            party.WentOut += OnOut;
            party.Add(entity.Thing.Seat, max);
            Coop.PlayerEntered += OnAnyPlayer;
            Share();
        }

        void OnAnyPlayer(Seat _) => Share(); // a shared pool grows with each player
        void Share()
        {
            entity.Set("hp", Party.HealthOf(entity.Thing.Seat));
            entity.Set("hpMax", Party.MaxOf(entity.Thing.Seat));
        }

        void OnPartyHealth(int seat, double hp, double maximum)
        {
            if (seat == entity.Thing.Seat || Coop.Config.Death == "shared") Share();
        }

        void OnDown(int seat) { if (seat == entity.Thing.Seat) entity.Set("life", (int)PartyLife.Down); }
        void OnOut(int seat) { if (seat == entity.Thing.Seat) entity.Set("life", (int)PartyLife.Out); }

        void OnUp(int seat)
        {
            if (seat != entity.Thing.Seat) return;
            if (Coop.Config.Death == "respawn")
            {
                CoopSpawnPoint.Next(out var at, out var turned);
                entity.Teleport(at, turned);
            }
            entity.Set("life", (int)PartyLife.Up);
        }

        void OnValue(string value, double now)
        {
            if (value == "hp") HealthChanged?.Invoke((float)now, Max);
            if (value != "life") return;
            foreach (var b in stopWhenDown) if (b != null) b.enabled = IsUp && (entity.IsMine || !entity.ownerOnly.Contains(b));
            LifeChanged?.Invoke(Life);
        }

        void Update()
        {
            if (!added || Party == null) return;
            int me = entity.Thing.Seat;
            if (Party.LifeOf(me) != PartyLife.Down || Coop.Config.Death != "revive") { if (entity.Get("revive") > 0) entity.Set("revive", 0); return; }
            foreach (var s in Coop.Players)
            {
                var friend = Coop.PlayerOf(s);
                if (friend != null && s.Id != me && (friend.transform.position - transform.position).sqrMagnitude <= helpReach * helpReach) Party.Help(me, s.Id);
            }
            entity.Set("revive", Math.Round(Party.ReviveProgress(me), 1)); // a tenth at a time is plenty to draw a ring
        }

        void OnDestroy()
        {
            Coop.PlayerEntered -= OnAnyPlayer;
            if (!added) return;
            party.HealthChanged -= OnPartyHealth;
            party.WentDown -= OnDown;
            party.GotUp -= OnUp;
            party.WentOut -= OnOut;
        }
    }
}
