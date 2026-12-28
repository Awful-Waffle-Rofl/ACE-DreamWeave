using System;
using System.Threading;

using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// The owner's side of the no-resummon-while-fighting rule (<see cref="MuleCombatLockout"/>). Kept apart from Player_FightingMule.cs.
    /// </summary>
    partial class Player
    {
        /// <summary>
        /// Unix time in milliseconds of the last time this player's combat mule dealt or took damage, 0 for never. Written from the MULE's
        /// side, on its own landblock's thread (Pet.NotifyOwnerOfDamage when it deals damage, CombatPet.TakeDamage when it takes it), and read on the owner's: a long, so Volatile gives an atomic,
        /// visible read and write with no lock. Not persisted: a restart or a relog clears it, and so does the owner leaving the world.
        /// </summary>
        private long muleLastCombatUnixMs;

        /// <summary>Records that the combat mule fought at <paramref name="nowUnix"/>. Safe from any thread.</summary>
        internal void StampMuleCombat(double nowUnix) => Volatile.Write(ref muleLastCombatUnixMs, (long)(nowUnix * 1000.0));

        /// <summary>The last stamp in unix seconds, 0 for never. Safe from any thread.</summary>
        internal double MuleLastCombatUnix => Volatile.Read(ref muleLastCombatUnixMs) / 1000.0;

        /// <summary>Test seam: forgets the stamp.</summary>
        internal void ClearMuleCombatStamp() => Volatile.Write(ref muleLastCombatUnixMs, 0);

        /// <summary>Seconds a combat summon is still refused for because the mule fought recently, 0 when it may be summoned.</summary>
        internal double MuleCombatLockoutLeft(double nowUnix) =>
            MuleCombatLockout.SecondsLeft(MuleLastCombatUnix, nowUnix, PropertyManager.GetLong("mule_resummon_combat_lockout_seconds").Item);
    }
}
