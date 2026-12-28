using System;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Server.Entity;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// One visible melee swing the Drift Tier knight plays at a creature (<see cref="Creature.PlayDriftKnightSwing"/>): the motion
    /// command, the stance it was played in, how long the animation runs, how long after its start the blow connects, and the
    /// motion that was broadcast (null when there was no world to broadcast to).
    /// </summary>
    internal readonly record struct DriftKnightSwing(MotionCommand Command, MotionStance Stance, float AnimSeconds, float HitSeconds, Motion Motion);

    public partial class Creature
    {
        /// <summary>The turn speed a swing carries (the value monsters and the Hold knight's defend pose use).</summary>
        internal const float DriftKnightSwingTurnSpeed = 2.25f;

        /// <summary>A swing's length when the motion table gives none, and the share of it at which the blow connects when the table has no attack frame.</summary>
        internal const float DriftKnightDefaultSwingSeconds = 1.5f;

        internal const float DriftKnightDefaultHitShare = 1.0f / 3.0f;

        /// <summary>
        /// The swing motions this creature's motion table has in <paramref name="stance"/>, best first (pure over the table: the
        /// Hold defend pose's candidate list for the stance, filtered to what the table animates; the stance's first candidate when
        /// the table cannot be read). For a sword and shield: slashes, a backhand and thrusts.
        /// </summary>
        internal MotionCommand[] DriftKnightSwingMotions(MotionStance stance) => HoldDefendSwingMotions(stance);

        /// <summary>
        /// The swing's motion, as broadcast: <paramref name="command"/> in the creature's current stance, facing
        /// <paramref name="target"/> (TargetGuid, TurnSpeed), no movement (no StickToObject, no MoveTo). Pure.
        /// </summary>
        internal static Motion BuildDriftKnightSwingMotion(Creature knight, MotionCommand command, WorldObject target)
        {
            var motion = new Motion(knight, command, 1.0f);
            motion.MotionState.TurnSpeed = DriftKnightSwingTurnSpeed;
            motion.TargetGuid = target.Guid;

            return motion;
        }

        /// <summary>
        /// Wields every melee weapon and shield this creature carries in its pack, both, deterministically. The create-list wield pass
        /// (SelectWieldedTreasure) is a lottery for a creature that is an NPC (not Attackable, no targeting tactic): its shield is
        /// offered as a "weapon" next to the sword, one of the two is picked at random, and the other stays in the pack, so a
        /// sword-and-shield NPC shows only one of them some of the time. The Drift knight must show both, every run. A piece
        /// that will not wield goes back into the pack. Returns how many were wielded. Construction thread, before EnterWorld.
        /// </summary>
        internal int WieldInventoryArms()
        {
            var wielded = 0;

            foreach (var item in Inventory.Values.Where(i => i.CurrentWieldedLocation == null && (i.ValidLocations == EquipMask.MeleeWeapon || i.ValidLocations == EquipMask.Shield)).ToList())
            {
                if (!TryRemoveFromInventory(item.Guid))
                    continue;

                if (TryWieldObject(item, item.ValidLocations ?? 0))
                    wielded++;
                else
                    TryAddToInventory(item);
            }

            return wielded;
        }

        /// <summary>
        /// The Drift Tier knight's strike, the visible half (owner ruling 2026-12-04): plays one melee swing at
        /// <paramref name="target"/> in whatever combat stance he is in (a sword and shield for Defense Captain Tulmada; he is put in
        /// melee stance if he is not in one). <paramref name="roll"/> picks among the stance's swings. A swing is one motion
        /// broadcast: nothing here chases, paths, moves or damages anything, and he never leaves his spot. The caller's turn
        /// (Rotate) comes first. Landblock thread of this creature.
        /// </summary>
        internal DriftKnightSwing PlayDriftKnightSwing(WorldObject target, int roll)
        {
            if (CurrentLandblock != null && (CurrentMotionState == null || CurrentMotionState.Stance == MotionStance.NonCombat || CurrentMotionState.Stance == MotionStance.Invalid))
                SetCombatMode(CombatMode.Melee);

            var stance = CurrentMotionState?.Stance ?? MotionStance.HandCombat;

            if (stance == MotionStance.NonCombat || stance == MotionStance.Invalid)
                stance = GetCombatStance();

            var swings = DriftKnightSwingMotions(stance);
            var command = swings[(int)((uint)roll % (uint)swings.Length)];

            float length = 0;
            float hitShare = DriftKnightDefaultHitShare;

            try
            {
                length = ACE.Server.Physics.Animation.MotionTable.GetAnimationLength(MotionTableId, stance, command);

                var frames = ACE.Server.Physics.Animation.MotionTable.GetAttackFrames(MotionTableId, stance, command);

                if (frames != null && frames.Count > 0)
                    hitShare = Math.Clamp(frames[0].time, 0.0f, 1.0f);
            }
            catch (Exception)
            {
                // No motion table readable (no dats): the default length and hit share keep the rhythm.
            }

            if (!(length > 0))
                length = DriftKnightDefaultSwingSeconds;

            var motion = BuildDriftKnightSwingMotion(this, command, target);

            if (CurrentLandblock != null)
            {
                CurrentMotionState = motion;
                EnqueueBroadcastMotion(motion);
            }

            return new DriftKnightSwing(command, stance, length, length * hitShare, CurrentLandblock != null ? motion : null);
        }

        /// <summary>
        /// After a swing has run its length: puts the server's motion state back to Ready in the same stance, so a player who comes
        /// into view later is not shown the swing again. No broadcast (the client's own animation already returned to Ready), and
        /// nothing when a newer motion replaced the swing meanwhile.
        /// </summary>
        internal void EndDriftKnightSwing(Motion swing)
        {
            if (swing == null || IsDead || !ReferenceEquals(CurrentMotionState, swing))
                return;

            CurrentMotionState = new Motion(swing.Stance, MotionCommand.Ready);
        }
    }
}
