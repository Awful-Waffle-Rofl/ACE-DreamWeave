using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// announcements.armed: the lint, the broadcast exactly once when a turn-in is Accepted (tomes taken), never on a refusal or a
    /// lost race, and the live seam wired to the same channel announcements.start uses.
    /// </summary>
    [TestClass]
    public class DriftTierArmedAnnouncementTests
    {
        private static readonly uint[] Tomes = { 1008755, 1008756, 1008757 };
        private static uint nextGuid = 0x7F6E0000;

        [ClassInitialize]
        public static void Init(TestContext _) => TestGameTables.EnsureInitialized();

        private static JsonObject Tier(string armed)
        {
            var o = DriftTierTestData.Good();

            if (armed != null)
                o["announcements"]!.AsObject()["armed"] = armed;

            return o;
        }

        private static DriftTierStore Store(string armed = "{player} handed {tier} over; to the valley!")
            => DriftTierStore.Parse(new[] { ("testtier.json", Tier(armed).ToJsonString()) });

        private static Creature Npc()
        {
            var weenie = new Weenie
            {
                WeenieClassId = 39387,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Captain Tulmada" } },
            };

            var npc = new Creature(weenie, new ObjectGuid(nextGuid++));
            npc.Location = new Position(0x72C80025, 108f, 112f, 169.672f, 0f, 0f, 0f, 1f, 0);
            return npc;
        }

        private sealed class Harness
        {
            public readonly List<string> Announced = new List<string>();
            public readonly HashSet<uint> Pack = new HashSet<uint>(Tomes);
            public readonly DriftTierManager Manager;

            public Harness(DriftTierStore store)
            {
                Manager = new DriftTierManager(new DriftTierEnvironment { Announce = Announced.Add }, store);
            }

            public System.Func<uint, int> HeldHook;
            public System.Func<uint, bool> ConsumeHook;

            public DriftTurnInPlayer Seams() => new DriftTurnInPlayer
            {
                Starter = new DriftTierStarter(0x50000001, "Raider"),
                Held = w => HeldHook?.Invoke(w) ?? (Pack.Contains(w) ? 1 : 0),
                Consume = w => ConsumeHook?.Invoke(w) ?? Pack.Remove(w),
                Tell = _ => { },
                Trading = () => false,
            };
        }

        [TestMethod]
        public void Armed_IsOptional_AndLintedLikeStart()
        {
            var store = Store(null);
            Assert.AreEqual(1, store.Tiers.Count, string.Join("; ", store.Diagnostics));
            Assert.IsNull(store.Tiers[0].Announcements.Armed);

            foreach (var bad in new[] { "", "   ", new string('x', DriftTierStore.MaxTextLength + 1) })
            {
                Assert.IsNull(DriftTierStore.ParseFile("testtier.json", Tier(bad).ToJsonString(), out var r), $"'{bad}'");
                StringAssert.Contains(r, "announcements.armed");
            }
        }

        [TestMethod]
        public void Accepted_AnnouncesOnce_WithTheTokensFilled()
        {
            var h = new Harness(Store());

            Assert.AreEqual(DriftTurnInDecision.Accepted, DriftTierTurnIn.HandleGiveCore(h.Manager, Npc(), Tomes[0], h.Seams()));
            CollectionAssert.AreEqual(new[] { "Raider handed Test Tier over; to the valley!" }, h.Announced);

            // A second give while Armed is refused (Busy) and says nothing more.
            h.Pack.UnionWith(Tomes);
            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.HandleGiveCore(h.Manager, Npc(), Tomes[0], h.Seams()));
            Assert.AreEqual(1, h.Announced.Count);
        }

        [TestMethod]
        public void MissingTomes_DoesNotAnnounce()
        {
            var h = new Harness(Store());
            h.Pack.Remove(Tomes[2]);

            Assert.AreEqual(DriftTurnInDecision.MissingTomes, DriftTierTurnIn.HandleGiveCore(h.Manager, Npc(), Tomes[0], h.Seams()));
            Assert.AreEqual(0, h.Announced.Count);
        }

        [TestMethod]
        public void ALostArmRace_DoesNotAnnounce()
        {
            var h = new Harness(Store());
            var npc = Npc();
            var raced = false;

            // Another arm wins the slot between the decision (which read Idle) and this turn-in's own Arm.
            h.HeldHook = w =>
            {
                if (!raced)
                {
                    raced = true;
                    Assert.AreEqual(DriftTierArmRefusal.None, h.Manager.Arm("testtier", new DriftTierArmRequest { NpcGuid = npc.Guid.Full, NpcHandle = npc, Position = new Position(npc.Location) }, out _));
                }

                return 1;
            };

            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.HandleGiveCore(h.Manager, npc, Tomes[0], h.Seams()));
            Assert.AreEqual(0, h.Announced.Count, "the arm was refused: nothing taken, nothing announced");
            Assert.AreEqual(3, h.Pack.Count);
        }

        [TestMethod]
        public void ARunEndedMidTake_DoesNotAnnounce()
        {
            var h = new Harness(Store());
            var taken = 0;

            // The run is ended elsewhere after the first tome is consumed: TakeTomes reports RunEnded.
            h.ConsumeHook = w =>
            {
                if (++taken == 2)
                    h.Manager.End("testtier", DriftTierEndReason.Abort, "test", h.Manager.RunOf("testtier")?.RunId);

                return h.Pack.Remove(w);
            };

            Assert.AreEqual(DriftTurnInDecision.Busy, DriftTierTurnIn.HandleGiveCore(h.Manager, Npc(), Tomes[0], h.Seams()));
            Assert.AreEqual(0, h.Announced.Count);
        }

        [TestMethod]
        public void NoArmedLine_AnnouncesNothing()
        {
            var h = new Harness(Store(null));

            Assert.AreEqual(DriftTurnInDecision.Accepted, DriftTierTurnIn.HandleGiveCore(h.Manager, Npc(), Tomes[0], h.Seams()));
            Assert.AreEqual(0, h.Announced.Count);
        }

        [TestMethod]
        public void LiveAnnounce_UsesTheStartChannel_RelayedToDiscord()
        {
            var manager = PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftTierManager.cs");
            var runner = PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftDefenseRunner.cs");

            Assert.IsTrue(Regex.IsMatch(manager, @"Announce\s*=\s*text\s*=>\s*ACE\.Server\.WorldEvents\.WorldEventAnnouncer\.Broadcast\(\s*ACE\.Server\.WorldEvents\.WorldEventAnnouncer\.Global\(\s*text\s*\)\s*,\s*relayToDiscord:\s*true\s*\)"),
                "the live seam: a Global line through WorldEventAnnouncer.Broadcast with the Discord relay");
            Assert.IsTrue(Regex.IsMatch(runner, @"WorldEventAnnouncer\.Broadcast\(\s*WorldEventAnnouncer\.Global\(\s*DriftDefenseRules\.Fill\(\s*tier\.Announcements\?\.Start\b[^;]*relayToDiscord:\s*true\s*\)"),
                "control: announcements.start goes the same way");

            var accepted = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftTierTurnIn.cs"),
                "internal static DriftTurnInDecision RunArm(DriftTierManager manager, DriftTierDef tier, WorldObject npc, DriftTurnInPlayer p)");
            Assert.AreEqual(1, Regex.Matches(accepted, @"AnnounceArmed\(").Count, "one call site");
            Assert.IsTrue(Regex.IsMatch(accepted, @"case\s+DriftTomeTake\.Taken\s*:\s*p\.Tell\(\s*tier\.TurnIn\.Texts\.Accepted\s*\)\s*;\s*AnnounceArmed\(\s*manager\s*,\s*tier\s*,\s*p\.Starter\s*\)\s*;\s*return\s+DriftTurnInDecision\.Accepted\s*;"),
                "only on the Accepted branch");
        }
    }
}
