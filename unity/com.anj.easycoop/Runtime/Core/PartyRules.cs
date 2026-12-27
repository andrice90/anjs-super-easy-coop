using System;
using System.Collections.Generic;

namespace EasyCoop
{
    public enum PartyLife : byte { Up, Down, Out }

    /// <summary>
    /// What happens when a player's health runs out, by the config's "death": revive (a friend stands by them), respawn (after a
    /// while), shared (one pool for everyone) or out (until the next round). Host only. The game listens and shows it.
    /// Solo is a party of one, for whom "revive" would be a dead end, so they're out at once.
    /// </summary>
    public sealed class PartyRules
    {
        public double ReviveSeconds = 3, BleedOutSeconds = 30, RespawnSeconds = 5;
        /// <summary>Health someone gets up with, as a share of the full amount.</summary>
        public double ReviveHealth = 0.5;

        sealed class Member
        {
            public double Health, Max;
            public PartyLife Life;
            public double DownFor, Revive;
            public bool Helped;
        }

        readonly string mode;
        readonly SortedDictionary<int, Member> members = new SortedDictionary<int, Member>();
        double pool, poolMax;
        public bool Wiped { get; private set; }

        public event Action<int, double, double> HealthChanged;
        public event Action<int> WentDown, GotUp, WentOut;
        /// <summary>Nobody's left: the game is lost.</summary>
        public event Action PartyWiped;

        public PartyRules(string mode) { this.mode = mode; }

        public void Add(int seat, double maxHealth)
        {
            members[seat] = new Member { Health = maxHealth, Max = maxHealth };
            if (mode != "shared") return;
            pool += maxHealth;
            poolMax += maxHealth;
        }

        /// <summary>A player left. Their share of a shared pool goes with them, but leaving never kills the rest.</summary>
        /// <param name="left">False when they only change scene: nobody has lost anything by that.</param>
        public void Remove(int seat, bool left = true)
        {
            if (!members.TryGetValue(seat, out var m)) return;
            members.Remove(seat);
            if (mode == "shared" && poolMax > 0)
            {
                double share = pool / poolMax;
                poolMax -= m.Max;
                pool = share * poolMax;
            }
            if (left && members.Count > 0) CheckWipe();
        }

        public PartyLife LifeOf(int seat) => members.TryGetValue(seat, out var m) ? m.Life : PartyLife.Out;
        public bool CanAct(int seat) => !Wiped && LifeOf(seat) == PartyLife.Up;
        public double HealthOf(int seat) => mode == "shared" ? pool : members.TryGetValue(seat, out var m) ? m.Health : 0;
        public double MaxOf(int seat) => mode == "shared" ? poolMax : members.TryGetValue(seat, out var m) ? m.Max : 0;
        /// <summary>How far a revive has got, 0 to 1.</summary>
        public double ReviveProgress(int seat) => members.TryGetValue(seat, out var m) ? Math.Min(1, m.Revive / ReviveSeconds) : 0;

        public void Damage(int seat, double amount)
        {
            if (Wiped || !(amount > 0) || !members.TryGetValue(seat, out var m) || m.Life != PartyLife.Up) return;
            if (mode == "shared")
            {
                pool = Math.Max(0, pool - amount);
                HealthChanged?.Invoke(seat, pool, poolMax);
                if (pool <= 0) Wipe();
                return;
            }
            m.Health = Math.Max(0, m.Health - amount);
            HealthChanged?.Invoke(seat, m.Health, m.Max);
            if (m.Health > 0) return;
            if (mode == "out" || (mode == "revive" && members.Count == 1)) { GoOut(seat, m); return; }
            m.Life = PartyLife.Down;
            m.DownFor = m.Revive = 0;
            WentDown?.Invoke(seat);
            CheckWipe();
        }

        public void Heal(int seat, double amount)
        {
            if (Wiped || !(amount > 0) || !members.TryGetValue(seat, out var m) || m.Life != PartyLife.Up) return;
            if (mode == "shared") pool = Math.Min(poolMax, pool + amount);
            else m.Health = Math.Min(m.Max, m.Health + amount);
            HealthChanged?.Invoke(seat, HealthOf(seat), MaxOf(seat));
        }

        /// <summary>A friend is helping this one up right now. Call every tick while they are.</summary>
        public void Help(int seat, int helper)
        {
            if (seat != helper && CanAct(helper) && members.TryGetValue(seat, out var m) && m.Life == PartyLife.Down) m.Helped = true;
        }

        public void Tick(double seconds)
        {
            if (Wiped) return;
            foreach (int seat in new List<int>(members.Keys))
            {
                if (!members.TryGetValue(seat, out var m) || m.Life != PartyLife.Down) continue;
                if (mode == "respawn")
                {
                    m.DownFor += seconds;
                    if (m.DownFor >= RespawnSeconds) GetUp(seat, m, 1);
                    continue;
                }
                bool helped = m.Helped;
                m.Helped = false;
                if (helped)
                {
                    m.Revive += seconds; // bleeding out waits while someone's there
                    if (m.Revive >= ReviveSeconds) GetUp(seat, m, ReviveHealth);
                    continue;
                }
                m.Revive = Math.Max(0, m.Revive - seconds);
                m.DownFor += seconds;
                if (m.DownFor >= BleedOutSeconds) GoOut(seat, m);
            }
        }

        /// <summary>Everyone up again with full health (the next round, a checkpoint).</summary>
        public void Restore()
        {
            Wiped = false;
            pool = poolMax;
            foreach (int seat in new List<int>(members.Keys))
            {
                var m = members[seat];
                if (m.Life != PartyLife.Up) GetUp(seat, m, 1);
                else { m.Health = m.Max; HealthChanged?.Invoke(seat, HealthOf(seat), MaxOf(seat)); }
            }
        }

        void GetUp(int seat, Member m, double share)
        {
            m.Life = PartyLife.Up;
            m.Health = Math.Min(m.Max, Math.Max(1, Math.Ceiling(m.Max * share))); // whole hearts
            m.DownFor = m.Revive = 0;
            GotUp?.Invoke(seat);
            HealthChanged?.Invoke(seat, HealthOf(seat), MaxOf(seat));
        }

        void GoOut(int seat, Member m)
        {
            m.Life = PartyLife.Out;
            WentOut?.Invoke(seat);
            CheckWipe();
        }

        void CheckWipe()
        {
            foreach (var m in members.Values)
                if (m.Life == PartyLife.Up || (mode == "respawn" && m.Life == PartyLife.Down)) return;
            Wipe();
        }

        void Wipe()
        {
            if (Wiped) return;
            Wiped = true;
            PartyWiped?.Invoke();
        }
    }
}
