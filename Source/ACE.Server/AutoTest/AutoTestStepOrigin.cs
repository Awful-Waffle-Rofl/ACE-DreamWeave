using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// Where <c>goto step</c> resolves a step's place FROM. The quest pin's rules take the player's own instance for a base placement (a base
    /// row has no realm) and for a location with no authored realm, so the answer depends on the realm the player stands in: after the
    /// Unbidden Door she is in realm 1, where the Holtburg landblock holds no NPCs. A test teleport must not inherit that. Pure.
    /// </summary>
    internal static class AutoTestStepOrigin
    {
        /// <summary>
        /// The step whose place <c>goto step</c> goes to, and whose weenie the reply names, with the guide to resolve it in: the step itself,
        /// unless it has no place of its own and has parts. Then it is the first part in list order that has one, in the guide of those parts
        /// (<see cref="QuestGuide.PartsGuide"/>). A step with no place anywhere is returned as it is.
        /// </summary>
        public static (QuestGuide Guide, QuestGuideStep Step) PlacedStep(QuestGuide guide, int index)
        {
            var step = guide.Steps[index];

            if (step.EffectivePin == null && guide.PartsGuide(index) is { } parts)
                foreach (var part in parts.Steps)
                    if (part.EffectivePin != null)
                        return (parts, part);

            return (guide, step);
        }

        /// <summary>
        /// The destination of a step. Resolved as a player standing in realm 0 would (the surface, where a guide's first steps are), then:
        /// <list type="number">
        /// <item>a guide that names a realm uses it when the step's NPC or <c>{wcid}</c> pin has a row in that realm and the realm-0 answer
        /// is a realm-0 (base) row: the realm's copy of the object is the one the guide means (its first row in cell, x, y, z order);</item>
        /// <item>or when the step has no placed object (text coordinates, a set-relative location, an absolute cell with no realm of its own)
        /// and the guide's realm does not keep the base landblock the realm-0 answer is in: the guide's content for that place lives there.</item>
        /// </list>
        /// Anything else stays in realm 0: a guide realm with no row for the NPC (the Unbidden Door guides, whose surface steps are base-world)
        /// and a step that authors its own realm (it carries it whichever origin is used). Null when the step has no place; <paramref name="pending"/>
        /// is true while a wcid placement is still loading.
        /// </summary>
        public static Position Resolve(QuestPinPlanner planner, IWcidPlacements placements, QuestGuide guide, QuestGuideStep step, Position current, out bool pending)
        {
            var home = planner.LocateTarget(guide, step, At(current, 0), out pending);

            if (pending || home == null || guide.Realm <= 0 || home.RealmID != 0)
                return home;

            var guideRealm = (ushort)guide.Realm;

            if (step.EffectivePin is ByWcidLocation w)
            {
                // The guide realm's own row, picked in the stable order goto npc uses; not through the planner, whose pick for a player standing in the
                // realm would prefer a base row in her own landblock.
                if (placements != null && placements.TryGet((uint)w.Wcid, out var list) && list != null)
                {
                    var rows = list.Where(p => p.Realm == guideRealm).OrderBy(p => p.Via == 0 ? 0 : 1).ThenBy(p => p.Cell).ThenBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z).ToList();

                    if (rows.Count > 0)
                        return new Position(rows[0].Cell, rows[0].X, rows[0].Y, rows[0].Z, 0f, 0f, 0f, 1f, Position.InstanceIDFromVars(guideRealm, 0, false));
                }

                return home;
            }

            // An absolute location with a realm of its own is not the guide realm's to claim, and one in realm 0 is already where it says.
            if (step.EffectivePin is AbsoluteLocation { Realm: not null })
                return home;

            if (!planner.RealmKeepsBase(guideRealm, (ushort)(home.Cell >> 16)))
                return planner.LocateTarget(guide, step, At(current, guideRealm), out pending);

            return home;
        }

        private static Position At(Position current, ushort realm) => new Position(current, Position.InstanceIDFromVars(realm, 0, false));
    }
}
