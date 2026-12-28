using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.Command.Handlers;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>The DriftTier emote verb's pure decision and message parse, its wiring, and the admin command parse.</summary>
    [TestClass]
    public class DriftTierTurnInTests
    {
        private static DriftTierDef Tier(bool enabled = true)
        {
            var o = DriftTierTestData.Good();
            o["enabled"] = enabled;
            var tier = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d);
            Assert.IsNotNull(tier, d);
            return tier;
        }

        private static System.Func<uint, int> Holds(params uint[] wcids)
        {
            var set = new HashSet<uint>(wcids);
            return w => set.Contains(w) ? 1 : 0;
        }

        private static readonly uint[] AllThree = { 1008755, 1008756, 1008757 };

        [TestMethod]
        public void Accepted_WhenEnabledIdlePresent_AndAllTomesHeld()
        {
            Assert.AreEqual(DriftTurnInDecision.Accepted,
                DriftTierTurnIn.Decide(true, Tier(), DriftTierState.Idle, npcPresent: true, Holds(AllThree)));
        }

        [TestMethod]
        public void MissingTomes_WhenAnyOneIsMissing()
        {
            for (var skip = 0; skip < 3; skip++)
            {
                var held = new List<uint>(AllThree);
                held.RemoveAt(skip);

                Assert.AreEqual(DriftTurnInDecision.MissingTomes,
                    DriftTierTurnIn.Decide(true, Tier(), DriftTierState.Idle, true, Holds(held.ToArray())), $"missing tome {skip}");
            }

            Assert.AreEqual(DriftTurnInDecision.MissingTomes, DriftTierTurnIn.Decide(true, Tier(), DriftTierState.Idle, true, Holds()));
        }

        [TestMethod]
        public void Busy_WhenSwitchOff_Draft_NotIdle_OrNpcGone_EvenWithAllTomes()
        {
            var all = Holds(AllThree);

            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.Decide(false, Tier(), DriftTierState.Idle, true, all), "master switch off");
            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.Decide(true, Tier(enabled: false), DriftTierState.Idle, true, all), "draft");
            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.Decide(true, Tier(), DriftTierState.Armed, true, all), "armed");
            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.Decide(true, Tier(), DriftTierState.Active, true, all), "active");
            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.Decide(true, Tier(), DriftTierState.Idle, false, all), "npc destroyed");
            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.Decide(true, null, DriftTierState.Idle, true, all), "no tier");
        }

        [TestMethod]
        public void Busy_WinsOverMissingTomes()
        {
            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.Decide(true, Tier(), DriftTierState.Active, true, Holds()));
        }

        [TestMethod]
        public void ParseMessage()
        {
            Assert.IsTrue(DriftTierTurnIn.TryParseMessage("summoning:arm", out var id, out var verb));
            Assert.AreEqual("summoning", id);
            Assert.AreEqual("arm", verb);

            Assert.IsTrue(DriftTierTurnIn.TryParseMessage(" summoning : ARM ", out id, out verb));
            Assert.AreEqual("summoning", id);
            Assert.AreEqual("arm", verb);

            foreach (var bad in new[] { null, "", "summoning", "summoning:", ":arm", "a:b:c" })
                Assert.IsFalse(DriftTierTurnIn.TryParseMessage(bad, out _, out _), bad ?? "(null)");
        }

        /// <summary>
        /// The turn-in's order: decide, ARM, then take the tomes, then Tell accepted. Arming first means a lost race takes nothing,
        /// and the take loop only runs after a successful arm. Pinned on source; the behaviour is tested through HandleGiveCore.
        /// </summary>
        [TestMethod]
        public void Source_RunArm_DecidesThenArmsThenTakes()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftTierTurnIn.cs");
            var body = PooledLootSourceText.MethodBody(source,
                "internal static DriftTurnInDecision RunArm(DriftTierManager manager, DriftTierDef tier, WorldObject npc, DriftTurnInPlayer p)");

            var decide = body.IndexOf("Decide(", System.StringComparison.Ordinal);
            var arm = body.IndexOf("manager.Arm(", System.StringComparison.Ordinal);
            var take = body.IndexOf("TakeTomes(", System.StringComparison.Ordinal);
            var accepted = body.IndexOf("Texts.Accepted", System.StringComparison.Ordinal);

            Assert.IsTrue(decide > 0 && arm > decide && take > arm && accepted > take, $"order decide {decide} < arm {arm} < take {take} < accepted {accepted}");

            var verb = PooledLootSourceText.MethodBody(source, "private static void ExecuteCore(DriftTierManager manager, WorldObject npc, Player player, string message)");
            var gate = verb.IndexOf("npc.WeenieClassId != tier.TurnIn.NpcWcid", System.StringComparison.Ordinal);
            var run = verb.IndexOf("RunArm(", System.StringComparison.Ordinal);
            Assert.IsTrue(gate > 0 && run > gate, "the emote verb only arms from the tier's own turn-in NPC");
        }

        [TestMethod]
        public void Source_EmoteManager_DispatchesTheVerb()
        {
            var body = PooledLootSourceText.MethodBody(
                PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EmoteManager.cs"),
                "public float ExecuteEmote(PropertiesEmote emoteSet, PropertiesEmoteAction emote, WorldObject targetObject = null)");

            Assert.IsTrue(Regex.IsMatch(body, @"case\s+EmoteType\.DriftTier\s*:\s*if\s*\(\s*player\s*!=\s*null\s*\)\s*ACE\.Server\.DriftTiers\.DriftTierTurnIn\.Execute\(\s*WorldObject\s*,\s*player\s*,\s*emote\.Message\s*\)\s*;\s*break;"));
        }

        [TestMethod]
        public void EmoteTypeValue_Is9006()
        {
            Assert.AreEqual(9006, (int)ACE.Entity.Enum.EmoteType.DriftTier);
            Assert.AreEqual(9005, (int)ACE.Entity.Enum.EmoteType.GiveFiber, "9005 is GiveFiber (Drift Tiers WP6)");
        }

        // ---- TakeTomes -------------------------------------------------------------------------------------------

        private sealed class RefundLog : IDriftTierRefund
        {
            public readonly List<string> Lines = new List<string>();

            public void Refund(DriftTierDef tier, DriftTierStarter starter, IReadOnlyList<uint> tomeWcids, string reason)
                => Lines.Add("[" + string.Join(",", tomeWcids) + "]");
        }

        private static (DriftTierManager Manager, RefundLog Refunds, DriftTierRun Run) Armed()
        {
            var refunds = new RefundLog();
            var store = DriftTierStore.Parse(new[] { ("testtier.json", DriftTierTestData.GoodJson) });
            var m = new DriftTierManager(new DriftTierEnvironment { Refund = refunds }, store);

            Assert.AreEqual(DriftTierArmRefusal.None, m.Arm("testtier", new DriftTierArmRequest { Starter = new DriftTierStarter(1, "P") }, out var run));
            return (m, refunds, run);
        }

        [TestMethod]
        public void TakeTomes_TakesAll_AndRecordsThem()
        {
            var (m, refunds, run) = Armed();
            var consumed = new List<uint>();

            Assert.AreEqual(DriftTomeTake.Taken, DriftTierTurnIn.TakeTomes(m, run.Tier, run, w => { consumed.Add(w); return true; }));

            CollectionAssert.AreEqual(AllThree, consumed);
            CollectionAssert.AreEqual(AllThree, m.RunOf("testtier").TakenTomeWcids.ToList());
            Assert.AreEqual(0, refunds.Lines.Count);
        }

        [TestMethod]
        public void TakeTomes_AbortBetweenTwoTakes_RefundsTheFirst_AndTheOrphanSecond()
        {
            var (m, refunds, run) = Armed();

            var result = DriftTierTurnIn.TakeTomes(m, run.Tier, run, w =>
            {
                if (w == AllThree[1])
                    m.End("testtier", DriftTierEndReason.Abort, "landed mid-turn-in");

                return true;
            });

            Assert.AreEqual(DriftTomeTake.RunEnded, result);
            CollectionAssert.AreEqual(new[] { "[1008755]", "[1008756]" }, refunds.Lines, "the End refunds the first; the tome consumed after it is refunded on its own");
            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
        }

        [TestMethod]
        public void TakeTomes_ConsumeFails_AbortsAndRefundsWhatWasTaken()
        {
            var (m, refunds, run) = Armed();

            var result = DriftTierTurnIn.TakeTomes(m, run.Tier, run, w => w != AllThree[2]);

            Assert.AreEqual(DriftTomeTake.Missing, result);
            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
            CollectionAssert.AreEqual(new[] { "[1008755,1008756]" }, refunds.Lines);
        }

        [TestMethod]
        public void LifespanEnd_IsCreationPlusLifespan()
        {
            var created = 1_800_000_000;
            Assert.AreEqual(ACE.Common.Time.GetDateTimeFromTimestamp(created).AddSeconds(180), DriftTierTurnIn.LifespanEnd(created, 180));
            Assert.IsNull(DriftTierTurnIn.LifespanEnd(created, null));
            Assert.IsNull(DriftTierTurnIn.LifespanEnd(null, 180));
        }

        // ---- /drifttier parse ------------------------------------------------------------------------------------

        [TestMethod]
        public void AdminParse()
        {
            Assert.AreEqual(DriftTierAdminVerb.Status, DriftTierAdminCommands.Parse(new string[0]).Verb);
            Assert.IsNull(DriftTierAdminCommands.Parse(new[] { "status" }).Error);
            Assert.AreEqual(DriftTierAdminVerb.Reload, DriftTierAdminCommands.Parse(new[] { "RELOAD" }).Verb);

            var arm = DriftTierAdminCommands.Parse(new[] { "arm", "summoning" });
            Assert.AreEqual((DriftTierAdminVerb.Arm, "summoning"), (arm.Verb, arm.TierId));
            Assert.IsNull(arm.Error);

            var end = DriftTierAdminCommands.Parse(new[] { "end", "summoning", "Abort" });
            Assert.AreEqual((DriftTierAdminVerb.End, "summoning", DriftTierEndReason.Abort), (end.Verb, end.TierId, end.Reason));
            Assert.AreEqual(DriftTierEndReason.Success, DriftTierAdminCommands.Parse(new[] { "end", "x", "success" }).Reason);
            Assert.AreEqual(DriftTierEndReason.Fail, DriftTierAdminCommands.Parse(new[] { "end", "x", "fail" }).Reason);

            foreach (var bad in new[] { new[] { "arm" }, new[] { "end", "x" }, new[] { "end", "x", "maybe" }, new[] { "status", "x" }, new[] { "frob" } })
                Assert.AreEqual(DriftTierAdminCommands.UsageText, DriftTierAdminCommands.Parse(bad).Error, string.Join(" ", bad));
        }
    }
}
