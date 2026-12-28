using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader;
using ACE.Entity.Enum;
using ACE.Server.Avatars.Gauntlet;

using DbSpell = ACE.Database.Models.World.Spell;
using Spell = ACE.Server.Entity.Spell;

namespace ACE.Server.Tests.Avatars.Gauntlet
{
    /// <summary>
    /// The heal transfers the Avatar fighter accepts (owner ruling 2026-12-03), on REAL spell data: the MetaSpellType and the
    /// Beneficial / Resistable flags from client_portal.dat, and the world database's transfer row fields copied from the local
    /// ace_world spell table, since ACE.Server.Tests has no database:
    ///   SELECT id, name, transfer_Bitfield, source, destination FROM spell WHERE id IN (...)
    /// run against ace_world on 2026-12-03 (ace_ro). RequiresDatFiles: Inconclusive without ACE_DAT_PATH, skipped in CI; the
    /// dat-free pins on the same rule are AvatarFighterHealsTests.
    /// </summary>
    [TestClass]
    public class AvatarFighterHealTransferDatTests
    {
        // id, name, transfer_Bitfield, source, destination (PropertyAttribute2nd: 2 Health, 4 Stamina, 6 Mana)
        private static readonly (uint Id, string Name, uint Flags, int Source, int Destination)[] HealTransfers =
        {
            (1225, "Infuse Health Other I", 9, 2, 2), (1230, "Infuse Health Other VI", 9, 2, 2), (4650, "Incantation of Infuse Health Other", 9, 2, 2),
            (1658, "Stamina to Health Other I", 10, 4, 2), (2342, "Stamina to Health Other VII", 10, 4, 2),
            (1284, "Mana to Health Other I", 10, 6, 2), (2338, "Mana to Health Other VII", 10, 6, 2),
        };

        private static readonly (uint Id, string Name, uint Flags, int Source, int Destination)[] NotHealTransfers =
        {
            (1237, "Drain Health Other I", 6, 2, 2), (1242, "Drain Health Other VI", 6, 2, 2),
            (9, "Infuse Mana Other I", 9, 6, 6),
            (1664, "Stamina to Health Self I", 5, 4, 2), (1676, "Stamina to Mana Self I", 5, 4, 6),
        };

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void InfuseAndXToHealthOther_AreHealTransfers_FromTheirRealData()
        {
            RequirePortalDat();

            foreach (var (id, name, flags, source, destination) in HealTransfers)
            {
                var spell = Load(id, name, flags, source, destination);

                Assert.AreEqual(SpellType.Transfer, spell.MetaSpellType, $"{name}: a Transfer in the dat");
                Assert.IsTrue(GauntletAvatarFighter.IsHealTransfer(spell), $"{name}: a heal transfer");
                Assert.IsTrue(GauntletAvatarFighter.IsSupportSpell(spell), $"{name}: a support spell on the fighter");

                // Infuse is beneficial in the dat; the X to Health Other family is not (it spends the target's own vital)
                Assert.AreEqual(name.Contains("Infuse"), spell.IsBeneficial, $"{name}: the dat's Beneficial flag");
            }
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void HealTransfers_AreNotResistableInTheDat_SoTheFighterNeedsNoResistGate()
        {
            RequirePortalDat();

            // TryResistSpell returns before any roll for a spell without the Resistable flag, so the fighter's Magic Defense
            // never turns one of these heals away and the resist path needs no fighter rule.
            foreach (var (id, name, flags, source, destination) in HealTransfers)
                Assert.IsFalse(Load(id, name, flags, source, destination).IsResistable, $"{name}: not resistable in the dat");

            Assert.IsTrue(Load(1237, "Drain Health Other I", 6, 2, 2).IsResistable, "control: a Drain is resistable");
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void DrainsInfuseManaAndSelfTransfers_AreNotHealTransfers_FromTheirRealData()
        {
            RequirePortalDat();

            foreach (var (id, name, flags, source, destination) in NotHealTransfers)
            {
                var spell = Load(id, name, flags, source, destination);

                Assert.AreEqual(SpellType.Transfer, spell.MetaSpellType, $"{name}: a Transfer in the dat (control)");
                Assert.IsFalse(GauntletAvatarFighter.IsHealTransfer(spell), $"{name}: not a heal transfer");
            }

            // a Drain stays a harmful non-support spell on the fighter
            var drain = Load(1237, "Drain Health Other I", 6, 2, 2);
            Assert.IsTrue(drain.IsHarmful);
            Assert.IsFalse(GauntletAvatarFighter.IsSupportSpell(drain));
        }

        private static Spell Load(uint id, string name, uint flags, int source, int destination)
        {
            var spell = new Spell(id, false);
            Assert.IsNotNull(spell._spellBase, $"{id} is in the portal dat");
            Assert.AreEqual(name, spell._spellBase.Name, $"control: spell {id} is {name}");
            spell._spell = new DbSpell { Id = id, TransferBitfield = flags, Source = source, Destination = destination };
            return spell;
        }

        // ===================== the portal dat (the EchoWispSpellDataDatTests pattern) =====================

        private static readonly object initLock = new object();
        private static bool initialized;
        private static string skipReason;

        private static void RequirePortalDat()
        {
            lock (initLock)
            {
                if (!initialized)
                {
                    initialized = true;
                    skipReason = Initialize();
                }
            }

            if (skipReason != null)
                Assert.Inconclusive(skipReason);
        }

        private static string Initialize()
        {
            if (DatManager.PortalDat != null)
                return null;

            var candidates = new List<string>();
            var fromEnv = Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);

            candidates.Add(@"C:\ACE\Dats\");
            candidates.Add(@"C:\Turbine\Asheron's Call\");

            var datDir = candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_portal.dat")));

            if (datDir == null)
                return $"Skipped: client_portal.dat not found in any of [{string.Join(", ", candidates)}]. Set ACE_DAT_PATH.";

            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }
            catch (Exception ex)
            {
                return $"Skipped: DatManager.Initialize({datDir}) failed: {ex.Message}";
            }

            return DatManager.PortalDat == null ? $"Skipped: DatManager.Initialize({datDir}) did not produce a PortalDat." : null;
        }
    }
}
