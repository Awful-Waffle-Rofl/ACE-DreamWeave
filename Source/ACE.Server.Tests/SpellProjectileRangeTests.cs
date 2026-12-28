using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Server range limit for spell projectiles (docs/superpowers/specs/2026-12-23-spell-projectile-range-limit.md).
    /// The rule is a pure function, driven directly. The live call in UpdateObjectPhysics needs a physics world this
    /// harness does not have, so it is pinned by one source scan.
    /// </summary>
    [TestClass]
    public class SpellProjectileRangeTests
    {
        private const double General = 96.0;
        private const double PlayerWall = 40.0;

        private static bool IsPastLimit(ProjectileSpellType type, bool castByPlayer, float? travelled,
            double maxDistance = General, double playerWallMaxDistance = PlayerWall, bool alreadyImpacted = false)
        {
            return SpellProjectileRange.IsPastLimit(type, castByPlayer, alreadyImpacted, travelled, maxDistance, playerWallMaxDistance);
        }

        [DataTestMethod]
        [DataRow(ProjectileSpellType.Blast)]
        [DataRow(ProjectileSpellType.Bolt)]
        [DataRow(ProjectileSpellType.Streak)]
        [DataRow(ProjectileSpellType.Volley)]
        [DataRow(ProjectileSpellType.Arc)]
        [DataRow(ProjectileSpellType.Strike)]
        [DataRow(ProjectileSpellType.Undef)]
        public void NonWallNonRing_UsesTheGeneralLimit(ProjectileSpellType type)
        {
            foreach (var castByPlayer in new[] { true, false })
            {
                Assert.IsFalse(IsPastLimit(type, castByPlayer, 96.0f), $"{type} at the limit, castByPlayer {castByPlayer}");
                Assert.IsTrue(IsPastLimit(type, castByPlayer, 96.1f), $"{type} past the limit, castByPlayer {castByPlayer}");
            }
        }

        [TestMethod]
        public void PlayerWall_UsesThePlayerWallLimit()
        {
            Assert.IsFalse(IsPastLimit(ProjectileSpellType.Wall, true, 40.0f));
            Assert.IsTrue(IsPastLimit(ProjectileSpellType.Wall, true, 40.1f));
        }

        [TestMethod]
        public void WallNotCastByAPlayer_UsesTheGeneralLimit()
        {
            Assert.IsFalse(IsPastLimit(ProjectileSpellType.Wall, false, 40.1f));
            Assert.IsTrue(IsPastLimit(ProjectileSpellType.Wall, false, 96.1f));
        }

        [TestMethod]
        public void Ring_IsNeverRemovedByThisRule()
        {
            Assert.IsFalse(IsPastLimit(ProjectileSpellType.Ring, true, 1000.0f));
            Assert.IsFalse(IsPastLimit(ProjectileSpellType.Ring, false, 1000.0f));
        }

        [DataTestMethod]
        [DataRow(ProjectileSpellType.Undef)]
        [DataRow(ProjectileSpellType.Bolt)]
        [DataRow(ProjectileSpellType.Blast)]
        [DataRow(ProjectileSpellType.Volley)]
        [DataRow(ProjectileSpellType.Streak)]
        [DataRow(ProjectileSpellType.Arc)]
        [DataRow(ProjectileSpellType.Ring)]
        [DataRow(ProjectileSpellType.Wall)]
        [DataRow(ProjectileSpellType.Strike)]
        public void AlreadyImpacted_IsLeftForItsImpactToFinish(ProjectileSpellType type)
        {
            foreach (var castByPlayer in new[] { true, false })
                Assert.IsFalse(IsPastLimit(type, castByPlayer, 1000.0f, alreadyImpacted: true), $"{type}, castByPlayer {castByPlayer}");
        }

        [TestMethod]
        public void NoLaunchPoint_IsNeverRemoved()
        {
            Assert.IsFalse(IsPastLimit(ProjectileSpellType.Blast, true, null));
            Assert.IsFalse(IsPastLimit(ProjectileSpellType.Wall, true, null));
        }

        [DataTestMethod]
        [DataRow(0.0)]
        [DataRow(-1.0)]
        [DataRow(double.NaN)]
        public void GeneralLimitOff_LeavesOnlyThePlayerWallLimit(double off)
        {
            Assert.IsFalse(IsPastLimit(ProjectileSpellType.Blast, true, 1000.0f, maxDistance: off));
            Assert.IsFalse(IsPastLimit(ProjectileSpellType.Wall, false, 1000.0f, maxDistance: off));
            Assert.IsTrue(IsPastLimit(ProjectileSpellType.Wall, true, 40.1f, maxDistance: off));
        }

        [DataTestMethod]
        [DataRow(0.0)]
        [DataRow(-1.0)]
        [DataRow(double.NaN)]
        public void PlayerWallLimitOff_PlayerWallFollowsTheGeneralLimit(double off)
        {
            Assert.IsFalse(IsPastLimit(ProjectileSpellType.Wall, true, 40.1f, playerWallMaxDistance: off));
            Assert.IsTrue(IsPastLimit(ProjectileSpellType.Wall, true, 96.1f, playerWallMaxDistance: off));
        }

        [TestMethod]
        public void Settings_DefaultTo96And40()
        {
            Assert.AreEqual(General, DefaultPropertyManager.DefaultDoubleProperties[SpellProjectileRange.MaxDistanceKey].Item);
            Assert.AreEqual(PlayerWall, DefaultPropertyManager.DefaultDoubleProperties[SpellProjectileRange.PlayerWallMaxDistanceKey].Item);
        }

        [TestMethod]
        public void UpdateObjectPhysics_PassesBothSettingsAndRemovesQuietly()
        {
            var tick = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/WorldObject_Tick.cs");
            var body = PooledLootSourceText.MethodBody(tick, "public virtual bool UpdateObjectPhysics()");

            var call = new Regex(
                @"\}\s*else\s+if\s*\(\s*SpellProjectileRange\.IsPastLimit\(\s*" +
                @"spellProjectile\.SpellType,\s*" +
                @"spellProjectile\.ProjectileSource\s+is\s+Player,\s*" +
                @"spellProjectile\.IgnoreCollisions\s*==\s*true,\s*" +
                @"spellProjectile\.SpawnPos\?\.DistanceTo\(Location\),\s*" +
                @"PropertyManager\.GetDouble\(SpellProjectileRange\.MaxDistanceKey\)\.Item,\s*" +
                @"PropertyManager\.GetDouble\(SpellProjectileRange\.PlayerWallMaxDistanceKey\)\.Item\s*\)\s*\)\s*" +
                @"\{\s*PhysicsObj\.set_active\(false\);\s*Destroy\(\);\s*return false;\s*\}");

            Assert.IsTrue(call.IsMatch(body),
                "UpdateObjectPhysics must call SpellProjectileRange.IsPastLimit with both settings and then remove the projectile with Destroy(), not ProjectileImpact()");
        }

        [TestMethod]
        public void ProjectileImpact_MarksTheProjectileSoTheLimitLeavesItAlone()
        {
            // UpdateObjectPhysics reads IgnoreCollisions as "already impacted". Without this mark, a hit in the same
            // tick that crosses the limit would lose its explosion.
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/SpellProjectile.cs");
            var body = PooledLootSourceText.MethodBody(source, "public void ProjectileImpact()");

            StringAssert.Matches(body, new Regex(@"IgnoreCollisions\s*=\s*true;"));
        }
    }
}
