using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A monster's thrown weapon in flight is the size of the one in its hand, and a monster whose weapon carries MultiShot throws a
    /// volley (Christmas boss Gladwick and Glumwick's Frost Snowball). The decisions are pure functions on Creature
    /// (ResolveThrownProjectileScale, PlanMonsterMultiShot); the live launch path needs a landblock, so the wiring is pinned as
    /// source, secondary to the function tests. The shipped snowball rows are pinned in WorldEventChristmasContentTests.
    /// </summary>
    [TestClass]
    public class MonsterThrownMultiShotTests
    {
        // ---- thrown projectile scale --------------------------------------------------------------

        [TestMethod]
        public void ThrownProjectileScale_IsTheHeldScale_ForAMonstersThrownWeapon()
        {
            // the boss's hand copy at the 0.67 multiplier: 1.4 x 0.67
            Assert.AreEqual(0.938f, Creature.ResolveThrownProjectileScale(false, true, true, 0.938f).Value, 1e-6f);
        }

        [TestMethod]
        public void ThrownProjectileScale_LeavesEveryOtherShotAlone()
        {
            Assert.IsNull(Creature.ResolveThrownProjectileScale(true, true, true, 0.938f), "a player's thrown weapon is unchanged");
            Assert.IsNull(Creature.ResolveThrownProjectileScale(false, false, true, 0.938f), "a bow or crossbow arrow is unchanged");
            Assert.IsNull(Creature.ResolveThrownProjectileScale(false, true, true, null), "a held weapon with no scale of its own keeps the weenie's");
        }

        [TestMethod]
        public void ThrownProjectileScale_AnUnflaggedThrower_KeepsTheOldScale()
        {
            // a Hold wave's corrupted chittick at scale 1.8, a finale boss at 0.67: the weapon does not opt in, so the projectile stays the weenie's own
            Assert.IsNull(Creature.ResolveThrownProjectileScale(false, true, false, 1.8f), "scaled up: unchanged");
            Assert.IsNull(Creature.ResolveThrownProjectileScale(false, true, false, 0.67f), "scaled down: unchanged");
        }

        // ---- the volley plan ----------------------------------------------------------------------

        private static List<float> Extras(int count) => Enumerable.Repeat(1.0f, count).ToList();

        [TestMethod]
        public void Plan_NoExtraBalls_PlansNothing()
        {
            Assert.AreEqual(0, Creature.PlanMonsterMultiShot(Extras(0), 3).Count);
            Assert.AreEqual(0, Creature.PlanMonsterMultiShot(null, 3).Count);
        }

        [TestMethod]
        public void Plan_TwoExtraBalls_AndNoOtherTarget_SpreadAtThePrimary_OnBothSides()
        {
            var balls = Creature.PlanMonsterMultiShot(Extras(2), 0);

            Assert.AreEqual(2, balls.Count, "2 extra balls = 3 a throw with the main one");
            CollectionAssert.AreEqual(new[] { -1, -1 }, balls.Select(b => b.TargetIndex).ToArray(), "both at the primary");
            CollectionAssert.AreEqual(new[] { 1, -1 }, balls.Select(b => b.LateralSlot).ToArray(), "one each side of the main ball");
        }

        [TestMethod]
        public void Plan_OneOtherTarget_TakesOneBall_AndTheLastSpreadsAtThePrimary()
        {
            var balls = Creature.PlanMonsterMultiShot(Extras(2), 1);

            CollectionAssert.AreEqual(new[] { 0, -1 }, balls.Select(b => b.TargetIndex).ToArray());
            CollectionAssert.AreEqual(new[] { 0, 1 }, balls.Select(b => b.LateralSlot).ToArray(), "the target ball leaves the centre, the spread ball steps aside");
        }

        [TestMethod]
        public void Plan_AsManyTargetsAsBalls_OneBallEach_NoSpread()
        {
            var balls = Creature.PlanMonsterMultiShot(Extras(2), 2);

            CollectionAssert.AreEqual(new[] { 0, 1 }, balls.Select(b => b.TargetIndex).ToArray());
            Assert.IsTrue(balls.All(b => b.LateralSlot == 0));
        }

        [TestMethod]
        public void Plan_MoreTargetsThanBalls_NeverMoreBallsThanTheWeaponGrants()
        {
            Assert.AreEqual(2, Creature.PlanMonsterMultiShot(Extras(2), 9).Count);
        }

        [TestMethod]
        public void Plan_FourSpreadBalls_StepOutPlusMinusOnePlusMinusTwo_AndKeepTheirOwnMultiplier()
        {
            var balls = Creature.PlanMonsterMultiShot(new List<float> { 0.5f, 0.6f, 0.7f, 0.8f }, 0);

            CollectionAssert.AreEqual(new[] { 1, -1, 2, -2 }, balls.Select(b => b.LateralSlot).ToArray());
            CollectionAssert.AreEqual(new[] { 0.5f, 0.6f, 0.7f, 0.8f }, balls.Select(b => b.DamageMultiplier).ToArray());
        }

        // ---- wiring (secondary source pins) -------------------------------------------------------

        [TestMethod]
        public void LaunchProjectile_StampsTheHeldScale_BeforeThePhysicsObjectIsBuilt()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Missile.cs"),
                "public WorldObject LaunchProjectile(");

            var resolve = Regex.Match(body, @"ResolveThrownProjectileScale\(\s*player\s*!=\s*null\s*,\s*ammo\.IsThrownWeapon\s*,\s*ammo\.ThrownProjectileMatchesHeldScale\s*,\s*ammo\.ObjScale\s*\)");
            Assert.IsTrue(resolve.Success, "the held ammo's scale, for a non-player shooter's thrown weapon");

            var stamp = Regex.Match(body, @"proj\.ObjScale\s*=\s*matchedScale");
            var physics = body.IndexOf("SetProjectilePhysicsState(proj", System.StringComparison.Ordinal);

            Assert.IsTrue(stamp.Success && stamp.Index < physics && resolve.Index < stamp.Index, "stamped before SetProjectilePhysicsState builds the physics object from ObjScale");
            Assert.IsTrue(Regex.IsMatch(body, @"proj\.MultiShotDamageFraction\s*=\s*damageFraction"), "a ball's damage share rides the projectile");
        }

        [TestMethod]
        public void MonsterLaunchMissile_SendsTheVolley_ForANonPetShooter_AfterTheMainBall()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Missile.cs"), "public void LaunchMissile()");

            Assert.IsTrue(Regex.IsMatch(body, @"LaunchProjectile\([^;]*\);\s*UpdateAmmoAfterLaunch\(ammo\);"), "the main ball is launched and the held ammo hidden once");
            Assert.IsTrue(Regex.IsMatch(body, @"projectile\s*!=\s*null\s*&&\s*!\(this is CombatPet\)\s*&&\s*target is Creature monsterPrimary\)\s*FireMonsterWeaponMultiShot\(launcher, ammo, weapon, monsterPrimary, projectileSpeed\)"),
                "a non-pet monster fires its weapon's extra balls");
        }

        [TestMethod]
        public void MonsterVolley_NeverSpendsOrUnwieldsTheHeldWeapon()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Missile.cs"),
                "internal void FireMonsterWeaponMultiShot(");

            Assert.IsFalse(Regex.IsMatch(body, @"UpdateAmmoAfterLaunch|TryUnwield|\.Destroy\(|SetStackSize"), "the extra balls are new projectiles; the wielded ball stays");
            Assert.IsTrue(Regex.IsMatch(body, @"LaunchProjectile\(launcher, ammo, ballTarget, origin, orientation, velocity, damageFraction: ball\.DamageMultiplier, extraVolleyBall: true\)"), "each ball is a real projectile carrying its share");
        }

        [TestMethod]
        public void CollisionHelper_AppliesTheBallsDamageShare_ToAMonstersHit()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/ProjectileCollisionHelper.cs"),
                "public static void OnCollideObject(WorldObject worldObject, WorldObject target)");

            var calc = body.IndexOf("DamageEvent.CalculateDamage(sourceCreature, targetCreature, worldObject", System.StringComparison.Ordinal);
            var share = Regex.Match(body, @"damageEvent\.Damage\s*\*=\s*worldObject\.MultiShotDamageFraction");

            Assert.IsTrue(calc >= 0 && share.Success && share.Index > calc, "scaled right after the roll, before reflect and TakeDamage read it");
        }

        // ---- extra balls never feed the shooter's miss counter ------------------------------------

        [TestMethod]
        public void ExtraVolleyBall_DoesNotCountTowardTheShootersMisses_TheMainBallDoes()
        {
            Assert.IsFalse(ProjectileCollisionHelper.CountsAsMissileMiss(false), "an extra ball's scenery hit is not a miss");
            Assert.IsTrue(ProjectileCollisionHelper.CountsAsMissileMiss(true), "the main ball (and every other projectile) counts as before");
        }

        [TestMethod]
        public void MissCounter_IsOnlyFedByAProjectileThatCounts()
        {
            var helper = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/ProjectileCollisionHelper.cs"),
                "public static void OnCollideEnvironment(WorldObject worldObject)");
            Assert.IsTrue(Regex.IsMatch(helper, @"if\s*\(\s*CountsAsMissileMiss\(worldObject\.CountsTowardMissileMisses\)\s*\)\s*creature\.MonsterProjectile_OnCollideEnvironment\(\)"),
                "the shooter's counter is only fed by a projectile that counts");
        }

        [TestMethod]
        public void ExtraBalls_AreMarkedNotToCount_BeforeTheyEnterTheWorld_AndEveryOtherProjectileCounts()
        {
            var launch = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Missile.cs"), "public WorldObject LaunchProjectile(");
            var stamp = Regex.Match(launch, @"proj\.CountsTowardMissileMisses\s*=\s*!extraVolleyBall");
            Assert.IsTrue(stamp.Success && stamp.Index < launch.IndexOf("LandblockManager.AddObject(proj)", System.StringComparison.Ordinal), "stamped before AddObject");

            Assert.IsTrue(Regex.IsMatch(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/WorldObject.cs"), @"public bool CountsTowardMissileMisses\s*=\s*true;"), "every projectile counts unless a volley marks it");
        }

        // ---- extra-target selection ---------------------------------------------------------------

        [TestMethod]
        public void Reach_IsWithinTwentyOfThePrimary_AndWithinTheShootersRange()
        {
            Assert.IsTrue(Creature.IsMonsterMultiShotCandidateInReach(Creature.MultiShotTargetProximityRange, 30f, 30f), "both limits are inclusive");
            Assert.IsFalse(Creature.IsMonsterMultiShotCandidateInReach(Creature.MultiShotTargetProximityRange + 0.1f, 10f, 30f), "too far from the primary");
            Assert.IsFalse(Creature.IsMonsterMultiShotCandidateInReach(5f, 30.1f, 30f), "out of the shooter's missile range");
            Assert.IsFalse(Creature.IsMonsterMultiShotCandidateInReach(float.MaxValue, 10f, 30f), "a missing position (DistanceTo's MaxValue) is never in reach");
        }

        [TestMethod]
        public void ExtraTargets_ComeFromTheMonstersOwnFilteredTargets_WithGlobalDistances()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Missile.cs"), "internal void FireMonsterWeaponMultiShot(");

            Assert.IsTrue(Regex.IsMatch(body, @"FilterOutdoorPerimeterTargets\(\s*FilterTetheredTargets\(\s*GetAttackTargets\(\)\s*\)\s*\)"), "the tether and perimeter filters the monster's own pick applies");
            Assert.IsFalse(Regex.IsMatch(body, @"Location\.Pos\b"), "no landblock-local position arithmetic");
            Assert.IsTrue(Regex.IsMatch(body, @"IsMonsterMultiShotCandidateInReach\(\s*candidate\.Location\.DistanceTo\(primary\.Location\)\s*,\s*candidate\.Location\.DistanceTo\(Location\)\s*,\s*maxRange\s*\)"), "global distances");
        }
    }
}
