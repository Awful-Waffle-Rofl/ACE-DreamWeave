using System;
using System.Collections.Generic;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// Who earns a kill for the quest tracker's kill detectors: the same recipients Creature.OnDeath_HandleKillTask walks for a kill task,
    /// WITHOUT its <c>fellow_kt_killer</c> gate. Every damager with damage above zero (the player, or the owner of a damaging pet), and
    /// every fellow of such a damager within kill-task range (<c>Fellowship.WithinRange</c>), each player once. A fellow is credited
    /// whether or not the damager is tracking the guide: the tracker is informational, and each recipient is later judged on its own
    /// primary guide. Pure and generic so it runs without a live Player.
    /// </summary>
    public static class KillCreditRecipients
    {
        /// <param name="damagers">One entry per damage-history row: the player it resolves to (the attacker, or a pet's owner; null when neither is a player) and its total damage.</param>
        /// <param name="fellowsInRange">The fellows of a damager within kill-task range (null or empty when it has no fellowship).</param>
        public static List<T> Resolve<T>(IEnumerable<(T Player, float TotalDamage)> damagers, Func<T, IEnumerable<T>> fellowsInRange, IEqualityComparer<T> comparer = null)
            where T : class
        {
            var seen = new HashSet<T>(comparer ?? EqualityComparer<T>.Default);
            var result = new List<T>();

            foreach (var (player, totalDamage) in damagers)
            {
                if (totalDamage <= 0 || player == null)
                    continue;

                if (seen.Add(player))
                    result.Add(player);

                var fellows = fellowsInRange?.Invoke(player);

                if (fellows == null)
                    continue;

                foreach (var fellow in fellows)
                    if (fellow != null && seen.Add(fellow))
                        result.Add(fellow);
            }

            return result;
        }
    }
}
