using System;
using System.Collections.Generic;

namespace DiceDragons.Core
{
    /// <summary>
    /// One party size's numbers for co-op (COOP_PLAN §3). Solo never uses a row: it is turn-based and plays the
    /// designed numbers. Every value is a starting point for the balance sim and a couch playtest.
    /// </summary>
    [Serializable]
    public sealed class CoopRow
    {
        public int players = 2;
        /// <summary>Enemy max health: N players deal about N times the damage in the same time.</summary>
        public float enemyHp = 2f;
        /// <summary>The shared pool, as a multiple of the band's health.</summary>
        public float partyHp = 1.3f;
        /// <summary>Enemy damage. The timer sets the pace of incoming damage; tune the pool first.</summary>
        public float enemyDamage = 1f;
        /// <summary>Multiplies every enemy's attack timer.</summary>
        public float timerScale = 1f;
        /// <summary>An Ultimate on a normal enemy takes this share of its max health (Andrew: no more clearing a fight).</summary>
        public float ultimateNormalShare = 0.55f;
        /// <summary>Multiplies a boss's ultimateShare: N heroes earn Huge Plays about N times as often.</summary>
        public float ultimateBossShare = 0.55f;
        public float gold = 1.5f;
        /// <summary>Boss max health on top of enemyHp (big couch parties, Andrew Nov 14: +33% a player past three).</summary>
        public float bossHp = 1f;
        /// <summary>Basic enemies per fight, as a multiple of the encounter's list (big couch parties: +33% a player past three).</summary>
        public float enemyCount = 1f;

        public CoopRow Clone()
        {
            return (CoopRow)MemberwiseClone();
        }
    }

    /// <summary>
    /// Co-op tuning (COOP_PLAN §2, §3): the enemy attack timers and a row per party size. Lives in DiceTuning.
    /// </summary>
    [Serializable]
    public sealed class CoopScaling
    {
        /// <summary>Seconds a normal attack winds up (EnemyMove.windupSeconds 0 uses this).</summary>
        public float attackSeconds = 8f;
        /// <summary>Seconds a big hit or a wind-up winds up.</summary>
        public float bigSeconds = 12f;
        /// <summary>Seconds a block or an idle move takes.</summary>
        public float otherSeconds = 6f;
        /// <summary>Each enemy after the first starts this share of a timer later, so they don't all hit at once.</summary>
        public float stagger = 0.35f;
        /// <summary>The intent bar turns red and shakes for the last seconds.</summary>
        public float warnSeconds = 2f;
        /// <summary>[Suggestion] seconds a Farkle knocks off every enemy's timer. 0 = off.</summary>
        public float farklePenaltySeconds = 0f;
        /// <summary>
        /// Parties bigger than the largest row (Andrew, Nov 14): every player past it adds this share of the basic
        /// enemies (more of them, same health each)...
        /// </summary>
        public float extraEnemiesPerPlayer = 0.33f;
        /// <summary>...and this share of a boss's health.</summary>
        public float extraBossHpPerPlayer = 0.33f;
        /// <summary>The most basic enemies a fight puts on screen, however big the party.</summary>
        public int maxEnemies = 6;
        public List<CoopRow> rows = new List<CoopRow>();

        /// <summary>
        /// The row for this many players: the one listed, else the nearest; past the largest row, that row grown by
        /// extraEnemiesPerPlayer and extraBossHpPerPlayer for every player more.
        /// </summary>
        public CoopRow Row(int players)
        {
            CoopRow top = null;
            for (int i = 0; i < rows.Count; i++)
                if (rows[i] != null && (top == null || rows[i].players > top.players)) top = rows[i];
            if (top == null) top = DefaultRow(Math.Min(players, 3));
            if (players > top.players && top.players >= 1)
            {
                int extra = players - top.players;
                CoopRow grown = top.Clone();
                grown.players = players;
                grown.enemyCount = top.enemyCount * (1f + extraEnemiesPerPlayer * extra);
                grown.bossHp = top.bossHp * (1f + extraBossHpPerPlayer * extra);
                return grown;
            }
            CoopRow best = null;
            for (int i = 0; i < rows.Count; i++)
            {
                CoopRow r = rows[i];
                if (r == null) continue;
                if (r.players == players) return r;
                if (best == null || Math.Abs(r.players - players) < Math.Abs(best.players - players)) best = r;
            }
            return best ?? DefaultRow(players);
        }

        /// <summary>Seconds this move winds up for, before the row's timerScale.</summary>
        public float Windup(EnemyMove move)
        {
            if (move == null) return otherSeconds;
            if (move.windupSeconds > 0f) return move.windupSeconds;
            switch (move.intent)
            {
                case IntentKind.Attack: return attackSeconds;
                case IntentKind.BigAttack:
                case IntentKind.Windup: return bigSeconds;
                default: return otherSeconds;
            }
        }

        /// <summary>How many basic enemies a fight designed with `designed` of them has for this row (never fewer, at most maxEnemies).</summary>
        public int EnemyCount(int designed, CoopRow row)
        {
            if (designed <= 0 || row == null || row.enemyCount <= 1f) return designed;
            int n = (int)Math.Round(designed * row.enemyCount, MidpointRounding.AwayFromZero);
            return Math.Max(designed, Math.Min(n, Math.Max(designed, maxEnemies)));
        }

        public static CoopRow DefaultRow(int players)
        {
            if (players <= 1)
                return new CoopRow { players = 1, enemyHp = 1f, partyHp = 1f, ultimateNormalShare = 1f, ultimateBossShare = 1f, gold = 1f };
            if (players == 2)
                return new CoopRow { players = 2, enemyHp = 2f, partyHp = 1.3f, ultimateNormalShare = 0.55f, ultimateBossShare = 0.55f, gold = 1.5f };
            return new CoopRow { players = 3, enemyHp = 3f, partyHp = 1.6f, ultimateNormalShare = 0.4f, ultimateBossShare = 0.4f, gold = 2f };
        }

        /// <summary>The plan's starting table (COOP_PLAN §3).</summary>
        public static CoopScaling Default()
        {
            var s = new CoopScaling();
            for (int p = 1; p <= 3; p++) s.rows.Add(DefaultRow(p));
            return s;
        }
    }
}
