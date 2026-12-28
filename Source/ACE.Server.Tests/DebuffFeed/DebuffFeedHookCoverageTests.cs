using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Managers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DebuffFeed
{
    /// <summary>
    /// Proves the per-creature debuff change counter rises on every enchantment mutation path. The counter is
    /// bumped from EnchantmentManagerWithCaching.ClearCache, so these tests pin both the runtime effect and the
    /// source-level fact that every virtual mutator reaches ClearCache.
    /// </summary>
    [TestClass]
    public class DebuffFeedHookCoverageTests
    {
        private const EnchantmentTypeFlags Harmful = EnchantmentTypeFlags.Float | EnchantmentTypeFlags.SingleStat;
        private const string ManagerPath = "Source/ACE.Server/WorldObjects/Managers/EnchantmentManagerWithCaching.cs";

        private static uint nextCasterGuid = 0x70000900;

        private static WorldObject CreateCaster()
        {
            var biota = new Biota
            {
                Id = nextCasterGuid++,
                WeenieClassId = 1,
                WeenieType = WeenieType.Generic,
            };

            return new GenericObject(biota);
        }

        private static PropertiesEnchantmentRegistry Add(Creature target, WorldObject caster, uint spellId = 1234, double duration = 30.0)
        {
            return target.EnchantmentManager.AddClassAbilityDebuff(spellId, 1, caster, (SpellCategory)0x4002, Harmful, 0, 1.2f, duration);
        }

        private static void AssertBumps(Creature c, string what, Action act)
        {
            var before = c.DebuffFeedVersion;
            act();
            Assert.IsTrue(c.DebuffFeedVersion > before, $"{what} did not bump DebuffFeedVersion ({before} -> {c.DebuffFeedVersion})");
        }

        [TestMethod]
        public void AddClassAbilityDebuff_New_And_Refresh_EachBumpVersion()
        {
            var target = TestCreatures.CreateAttacker();
            var caster = CreateCaster();

            AssertBumps(target, "new entry", () => Add(target, caster));
            AssertBumps(target, "refresh", () => Add(target, caster));
        }

        [TestMethod]
        public void Remove_Dispel_DispelList_RemoveAll_RemoveAllBad_RemoveAllExcept_InvalidateCaches_EachBumpVersion()
        {
            var target = TestCreatures.CreateAttacker();
            var caster = CreateCaster();
            var em = target.EnchantmentManager;

            var e1 = Add(target, caster, 1001);
            AssertBumps(target, "Remove", () => em.Remove(e1));

            var e2 = Add(target, caster, 1002);
            AssertBumps(target, "Dispel(entry)", () => em.Dispel(e2));

            var e3 = Add(target, caster, 1003);
            AssertBumps(target, "Dispel(list)", () => em.Dispel(new List<PropertiesEnchantmentRegistry> { e3 }));

            Add(target, caster, 1004);
            AssertBumps(target, "RemoveAllEnchantments", () => em.RemoveAllEnchantments());

            Add(target, caster, 1005);
            AssertBumps(target, "RemoveAllBadEnchantments", () => em.RemoveAllBadEnchantments());

            Add(target, caster, 1006);
            AssertBumps(target, "RemoveAllEnchantmentsExcept", () => em.RemoveAllEnchantmentsExcept(new[] { 1 }));

            AssertBumps(target, "InvalidateCaches", () => em.InvalidateCaches());
        }

        [TestMethod]
        public void HeartBeatExpiry_BumpsVersion()
        {
            var target = TestCreatures.CreateAttacker();
            var caster = CreateCaster();

            Add(target, caster, 1234, duration: 5);
            Assert.AreEqual(1, target.ReadDebuffs().Count);

            AssertBumps(target, "HeartBeat expiry", () => target.EnchantmentManager.HeartBeat(6));
            Assert.AreEqual(0, target.ReadDebuffs().Count);
        }

        [TestMethod]
        public void ReadDebuffs_ReturnsSelectedEntries()
        {
            var target = TestCreatures.CreateAttacker();
            Add(target, CreateCaster());

            var r = target.ReadDebuffs();

            Assert.AreEqual(1, r.Count);
            Assert.AreEqual(1234u, r[0].SpellId);
            Assert.AreEqual(30f, r[0].RemainingSeconds, 0.001f);
            Assert.AreEqual(target.Guid.Full, target.DebuffFeedGuid);
        }

        [TestMethod]
        public void EveryVirtualMutator_IsOverridden_AndCallsClearCache()
        {
            var prefixes = new[] { "Add", "Remove", "Dispel", "Start", "Update", "Reduce", "Invalidate" };
            var virtuals = typeof(EnchantmentManager)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.IsVirtual && !m.IsFinal && !m.IsSpecialName && prefixes.Any(p => m.Name.StartsWith(p, StringComparison.Ordinal)))
                .ToList();

            Assert.IsTrue(virtuals.Count >= 10, $"expected the mutator set to be found, got {virtuals.Count}");

            var source = ThreadDungeons.PooledLootSourceText.Read(ManagerPath);

            foreach (var m in virtuals)
            {
                var paramTypes = m.GetParameters().Select(p => p.ParameterType).ToArray();
                var over = typeof(EnchantmentManagerWithCaching).GetMethod(m.Name,
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, paramTypes, null);

                Assert.IsNotNull(over, $"{m.Name}({string.Join(", ", paramTypes.Select(t => t.Name))}) is not overridden on EnchantmentManagerWithCaching");

                // every override of this name in the file must reach ClearCache
                var sigs = Regex.Matches(source, @"public override [\w<>\[\]]+ " + m.Name + @"\([^)]*\)");
                Assert.IsTrue(sigs.Count > 0, $"no override text for {m.Name}");

                // the full parameter list is part of the signature text, so overloads resolve to their own body
                Assert.AreEqual(sigs.Select(x => x.Value).Distinct().Count(), sigs.Count, $"duplicate override signature for {m.Name}");

                foreach (Match s in sigs)
                {
                    var body = ThreadDungeons.PooledLootSourceText.MethodBody(source, s.Value);
                    StringAssert.Contains(body, "ClearCache();", $"{m.Name} override does not call ClearCache();");
                }
            }
        }

        [TestMethod]
        public void NetherBloomApplyBloom_MarksDebuffFeedDirtyAfterRewritingDuration()
        {
            // ApplyBloom is private and needs a Player and a Spell, which cannot be built here, so this is a source
            // scan: Add has already bumped the version, and the Duration/StartTime rewrite that follows needs a second bump.
            var source = ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/ClassAbilities/Abilities/NetherBloomAbility.cs");
            var body = ThreadDungeons.PooledLootSourceText.MethodBody(source, "private static bool ApplyBloom(");

            var rewrite = body.IndexOf("entry.Duration = duration;", StringComparison.Ordinal);
            var bump = body.IndexOf("target.MarkDebuffFeedDirty();", StringComparison.Ordinal);

            Assert.IsTrue(rewrite >= 0, "Duration rewrite not found");
            Assert.IsTrue(bump > rewrite, "MarkDebuffFeedDirty must follow the Duration rewrite");
        }

        [TestMethod]
        public void GrantBuff_MarksDebuffFeedDirtyAfterRewritingDuration()
        {
            // GrantBuff needs live WorldObjects and a Spell, so this is a source scan: Add has already bumped the
            // version, and the Duration/StartTime rewrite that follows needs a second bump.
            var source = ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/LivePinnacleWorld.cs");
            var body = ThreadDungeons.PooledLootSourceText.MethodBody(source, "internal static ACE.Entity.Models.PropertiesEnchantmentRegistry GrantBuff(");

            var rewrite = body.IndexOf("entry.Duration = seconds;", StringComparison.Ordinal);
            var bump = body.IndexOf("(owner as Creature)?.MarkDebuffFeedDirty();", StringComparison.Ordinal);

            Assert.IsTrue(rewrite >= 0, "Duration rewrite not found");
            Assert.IsTrue(bump > rewrite, "MarkDebuffFeedDirty must follow the Duration rewrite");
        }

        [TestMethod]
        public void ClearCache_MarksTheCreatureDirty()
        {
            var source = ThreadDungeons.PooledLootSourceText.Read(ManagerPath);
            var body = ThreadDungeons.PooledLootSourceText.MethodBody(source, "private void ClearCache()");

            StringAssert.Contains(body, "(WorldObject as Creature)?.MarkDebuffFeedDirty();");
        }

        [TestMethod]
        public void NoLiveCode_WritesTheRegistryOutsideTheManager()
        {
            var root = RepoRoot();
            var serverDir = Path.Combine(root, "Source", "ACE.Server");
            var writer = new Regex(@"PropertiesEnchantmentRegistry\.(AddEnchantment|AddEnchantmentAtFreeLayer|AddOrRefreshBySpell|TryRemoveEnchantment|RemoveAllEnchantments|Add\(|Remove\()");
            var allowed = new[]
            {
                "WorldObjects/Managers/EnchantmentManager",
                "Pvp/Templates/PvpTemplateOverlay.cs",
                "CombatSimulator/SummonDuelBuilder.cs",
                "BalanceTrials/TrialPromote.cs",
            };

            var offenders = new List<string>();

            foreach (var file in Directory.EnumerateFiles(serverDir, "*.cs", SearchOption.AllDirectories))
            {
                var rel = file.Substring(serverDir.Length + 1).Replace('\\', '/');

                if (rel.StartsWith("obj/") || rel.StartsWith("bin/"))
                    continue;

                if (!writer.IsMatch(File.ReadAllText(file)))
                    continue;

                if (allowed.Any(a => rel.StartsWith(a, StringComparison.Ordinal)))
                    continue;

                offenders.Add(rel);
            }

            Assert.AreEqual(0, offenders.Count, "unhooked registry writers: " + string.Join(", ", offenders));

            var template = File.ReadAllText(Path.Combine(serverDir, "WorldObjects", "Player_PvpTemplate.cs"));
            Assert.IsTrue(Regex.Matches(template, Regex.Escape("EnchantmentManager.InvalidateCaches();")).Count >= 3);
        }

        private static string RepoRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Source", "property-registry.tsv")))
                    return dir.FullName;
            }

            Assert.Fail("repo root not found");
            return null;
        }
    }
}
