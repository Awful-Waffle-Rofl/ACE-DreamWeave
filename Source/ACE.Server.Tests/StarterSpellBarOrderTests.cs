using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity.Enum;
using ACE.Server.Factories;

namespace ACE.Server.Tests
{
    [TestClass]
    public class StarterSpellBarOrderTests
    {
        [TestMethod]
        public void Orders_by_school_then_alphabetical()
        {
            var spells = new List<(uint SpellId, MagicSchool School, string Name)>
            {
                (1, MagicSchool.WarMagic, "Force Bolt I"),
                (2, MagicSchool.LifeMagic, "Heal Self I"),
                (3, MagicSchool.CreatureEnchantment, "Strength Other I"),
                (4, MagicSchool.ItemEnchantment, "Blade Bane I"),
                (5, MagicSchool.WarMagic, "Acid Stream I"),
                (6, MagicSchool.CreatureEnchantment, "Focus Self I"),
                (7, MagicSchool.VoidMagic, "Nether Bolt I"),
                (8, MagicSchool.LifeMagic, "armor Self I"),
                (9, MagicSchool.None, "Unknown"),
            };

            var order = PlayerFactory.OrderStarterSpellBar(spells);

            CollectionAssert.AreEqual(new List<uint> { 6, 3, 4, 8, 2, 5, 1, 7, 9 }, order);
        }

        [TestMethod]
        public void Same_name_ties_break_on_spell_id()
        {
            var spells = new List<(uint SpellId, MagicSchool School, string Name)>
            {
                (20, MagicSchool.LifeMagic, "Heal Self I"),
                (10, MagicSchool.LifeMagic, "Heal Self I"),
            };

            CollectionAssert.AreEqual(new List<uint> { 10, 20 }, PlayerFactory.OrderStarterSpellBar(spells));
        }
        [TestMethod]
        public void Places_spells_on_the_first_bar_in_order()
        {
            var character = new Character { Id = 1 };
            var rwLock = new ReaderWriterLockSlim();
            var spells = new List<(uint SpellId, MagicSchool School, string Name)>
            {
                (1, MagicSchool.WarMagic, "Force Bolt I"),
                (2, MagicSchool.LifeMagic, "Heal Self I"),
                (3, MagicSchool.CreatureEnchantment, "Strength Other I"),
                (4, MagicSchool.ItemEnchantment, "Blade Bane I"),
            };

            Assert.IsTrue(PlayerFactory.PlaceStarterSpellsOnBar(character, rwLock, spells));

            // Bar id 0 (stored as SpellBarNumber 1, the first bar).
            var bar = character.GetSpellsInBar(0, rwLock).OrderBy(s => s.SpellBarIndex).ToList();
            CollectionAssert.AreEqual(new List<uint> { 3, 4, 2, 1 }, bar.Select(s => s.SpellId).ToList());
            CollectionAssert.AreEqual(new List<uint> { 1, 2, 3, 4 }, bar.Select(s => s.SpellBarIndex).ToList());
            Assert.AreEqual(4, character.CharacterPropertiesSpellBar.Count);
        }

        [TestMethod]
        public void No_spells_adds_nothing()
        {
            var character = new Character { Id = 1 };
            Assert.IsFalse(PlayerFactory.PlaceStarterSpellsOnBar(character, new ReaderWriterLockSlim(), new List<(uint, MagicSchool, string)>()));
            Assert.AreEqual(0, character.CharacterPropertiesSpellBar.Count);
        }
    }
}
