namespace DiceDragons.Core
{
    public enum BotAction { Wait, Roll, Toggle, Bank, Item, Pass }

    public struct BotStep
    {
        public BotAction action;
        /// <summary>The die to toggle, for BotAction.Toggle.</summary>
        public int die;

        public BotStep(BotAction action, int die = -1)
        {
            this.action = action;
            this.die = die;
        }
    }

    /// <summary>
    /// The autoplay policy, one tap at a time (COOP_PLAN §7): roll, pick every scoring die, push its luck a little,
    /// bank. It plays a bot seat in co-op and the -autoplay test, and stands in for a dropped Steam player.
    /// </summary>
    public static class HandBot
    {
        /// <summary>The next thing this hero's player would tap. lowHpShare: use a Lucky Die at or below this share of health.</summary>
        public static BotStep Next(Combat combat, int hero, float lowHpShare = 0.6f)
        {
            if (combat == null || combat.Phase != CombatPhase.Planning || hero < 0 || hero >= combat.Party.Count)
                return new BotStep(BotAction.Wait);
            HeroState h = combat.Party[hero];
            if (!h.Alive || h.HasPlanned) return new BotStep(BotAction.Wait);
            TurnHand hand = h.Hand;
            if (combat.CanUseLuckyDie(hero) && h.Hp <= h.MaxHp * lowHpShare) return new BotStep(BotAction.Item);
            switch (hand.Phase)
            {
                case HandPhase.Ready:
                    return new BotStep(BotAction.Roll);
                case HandPhase.Farkled:
                    // Co-op: NO DICE ends the turn (the host passes it). Solo plans the skip itself.
                    return new BotStep(BotAction.Wait);
                case HandPhase.LuckyStrike:
                case HandPhase.Locked:
                    return new BotStep(BotAction.Bank);
            }
            // Choosing: pick each scoring die, as a player would (there is no TAKE ALL).
            bool[] mask = hand.ScoringMask();
            for (int i = 0; i < mask.Length; i++)
                if (mask[i] && !hand.Selected[i]) return new BotStep(BotAction.Toggle, i);
            bool push = !combat.HugePlayReady(hero) && hand.CanRoll && hand.DiceLeftToRoll >= 3 && hand.Points < 300;
            return new BotStep(push ? BotAction.Roll : BotAction.Bank);
        }
    }
}
