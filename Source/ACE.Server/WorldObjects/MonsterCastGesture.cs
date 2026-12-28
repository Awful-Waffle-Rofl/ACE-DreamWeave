using System;
using System.Collections.Generic;
using ACE.Entity.Enum;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// The wind-up motion a monster plays when it casts, for motion tables that have no CastSpell animation.
    ///
    /// PreCastMotion broadcasts MotionCommand.CastSpell. A table with no CastSpell link for the creature's stance
    /// plays nothing and reports a length of 0, so the caster just stands there. The lugian table 0x09000006 is the
    /// known case: it has no Magic stance and no CastSpell in HandCombat or NonCombat. Rather than swap the body,
    /// this maps such a table to a gesture it does have, played as the cast wind-up.
    ///
    /// The map is narrow on purpose: a table is only consulted when its CastSpell length is 0. Every creature whose
    /// table has CastSpell keeps it exactly as before.
    ///
    /// Two layers, in this order, when CastSpell is absent for the creature's CURRENT stance:
    ///   1. <see cref="Fallbacks"/>: a table with no cast-like motion at all (the lugian table) is mapped by hand.
    ///   2. <see cref="TalismanGestures"/>: a table that has the stance but not CastSpell in it (the old Tumerok body
    ///      0x090000C0, 0x0900000A, 0x0900008D, 0x090000F7 in Magic stance, measured from client_portal.dat) still carries
    ///      the talisman gestures a player casts with, so the first of those the stance can play is used.
    /// If neither layer finds a playable motion the answer is CastSpell, as before.
    /// </summary>
    public static class MonsterCastGesture
    {
        /// <summary>Motion table id -> wind-up gesture used when that table has no CastSpell animation.</summary>
        public static readonly IReadOnlyDictionary<uint, MotionCommand> Fallbacks = new Dictionary<uint, MotionCommand>
        {
            // Lugian: Twitch1 (0x10000051) is linked from Ready in HandCombat and NonCombat, 2.27 s unscaled
            { 0x09000006, MotionCommand.Twitch1 },
        };

        /// <summary>
        /// The talisman gestures a player's spells end in (SpellComponentsTable, Type = Talisman), in the order a monster
        /// prefers them when it must borrow one: the harm gesture first because most monster spells are harmful.
        /// </summary>
        public static readonly IReadOnlyList<MotionCommand> TalismanGestures = new[]
        {
            MotionCommand.MagicHarm,
            MotionCommand.MagicRecoilMissile,
            MotionCommand.MagicClap,
            MotionCommand.MagicBlast,
            MotionCommand.MagicPenalty,
            MotionCommand.MagicBonus,
            MotionCommand.MagicHeal,
            MotionCommand.MagicTransfer,
            MotionCommand.MagicEnchantItem,
            MotionCommand.MagicVision,
            MotionCommand.MagicPortal,
            MotionCommand.MagicSelfHead,
            MotionCommand.MagicSelfHeart,
            MotionCommand.MagicPray,
        };

        /// <summary>
        /// The wind-up motion for a cast: CastSpell when the creature's stance plays it, else the table's hand-mapped
        /// fallback, else the first talisman gesture <paramref name="lengthOf"/> says the stance can play (length &gt; 0),
        /// else CastSpell. <paramref name="lengthOf"/> is the table lookup for the creature's current stance.
        /// </summary>
        public static MotionCommand Resolve(uint motionTableId, float castSpellLength, Func<MotionCommand, float> lengthOf)
        {
            if (castSpellLength > 0.0f)
                return MotionCommand.CastSpell;

            if (Fallbacks.TryGetValue(motionTableId, out var fallback))
                return fallback;

            foreach (var gesture in TalismanGestures)
                if (lengthOf(gesture) > 0.0f)
                    return gesture;

            return MotionCommand.CastSpell;
        }

        /// <summary>
        /// The windup gestures the stance can actually play. A scarab windup the table lacks (the Purple scarab windup on the
        /// Tumerok body) is a motion the client has no animation for; it plays nothing and only adds a no-op ahead of the
        /// real cast gesture, so it is not sent.
        /// </summary>
        public static List<MotionCommand> PlayableWindups(IEnumerable<MotionCommand> windups, Func<MotionCommand, float> lengthOf)
        {
            var playable = new List<MotionCommand>();

            foreach (var windup in windups)
                if (lengthOf(windup) > 0.0f)
                    playable.Add(windup);

            return playable;
        }

        /// <summary>
        /// CastSpell when the table has that animation (length &gt; 0) or has no fallback entry; otherwise the table's fallback gesture.
        /// Hand-mapped layer only; PreCastMotion uses <see cref="Resolve"/>, which adds the talisman layer.
        /// </summary>
        public static MotionCommand Select(uint motionTableId, float castSpellLength)
        {
            if (castSpellLength > 0.0f)
                return MotionCommand.CastSpell;

            return Fallbacks.TryGetValue(motionTableId, out var fallback) ? fallback : MotionCommand.CastSpell;
        }

        /// <summary>
        /// The wind-up length PreCastMotion returns: the CastSpell length when CastSpell is what plays, otherwise the
        /// length of the fallback gesture (lengthOf is the table lookup for that motion).
        /// </summary>
        public static float PreCastLength(MotionCommand castMotion, float castSpellLength, Func<MotionCommand, float> lengthOf)
        {
            if (castMotion == MotionCommand.CastSpell)
                return castSpellLength;

            return lengthOf(castMotion);
        }
    }
}
