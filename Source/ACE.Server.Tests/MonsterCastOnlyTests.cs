using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// PropertyBool.AiCastOnly (9105): a creature with it set never melees or shoots. A spell roll that does not
    /// fire skips the attack and waits one magic-attack interval instead of falling to Melee or Missile.
    ///
    /// Creatures are built as in TauntCastGateTests, from an in-memory weenie with no spell book, so the spell
    /// roll fails before any PropertyManager read (HasKnownSpells is false) and the Taunt gate is never reached.
    /// No PropertyManager key is read by any test here, so nothing is seeded.
    /// </summary>
    [TestClass]
    public class MonsterCastOnlyTests
    {
        private static uint nextGuid = 0x7F5D0000;
        private static uint nextWcid = 995800;

        private static readonly Landblock SpawnedLandblock = (Landblock)RuntimeHelpers.GetUninitializedObject(typeof(Landblock));

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
        }

        private static Creature NewCreature(bool castOnly)
        {
            var bools = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } };

            if (castOnly)
                bools[PropertyBool.AiCastOnly] = true;

            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, castOnly ? "cast-only" : "ordinary" } },
                PropertiesBool = bools,
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 },
                },
            };

            var c = new Creature(weenie, new ObjectGuid(nextGuid++));
            c.Location = new Position(0x00010064, 50.0f, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0);
            c.CurrentLandblock = SpawnedLandblock;
            c.MonsterState = Creature.State.Awake;
            c.IsAwake = true;
            return c;
        }

        // ---- the pure helper -------------------------------------------------------------------------------

        [TestMethod]
        public void CastOnlyAttack_Table()
        {
            Assert.AreEqual(CombatType.Melee, Creature.CastOnlyAttack(false, CombatType.Melee));
            Assert.AreEqual(CombatType.Missile, Creature.CastOnlyAttack(false, CombatType.Missile));
            Assert.AreEqual(CombatType.Magic, Creature.CastOnlyAttack(false, CombatType.Magic));
            Assert.AreEqual(CombatType.Magic, Creature.CastOnlyAttack(true, CombatType.Magic));
            Assert.IsNull(Creature.CastOnlyAttack(true, CombatType.Melee));
            Assert.IsNull(Creature.CastOnlyAttack(true, CombatType.Missile));
        }

        [TestMethod]
        public void AiCastOnly_IsPropertyBool9105_AndTheAccessorRoundTrips()
        {
            Assert.AreEqual(9105, (int)PropertyBool.AiCastOnly);

            var c = NewCreature(false);
            Assert.IsFalse(c.AiCastOnly);

            c.AiCastOnly = true;
            Assert.IsTrue(c.AiCastOnly);
            Assert.AreEqual(true, c.GetProperty(PropertyBool.AiCastOnly));

            c.AiCastOnly = false;
            Assert.IsFalse(c.AiCastOnly);
            Assert.IsNull(c.GetProperty(PropertyBool.AiCastOnly), "false removes the property rather than storing false");
        }

        // ---- selection on a real creature ------------------------------------------------------------------

        [TestMethod]
        public void CastOnlyCreature_WithNoSpellThatFires_NeverChoosesMelee()
        {
            var c = NewCreature(true);

            for (var i = 0; i < 100; i++)
                Assert.IsNull(c.SelectAttackType(), $"call {i}");
        }

        /// <summary>
        /// Golden from origin/master: a spell-less creature with no launcher returned Melee from GetNextAttackType
        /// every time, and GetMaxRange returned 0.75 (MeleeRange). Measured on the unchanged tree (code identical to
        /// origin/master) with a 100-call probe before this change; the probe printed "GOLDEN: Melee MaxRange=0.75".
        /// </summary>
        [TestMethod]
        public void OrdinaryCreature_Unchanged()
        {
            var c = NewCreature(false);

            for (var i = 0; i < 100; i++)
            {
                Assert.AreEqual(CombatType.Melee, c.GetNextAttackType(), $"GetNextAttackType call {i}");
                Assert.AreEqual(CombatType.Melee, c.SelectAttackType(), $"SelectAttackType call {i}");
            }

            const double sentinel = 12345.0;
            c.PrevAttackTime = sentinel;
            c.CurrentAttack = null;

            Assert.IsTrue(c.TrySelectNextAttack());
            Assert.AreEqual(CombatType.Melee, c.CurrentAttack);
            Assert.AreEqual(0.75f, c.MaxRange);
            Assert.AreEqual(sentinel, c.PrevAttackTime, "an ordinary creature's selection must not touch PrevAttackTime");
        }

        [TestMethod]
        public void FailedRoll_ConsumesAMagicInterval_NoPerTickReroll()
        {
            var c = NewCreature(true);

            // first try: the roll fails, the attack is skipped and PrevAttackTime starts a magic interval now.
            // PrevAttackTime is put well in the past: RunningTime is near zero in a fresh test host, so 0.0 would
            // still be inside the first interval.
            c.PrevAttackTime = Timers.RunningTime - 1000.0;
            var before = Timers.RunningTime;
            Assert.IsFalse(c.TrySelectNextAttack());
            var after = Timers.RunningTime;

            Assert.IsNull(c.CurrentAttack, "a skipped attack leaves CurrentAttack null");
            Assert.IsTrue(c.PrevAttackTime >= before && c.PrevAttackTime <= after,
                $"PrevAttackTime {c.PrevAttackTime} must be RunningTime ({before}..{after})");
            Assert.IsTrue(c.NextMagicAttackTime > after, "the next try waits one magic interval");

            // inside the interval: selection is not re-entered, so PrevAttackTime keeps the value we put there
            var inside = Timers.RunningTime - 1.0;
            c.PrevAttackTime = inside;
            Assert.IsFalse(c.TrySelectNextAttack());
            Assert.AreEqual(inside, c.PrevAttackTime, "selection was re-entered before NextMagicAttackTime");
            Assert.IsNull(c.CurrentAttack);

            // past the interval: selection runs again, fails again, and restarts the interval
            c.PrevAttackTime = Timers.RunningTime - 1000.0;
            before = Timers.RunningTime;
            Assert.IsFalse(c.TrySelectNextAttack());
            Assert.IsTrue(c.PrevAttackTime >= before, "past NextMagicAttackTime the selection runs and restarts the interval");
            Assert.IsNull(c.CurrentAttack);
        }

        // ---- wiring ----------------------------------------------------------------------------------------

        [TestMethod]
        public void AllThreeSites_RouteThroughCastOnlyAttack()
        {
            const string combat = "Source/ACE.Server/WorldObjects/Monster_Combat.cs";
            const string tick = "Source/ACE.Server/WorldObjects/Monster_Tick.cs";

            // selection: the tick picks through TrySelectNextAttack, which picks through SelectAttackType
            var tickBody = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(tick), "public void Monster_Tick(double currentUnixTime)");
            StringAssert.Matches(tickBody, new Regex(@"if\s*\(\s*CurrentAttack\s*==\s*null\s*\)\s*\{\s*if\s*\(\s*!TrySelectNextAttack\(\)\s*\)\s*return;\s*\}"));
            Assert.IsFalse(Regex.IsMatch(tickBody, @"GetNextAttackType\s*\("), "the tick must not call GetNextAttackType directly");

            var combatCode = PooledLootSourceText.Read(combat);

            var select = PooledLootSourceText.ExpressionBody(combatCode, "internal CombatType? SelectAttackType()");
            StringAssert.Contains(select, "CastOnlyAttack(AiCastOnly, GetNextAttackType())");

            var trySelect = PooledLootSourceText.MethodBody(combatCode, "internal bool TrySelectNextAttack()");
            StringAssert.Matches(trySelect, new Regex(@"if\s*\(\s*AiCastOnly\s*&&\s*Timers\.RunningTime\s*<\s*NextMagicAttackTime\s*\)\s*return false;"));
            StringAssert.Matches(trySelect, new Regex(@"CurrentAttack\s*=\s*SelectAttackType\(\);"));
            StringAssert.Matches(trySelect, new Regex(@"PrevAttackTime\s*=\s*Timers\.RunningTime;\s*return false;"));

            // reroll and fallback inside GetMaxRange
            var maxRange = PooledLootSourceText.MethodBody(combatCode, "public float GetMaxRange()");
            StringAssert.Matches(maxRange, new Regex(@"CurrentAttack\s*=\s*SelectAttackType\(\);\s*if\s*\(\s*CurrentAttack\s*==\s*null\s*\)\s*return 0\.0f;"));
            StringAssert.Matches(maxRange, new Regex(@"CurrentAttack\s*=\s*CastOnlyAttack\(\s*AiCastOnly\s*,\s*NoLineOfSightFallbackAttack\(AiAllowedCombatStyle\)\s*\);\s*if\s*\(\s*CurrentAttack\s*==\s*null\s*\)\s*return 0\.0f;"));
            Assert.IsFalse(Regex.IsMatch(maxRange, @"GetNextAttackType\s*\("), "the LOS reroll must not call GetNextAttackType directly");

            // World Event hold: a cast-only hold monster whose LOS reroll skipped the attack reports no attack
            var hold = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_WorldEventHold.cs"),
                "private bool SelectHoldRangedAttack(bool canMissile, bool canMagic)");
            StringAssert.Matches(hold, new Regex(@"CurrentAttack\s*=\s*CombatType\.Magic;\s*MaxRange\s*=\s*GetMaxRange\(\);\s*if\s*\(\s*CurrentAttack\s*==\s*null\s*\)\s*return false;\s*return true;"));

            // GetNextAttackType itself is unchanged: the Taunt gate still sits ahead of the spell roll
            var next = PooledLootSourceText.MethodBody(combatCode, "public CombatType GetNextAttackType()");
            StringAssert.Contains(next, "HasKnownSpells && PassesTauntCastGate() && TryRollSpell()");
        }
    }
}
