using ACE.Server.WorldEvents.Battle;

namespace ACE.Server.WorldObjects
{
    partial class Creature
    {
        /// <summary>The cached verdict of <see cref="IsBattleDeathUnearned"/>; null until the first read.</summary>
        private bool? battleDeathUnearned;

        /// <summary>The Battle army this creature fights for, read off its Faction1Bits (None for every other creature).</summary>
        public BattleSide BattleSide => BattleSides.SideOf(Faction1Bits);

        /// <summary>
        /// Battle: true when this creature is a Battle army member that died with no player damage on it (see
        /// <see cref="WorldEventBattleRules.IsUnearned"/>). Decided ONCE, on the first read, and cached, so the three
        /// consumers - OnDeath's reward gate, Die's corpse / emote / pooled-bank gates (both through
        /// <see cref="IsRewardlessDeath"/>) and the event's credit check (Objective.CountsAsCredit, which P4's Battle
        /// objective answers with the negation of this) - can never disagree, even if the damage history is pruned or
        /// changes between them. False for every creature that is not a Battle army member, before touching the
        /// damage history.
        /// </summary>
        public bool IsBattleDeathUnearned
        {
            get
            {
                if (battleDeathUnearned == null)
                {
                    var isBattle = BattleSide != BattleSide.None;

                    battleDeathUnearned = WorldEventBattleRules.IsUnearned(isBattle, isBattle ? DamageHistory.PlayerDamageDealt : 0f);
                }

                return battleDeathUnearned.Value;
            }
        }
    }
}
