using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Realms;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    [TestClass]
    public class NavRecallsTests
    {
        private static readonly WorldRealm Drift = new WorldRealm(1, "Weave Content 1", default);

        // realm 1's Marketplace in Aerfalle Keep (0x01F5) and a lifestone in Holtburg, realm 0
        private static Position MarketDrop() => new Position(0x01F50224, 50f, -132.6f, 0.005f, 0, 0, 0, 1, InstanceOf(1));
        private static Position Holtburg(uint instance = 0) => new Position(0xA9B40001, 84f, 7.1f, 94f, 0, 0, 0, 1, instance);

        private static NavPersonalOption Opt(NavPersonalSource source, string name, Position drop, float cast = 0f, uint wcid = 0) =>
            new NavPersonalOption(source, name, drop, cast, wcid);

        private static NavRecallFacts Facts(Position at, bool olthoi = false, bool academy = false, Position sanctuary = null, Position market = null,
            WorldRealm drift = null, bool gem = false, ushort home = 0, string gemName = null, bool pk = false, bool enabled = true,
            params NavPersonalOption[] personal)
        {
            var list = new System.Collections.Generic.List<NavPersonalOption>();
            if (gem)
                list.Add(new NavPersonalOption(NavPersonalSource.DestinationGem, gemName ?? "Stamped Mines Gem",
                    new Position(0x01C9022D, 72.9f, -30.2f, 0f, 0, 0, -0.990268f, 0.139173f, InstanceOf(home)), 0f, 1000314));
            list.AddRange(personal);
            return new NavRecallFacts(at, olthoi, academy, sanctuary, market, drift, 12.5f, pk, list, enabled);
        }

        private static string Names(NavRecallFacts f) => string.Join("|", NavRecalls.For(f).Select(o => o.Name));

        // the personal tail only: the built-in recalls (/ls /mp /tn /dn) are all named with a leading slash
        private static System.Collections.Generic.List<NavRecallOption> Mine(NavRecallFacts f) =>
            NavRecalls.For(f).Where(o => !o.Name.StartsWith("/")).ToList();

        private static string MineNames(NavRecallFacts f) => string.Join("|", Mine(f).Select(o => o.Name));

        [TestMethod]
        public void Olthoi_gets_no_recall_spell_and_no_gem()
        {
            var drop = Holtburg();
            var f = Facts(Outdoor(10000, 10000), olthoi: true, sanctuary: Holtburg(), market: MarketDrop(), drift: Drift, gem: true,
                personal: new[]
                {
                    Opt(NavPersonalSource.SpellGem, "Spell Gem", drop, 0f, 49563),
                    Opt(NavPersonalSource.RecallSpell, "Primary Portal Recall", drop, 9f),
                    Opt(NavPersonalSource.SendingSpell, "Sending Spell", drop, 3f),
                });
            var options = NavRecalls.For(f);

            Assert.AreEqual("/ls Lifestone|Sending Spell", string.Join("|", options.Select(o => o.Name)),
                "WorldObject_Use.cs:455 refuses every gem for an Olthoi, and PortalRecall spells refuse Olthoi; sending has no Olthoi check");
            Assert.AreEqual(NavStepKind.Recall, options[0].Kind);
            Assert.AreEqual(12.5f, options[0].CastSeconds, "the lifestone's cast is the injected motion-table length");
        }

        [TestMethod]
        public void In_0x0007_no_tn_dn_gem()
        {
            var hub = new Position(0x00070145, 70f, -80f, 0.005f, 0, 0, 0, 1, 0);
            var f = Facts(hub, sanctuary: Holtburg(), market: MarketDrop(), drift: Drift, gem: true);

            Assert.AreEqual("/ls Lifestone|/mp Marketplace", Names(f), "inside the hub only the lifestone and the Marketplace recall are accepted");

            var outside = Facts(Outdoor(10000, 10000), sanctuary: Holtburg(), market: MarketDrop(), drift: Drift, gem: true);
            Assert.AreEqual("/ls Lifestone|/mp Marketplace|/tn Town Network|/dn Drift Network|Stamped Mines Gem", Names(outside));
        }

        [TestMethod]
        public void Academy_gets_none()
        {
            var f = Facts(Outdoor(10000, 10000), academy: true, sanctuary: Holtburg(), market: MarketDrop(), drift: Drift, gem: true);

            Assert.AreEqual(0, NavRecalls.For(f).Count);
            Assert.AreEqual(0, NavRecalls.For(null).Count);
        }

        [TestMethod]
        public void PkTimer_offers_nothing()
        {
            // the lifestone, /mp, /tn, /dn and the gem are all refused while the PK timer runs
            var f = Facts(Outdoor(10000, 10000), sanctuary: Holtburg(), market: MarketDrop(), drift: Drift, gem: true, pk: true);
            Assert.AreEqual(0, NavRecalls.For(f).Count);

            var calm = Facts(Outdoor(10000, 10000), sanctuary: Holtburg(), market: MarketDrop(), drift: Drift, gem: true, pk: false);
            Assert.AreEqual(5, NavRecalls.For(calm).Count, "the same player without the timer is offered all five");
        }

        [TestMethod]
        public void PkTimer_still_plans_walks_and_placed_portals()
        {
            var start = Outdoor(10000, 10000);
            var portalAt = Outdoor(10100, 10000);
            var landing = Outdoor(13000, 10000);
            var target = Outdoor(13030, 10000);
            var graph = Graph(Edge(portalAt, landing, "Long Jump"));

            var recalls = NavRecalls.For(Facts(start, sanctuary: Holtburg(), gem: true, pk: true)).ToArray();
            var plan = NavPlanner.Plan(graph, new NavPlayerSnapshot(start, 0, 50, 0, recalls), target, 0, "Target", NavCostModel.Default);

            Assert.AreEqual("Portal,Walk", string.Join(",", plan.Steps.Select(x => x.Kind)));
        }

        [TestMethod]
        public void No_sanctuary_no_lifestone()
        {
            var f = Facts(Outdoor(10000, 10000), sanctuary: null, market: MarketDrop(), drift: Drift);

            Assert.AreEqual("/mp Marketplace|/tn Town Network|/dn Drift Network", Names(f));
        }

        [TestMethod]
        public void Same_landblock_realm_hop_is_not_offered()
        {
            // standing in realm 0's Aerfalle Keep (0x01F5): the Marketplace is realm 1's copy of the same landblock
            var keep = new Position(0x01F50229, 50f, -180f, 0.005f, 0, 0, 0, 1, 0);
            var f = Facts(keep, sanctuary: Holtburg(), market: MarketDrop(), drift: Drift);

            Assert.AreEqual("/ls Lifestone|/tn Town Network|/dn Drift Network", Names(f), "/mp would be a same-landblock cross-realm hop");

            // a lifestone bound in realm 1's Keep is likewise refused from realm 0's Keep
            var boundInMarket = Facts(keep, sanctuary: MarketDrop());
            Assert.IsFalse(NavRecalls.For(boundInMarket).Any(o => o.Name == "/ls Lifestone"));
        }

        [TestMethod]
        public void Mines_gem_only_when_held()
        {
            var without = Facts(Outdoor(10000, 10000), home: 0);
            Assert.IsFalse(NavRecalls.For(without).Any(o => o.Kind == NavStepKind.Gem));

            var held = Facts(Outdoor(10000, 10000), gem: true, home: 0, gemName: "Stamped Mines Gem");
            var gem = NavRecalls.For(held).Single(o => o.Kind == NavStepKind.Gem);

            Assert.AreEqual("Stamped Mines Gem", gem.Name);
            Assert.AreEqual(1000314u, gem.GemWcid);
            Assert.AreEqual(0f, gem.CastSeconds);
            Assert.AreEqual(0x01C9022Du, gem.Drop.Cell);
            Assert.AreEqual(72.9f, gem.Drop.PositionX, 1e-4f);
            Assert.AreEqual(-30.2f, gem.Drop.PositionY, 1e-4f);
            Assert.AreEqual(0f, gem.Drop.PositionZ, 1e-4f);
            Assert.AreEqual((ushort)0, gem.DropRealm);
        }

        [TestMethod]
        public void Mines_gem_lands_in_the_home_realm()
        {
            var f = Facts(Outdoor(10000, 10000, InstanceOf(1)), gem: true, home: 1);
            var gem = NavRecalls.For(f).Single(o => o.Kind == NavStepKind.Gem);

            Assert.AreEqual((ushort)1, gem.DropRealm, "a portal with no PortalRealm lands in the player's HomeRealm (Portal.cs:454)");
            Assert.AreEqual((ushort)1, gem.Drop.RealmID);
        }

        [TestMethod]
        public void Gem_not_offered_from_another_realm_copy_of_its_own_landblock()
        {
            // in realm 1's copy of the Mines (0x01C9) with home realm 0: the gem would be a same-landblock cross-realm hop
            var f = Facts(new Position(0x01C9022D, 70f, -30f, 0f, 0, 0, 0, 1, InstanceOf(1)), gem: true, home: 0);

            Assert.IsFalse(NavRecalls.For(f).Any(o => o.Kind == NavStepKind.Gem));
        }

        [TestMethod]
        public void Tn_realm0_dn_realm1_mp_realm1()
        {
            var options = NavRecalls.For(Facts(Outdoor(10000, 10000), sanctuary: Holtburg(), market: MarketDrop(), drift: Drift));

            var tn = options.Single(o => o.Name == "/tn Town Network");
            var dn = options.Single(o => o.Name == "/dn Drift Network");
            var mp = options.Single(o => o.Name == "/mp Marketplace");
            var ls = options.Single(o => o.Name == "/ls Lifestone");

            Assert.AreEqual((ushort)0, tn.DropRealm);
            Assert.AreEqual((ushort)1, dn.DropRealm);
            Assert.AreEqual((ushort)1, mp.DropRealm);
            Assert.AreEqual((ushort)0, ls.DropRealm);

            Assert.AreEqual(0x00070145u, tn.Drop.Cell);
            Assert.AreEqual(-80f, tn.Drop.PositionY, "the /tn drop is (70,-80)");
            Assert.AreEqual(0x00070145u, dn.Drop.Cell);
            Assert.AreEqual(-85f, dn.Drop.PositionY, "the /dn drop is (70,-85)");
            Assert.AreEqual(0x01F50224u, mp.Drop.Cell);

            foreach (var o in new[] { tn, dn, mp })
                Assert.AreEqual(14f, o.CastSeconds);
        }

        [TestMethod]
        public void No_drift_realm_registered_means_no_dn()
        {
            Assert.IsFalse(NavRecalls.For(Facts(Outdoor(10000, 10000), drift: null)).Any(o => o.Name == "/dn Drift Network"));
        }

        [TestMethod]
        public void Option_names_are_the_label_text_after_Recall()
        {
            var far = Holtburg();
            var every = NavRecalls.For(Facts(Outdoor(10000, 10000), sanctuary: Holtburg(), market: MarketDrop(), drift: Drift, gem: true, personal: new[]
            {
                Opt(NavPersonalSource.RecallSpell, "Primary Portal Recall", far, 9f),
                Opt(NavPersonalSource.SendingSpell, "Sending Spell", far, 3f),
                Opt(NavPersonalSource.SpellGem, "Spell Gem", far, 0f, 49563),
            }));
            Assert.AreEqual(8, every.Count);
            foreach (var o in every)
            {
                var label = NavStepText.Label(o.Kind, NavStepFlags.None, o.Name);
                var expected = o.Kind == NavStepKind.Recall ? "Recall: " + o.Name : "Use " + o.Name;
                Assert.AreEqual(expected, label);
            }
        }

        [TestMethod]
        public void Lifestone_recall_spell_lands_on_the_linked_lifestone()
        {
            var f = Facts(Outdoor(10000, 10000), personal: Opt(NavPersonalSource.RecallSpell, "Lifestone Recall",
                new Position(0xA9B40001, 10f, 10f, 94f, 0, 0, 0, 1, 0), 9.5f)); // x,y inside outdoor cell 1, so the ctor keeps the cell
            var o = Mine(f).Single();

            Assert.AreEqual(NavStepKind.Recall, o.Kind);
            Assert.AreEqual(0xA9B40001u, o.Drop.Cell);
            Assert.AreEqual((ushort)0, o.DropRealm);
            Assert.AreEqual(9.5f, o.CastSeconds);
            Assert.AreEqual("Recall: Lifestone Recall", NavStepText.Label(o.Kind, NavStepFlags.None, o.Name));
        }

        [TestMethod]
        public void Recall_spell_refused_on_a_same_landblock_realm_hop()
        {
            var keep = new Position(0x01F50229, 50f, -180f, 0.005f, 0, 0, 0, 1, 0);
            var spell = Opt(NavPersonalSource.RecallSpell, "Primary Portal Recall", MarketDrop(), 9f);

            Assert.AreEqual(0, Mine(Facts(keep, personal: spell)).Count);
            Assert.AreEqual(1, Mine(Facts(Outdoor(10000, 10000), personal: spell)).Count);
        }

        [TestMethod]
        public void Realm_hop_refused_for_every_spell_and_spell_gem_source()
        {
            var keep = new Position(0x01F50229, 50f, -180f, 0.005f, 0, 0, 0, 1, 0);
            var sources = new[] { NavPersonalSource.RecallSpell, NavPersonalSource.SendingSpell, NavPersonalSource.SpellGem };

            foreach (var source in sources)
            {
                var o = Opt(source, "X", MarketDrop(), 3f, source == NavPersonalSource.SpellGem ? 49563u : 0u);
                Assert.AreEqual(0, Mine(Facts(keep, personal: o)).Count, source + " into the other realm's copy of the same landblock");
                Assert.AreEqual(1, Mine(Facts(Outdoor(10000, 10000), personal: o)).Count, source + " from elsewhere");
            }
        }

        [TestMethod]
        public void Personal_drop_realm_is_the_drop_position_realm()
        {
            var sending = Opt(NavPersonalSource.SendingSpell, "Facility Hub Recall", Indoor(0x8A02, 58.64f, -89.92f, 6.005f), 3f);
            var gem = Opt(NavPersonalSource.SpellGem, "Gem", Outdoor(20000, 20000, InstanceOf(1)), 0f, 49563);
            var options = NavRecalls.For(Facts(Outdoor(10000, 10000), personal: new[] { sending, gem }));

            Assert.AreEqual((ushort)0, options.Single(o => o.Name == "Facility Hub Recall").DropRealm);
            Assert.AreEqual((ushort)1, options.Single(o => o.Name == "Gem").DropRealm);
        }

        [TestMethod]
        public void Spell_gem_offered_inside_the_hub_destination_gem_not()
        {
            var hub = new Position(0x00070145, 70f, -80f, 0.005f, 0, 0, 0, 1, 0);
            var f = Facts(hub, gem: true, personal: Opt(NavPersonalSource.SpellGem, "Spell Gem", Holtburg(), 0f, 49563));

            Assert.AreEqual("Spell Gem", Names(f));
        }

        [TestMethod]
        public void Gems_cost_zero_whatever_the_input()
        {
            var f = Facts(Outdoor(10000, 10000), personal: Opt(NavPersonalSource.SpellGem, "Spell Gem", Holtburg(), 5f, 49563));

            Assert.AreEqual(0f, Mine(f).Single().CastSeconds);
        }

        private static NavPersonalOption[] OneOfEachSource() => new[]
        {
            Opt(NavPersonalSource.RecallSpell, "R", Holtburg(), 9f),
            Opt(NavPersonalSource.SendingSpell, "S", Holtburg(), 3f),
            Opt(NavPersonalSource.DestinationGem, "D", Holtburg(), 0f, 1000314),
            Opt(NavPersonalSource.SpellGem, "G", Holtburg(), 0f, 49563),
        };

        [TestMethod]
        public void PkTimer_and_academy_suppress_personal_options()
        {
            Assert.AreEqual(4, Mine(Facts(Outdoor(10000, 10000), personal: OneOfEachSource())).Count, "control: all four offered");
            Assert.AreEqual(0, NavRecalls.For(Facts(Outdoor(10000, 10000), pk: true, personal: OneOfEachSource())).Count);
            Assert.AreEqual(0, NavRecalls.For(Facts(Outdoor(10000, 10000), academy: true, personal: OneOfEachSource())).Count);
        }

        [TestMethod]
        public void Switch_off_keeps_only_destination_gems()
        {
            var f = Facts(Outdoor(10000, 10000), sanctuary: Holtburg(), market: MarketDrop(), drift: Drift, enabled: false, personal: OneOfEachSource());

            Assert.AreEqual("/ls Lifestone|/mp Marketplace|/tn Town Network|/dn Drift Network|D", Names(f));
        }

        [TestMethod]
        public void Personal_options_keep_order_and_stop_at_32()
        {
            var many = Enumerable.Range(0, 40).Select(i => Opt(NavPersonalSource.SendingSpell, "S" + i.ToString("D2"), Holtburg(), 3f)).ToArray();
            var f = Facts(Outdoor(10000, 10000), personal: many);

            Assert.AreEqual(string.Join("|", Enumerable.Range(0, 32).Select(i => "S" + i.ToString("D2"))), MineNames(f));
        }

        [TestMethod]
        public void Null_entries_and_null_drops_are_skipped()
        {
            var f = Facts(Outdoor(10000, 10000), personal: new[] { null, Opt(NavPersonalSource.SendingSpell, "NoDrop", null, 3f), Opt(NavPersonalSource.SendingSpell, "Ok", Holtburg(), 3f) });

            Assert.AreEqual("Ok", MineNames(f));
        }

        [TestMethod]
        public void SpellCastSeconds_adds_the_delay_to_recall_spells_only()
        {
            Assert.AreEqual(5f, NavRecalls.SpellCastSeconds(NavPersonalSource.RecallSpell, 3f));
            Assert.AreEqual(3f, NavRecalls.SpellCastSeconds(NavPersonalSource.SendingSpell, 3f));
            Assert.AreEqual(0f, NavRecalls.SpellCastSeconds(NavPersonalSource.SpellGem, 3f));
            Assert.AreEqual(16f, NavRecalls.SpellCastSeconds(NavPersonalSource.RecallSpell, float.NaN));
            Assert.AreEqual(14f, NavRecalls.SpellCastSeconds(NavPersonalSource.SendingSpell, 0f));
        }

        [TestMethod]
        public void GemUseGatePasses_level_and_arcane()
        {
            Assert.IsFalse(NavRecalls.GemUseGatePasses(10, 10, false, 9, 50));
            Assert.IsFalse(NavRecalls.GemUseGatePasses(10, 10, false, 10, 9));
            Assert.IsTrue(NavRecalls.GemUseGatePasses(10, 10, false, 10, 10));
            Assert.IsTrue(NavRecalls.GemUseGatePasses(null, null, false, 1, 0));
            Assert.IsFalse(NavRecalls.GemUseGatePasses(null, null, true, 275, 999));
        }
    }
}
