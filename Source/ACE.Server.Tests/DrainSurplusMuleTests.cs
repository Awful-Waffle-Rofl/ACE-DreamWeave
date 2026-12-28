using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Drain Health's surplus (Transfusion) reaches the caster's own fighting mule (report R-RHV4E, 2026-12-21). The mule holds no
    /// pet slot (Player.CombatMule), so the recipient list has to name it. Everything here runs on in-memory objects through the
    /// function the live cast calls, WorldObject.CollectDrainSurplusRecipients.
    /// </summary>
    [TestClass]
    public class DrainSurplusMuleTests
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<IsDestroyed>k__BackingField")]
        private static extern ref bool DestroyedField(WorldObject wo);

        private static readonly Landblock Here = (Landblock)RuntimeHelpers.GetUninitializedObject(typeof(Landblock));
        private static readonly Landblock Elsewhere = (Landblock)RuntimeHelpers.GetUninitializedObject(typeof(Landblock));

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();   // building a creature reads settings; unseeded, a class run alone would ask the database
        }

        private static Player Caster()
        {
            var caster = FightingMuleTestKit.BarePlayer();
            caster.CurrentLandblock = Here;
            return caster;
        }

        /// <summary>A hurt creature standing <paramref name="meters"/> east of the caster on the caster's landblock.</summary>
        private static T Hurt<T>(T creature, Player caster, float meters = 2.0f, uint health = 40) where T : Creature
        {
            creature.CurrentLandblock = Here;
            var at = new Position(caster.Location);
            at.PositionX += meters;
            creature.Location = at;
            creature.Health.Current = health;
            Assert.IsTrue(health == creature.Health.MaxValue || creature.Health.Missing > 0, "fixture: the creature must be hurt");
            return creature;
        }

        private static List<Creature> Collect(Player caster, IEnumerable<Creature> fellows, out List<uint> missing, out ulong total) =>
            WorldObject.CollectDrainSurplusRecipients(caster, fellows, Here, caster.Location, out missing, out total);

        private static List<Creature> Collect(Player caster) => Collect(caster, null, out _, out _);

        [TestMethod]
        public void TheCastersOwnMule_IsARecipient_AfterFellowsAndBothPetSlots()
        {
            var caster = Caster();
            var fellow = Hurt(FightingMuleTestKit.PetOf(FightingMuleTestKit.BarePlayer(9502, "Fellow")), caster, health: 90);
            var primary = Hurt(FightingMuleTestKit.PetOf(caster), caster, health: 80);
            var secondary = Hurt(FightingMuleTestKit.PetOf(caster), caster, health: 70);
            var mule = Hurt(FightingMuleTestKit.MuleOf(caster), caster, health: 40);
            caster.CurrentActivePet = primary;
            caster.SecondaryActivePet = secondary;
            caster.CombatMule = mule;

            var results = Collect(caster, new Creature[] { fellow }, out var missing, out var total);

            CollectionAssert.AreEqual(new Creature[] { fellow, primary, secondary, mule }, results,
                "the order is the largest-remainder tie-break order: existing recipients keep their places, the mule comes last");
            CollectionAssert.AreEqual(new[] { fellow.Health.Missing, primary.Health.Missing, secondary.Health.Missing, mule.Health.Missing }, missing);
            Assert.AreEqual((ulong)fellow.Health.Missing + primary.Health.Missing + secondary.Health.Missing + mule.Health.Missing, total,
                "the mule's missing health widens the drain's transfer budget like any other recipient's");
        }

        [TestMethod]
        public void AMuleAlone_IsEnoughForASoloCaster()
        {
            var caster = Caster();
            var mule = Hurt(FightingMuleTestKit.MuleOf(caster), caster);
            caster.CombatMule = mule;

            Assert.IsTrue(WorldObject.HasOwnDrainSummon(caster), "the caster gate must pass with a mule and no pet and no fellowship");
            CollectionAssert.AreEqual(new Creature[] { mule }, Collect(caster));
        }

        [TestMethod]
        public void HasOwnDrainSummon_IsFalseWithNothingOut_AndForAMonsterCaster()
        {
            var caster = Caster();

            Assert.IsFalse(WorldObject.HasOwnDrainSummon(caster));
            Assert.IsFalse(WorldObject.HasOwnDrainSummon(null));

            caster.CurrentActivePet = FightingMuleTestKit.PetOf(caster);
            Assert.IsTrue(WorldObject.HasOwnDrainSummon(caster));

            caster.CurrentActivePet = null;
            caster.SecondaryActivePet = FightingMuleTestKit.PetOf(caster);
            Assert.IsTrue(WorldObject.HasOwnDrainSummon(caster));
        }

        [TestMethod]
        public void AnotherPlayersMule_IsNeverARecipient()
        {
            var caster = Caster();
            var other = FightingMuleTestKit.BarePlayer(9502, "Other");
            other.CurrentLandblock = Elsewhere;   // the fellow itself is filtered out, so only its mule is in question
            var theirs = Hurt(FightingMuleTestKit.MuleOf(other), caster);
            other.CombatMule = theirs;

            Assert.IsNull(Collect(caster, new Creature[] { other }, out var missing, out var total), "a fellow's mule is not read, however near and hurt");
            Assert.IsNull(missing);
            Assert.AreEqual(0UL, total);

            // control: the very same mule, held by the caster, does qualify
            caster.CombatMule = theirs;
            CollectionAssert.AreEqual(new Creature[] { theirs }, Collect(caster));
        }

        [TestMethod]
        public void ADeadDestroyedAbsentOrUnhurtMule_IsSkipped()
        {
            var caster = Caster();

            Assert.IsNull(Collect(caster), "no mule at all");

            var mule = Hurt(FightingMuleTestKit.MuleOf(caster), caster);
            caster.CombatMule = mule;
            Assert.IsNotNull(Collect(caster), "control: this mule qualifies before each change below");

            mule.Health.Current = 0;
            Assert.IsNull(Collect(caster), "dead");
            mule.Health.Current = 40;

            DestroyedField(mule) = true;
            Assert.IsNull(Collect(caster), "destroyed");
            DestroyedField(mule) = false;

            mule.Health.Current = mule.Health.MaxValue;
            Assert.IsNull(Collect(caster), "nothing missing");
        }

        [TestMethod]
        public void AMuleOutOfReach_IsSkipped()
        {
            var caster = Caster();
            var mule = Hurt(FightingMuleTestKit.MuleOf(caster), caster, meters: WorldObject.DrainSurplusRange - 0.5f);
            caster.CombatMule = mule;
            Assert.IsNotNull(Collect(caster), "control: just inside the range");

            mule.CurrentLandblock = Elsewhere;
            Assert.IsNull(Collect(caster), "another landblock");

            Hurt(mule, caster, meters: WorldObject.DrainSurplusRange + 0.5f);
            Assert.IsNull(Collect(caster), "beyond the surplus range");
        }

        [TestMethod]
        public void AMuleInADuel_IsFedLikeAnyPlayerHealOnIt()
        {
            var caster = Caster();
            var mule = Hurt(FightingMuleTestKit.MuleOf(caster), caster);
            var rival = FightingMuleTestKit.MuleOf(FightingMuleTestKit.BarePlayer(9502, "Other"));
            mule.AttackTarget = rival;
            caster.CombatMule = mule;

            // no player heal on a mule is refused for a duel (design rule 12b: any player may heal any mule; Player_Magic and Healer
            // ask nothing about duels), so the surplus is not refused either
            CollectionAssert.AreEqual(new Creature[] { mule }, Collect(caster));
        }

        /// <summary>The secondary pin: the live cast still goes through the two functions tested above.</summary>
        [TestMethod]
        public void TheLiveCast_AsksBothFunctions()
        {
            var body = PooledLootSourceText.MethodBody(
                PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/WorldObject_Magic.cs"), "private List<Creature> GetDrainSurplusFellows(");

            StringAssert.Matches(body, new Regex(@"hasSummon:\s*HasOwnDrainSummon\(caster\),"));
            StringAssert.Matches(body, new Regex(@"var results = CollectDrainSurplusRecipients\(caster,\s*caster\.Fellowship\?\.GetFellowshipMembers\(\)\.Values,"));
        }
    }
}
