using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// /forge (Command/Handlers/ForgeCommands.cs): the pure parse table, the slash matcher GameActionTalk rewrites on,
    /// the dispatch over a fake target, and the usage line. Reads no PropertyManager key.
    /// </summary>
    [TestClass]
    public class ForgeCommandParseTests
    {
        private static ForgeCommandResult Parse(params string[] parameters) => ForgeCommands.Parse(parameters);

        [DataTestMethod]
        [DataRow(new[] { "tiger", "eye" }, MaterialType.TigerEye, 1)]            // a bare material forges EXACTLY ONE
        [DataRow(new[] { "amethyst" }, MaterialType.Amethyst, 1)]
        [DataRow(new[] { "tiger", "eye", "5" }, MaterialType.TigerEye, 5)]
        [DataRow(new[] { "green", "jade", "12" }, MaterialType.GreenJade, 12)]
        [DataRow(new[] { "TigerEye", "1" }, MaterialType.TigerEye, 1)]
        [DataRow(new[] { "Serpentine", "+3" }, MaterialType.Serpentine, 3)]
        [DataRow(new[] { "tiger eye 3" }, MaterialType.TigerEye, 3)]             // one raw parameter with spaces
        [DataRow(new[] { "  obsidian ", " 2 " }, MaterialType.Obsidian, 2)]
        [DataRow(new[] { "tourmaline", "2147483647" }, MaterialType.Tourmaline, int.MaxValue)]
        public void Parse_MaterialAndCount(string[] parameters, MaterialType material, int count)
        {
            var result = Parse(parameters);

            Assert.AreEqual(ForgeCommandKind.Forge, result.Kind);
            Assert.AreEqual(material, result.Material);
            Assert.AreEqual(count, result.Count);
        }

        [DataTestMethod]
        [DataRow(new[] { "tiger", "eye", "all" }, MaterialType.TigerEye)]
        [DataRow(new[] { "Green", "Jade", "ALL" }, MaterialType.GreenJade)]
        [DataRow(new[] { "tiger_eye", "All" }, MaterialType.TigerEye)]
        public void Parse_All_IsNullCount(string[] parameters, MaterialType material)
        {
            var result = Parse(parameters);

            Assert.AreEqual(ForgeCommandKind.Forge, result.Kind);
            Assert.AreEqual(material, result.Material);
            Assert.IsNull(result.Count);
        }

        [DataTestMethod]
        [DataRow(new string[0])]
        [DataRow(new[] { "" })]
        [DataRow(new[] { "all" })]                          // a count with no material
        [DataRow(new[] { "5" })]
        [DataRow(new[] { "tiger", "eye", "0" })]            // zero is not "tiger eye" with the digits dropped
        [DataRow(new[] { "tiger", "eye", "-3" })]
        [DataRow(new[] { "tiger", "eye", "99999999999" })]  // too large is not "tiger eye" either
        [DataRow(new[] { "tiger", "eye", "x" })]
        [DataRow(new[] { "foo" })]
        [DataRow(new[] { "cloth" })]                        // a category header, not a material
        [DataRow(new[] { "3", "tiger", "eye" })]            // a count in front is not "tiger eye" x1
        [DataRow(new[] { "tiger", "3", "eye" })]
        [DataRow(new[] { "tiger3eye", "all" })]
        public void Parse_Usage(string[] parameters)
        {
            Assert.AreEqual(ForgeCommandKind.Usage, Parse(parameters).Kind);
        }

        [TestMethod]
        public void Parse_Null_IsUsage()
        {
            Assert.AreEqual(ForgeCommandKind.Usage, ForgeCommands.Parse(null).Kind);
        }

        [DataTestMethod]
        [DataRow(new[] { "white", "sapphire" }, MaterialType.WhiteSapphire)]
        [DataRow(new[] { "pine", "all" }, MaterialType.Pine)]
        [DataRow(new[] { "oak", "4" }, MaterialType.Oak)]
        public void Parse_SalvageWithNoHammer(string[] parameters, MaterialType material)
        {
            var result = Parse(parameters);

            Assert.AreEqual(ForgeCommandKind.NoHammer, result.Kind);
            Assert.AreEqual(material, result.Material);
        }

        // ---------------- slash matcher ----------------

        [DataTestMethod]
        [DataRow("/forge", true)]
        [DataRow("/forge tiger eye all", true)]
        [DataRow("/FORGE amethyst", true)]
        [DataRow("/forge\ttiger eye", true)]
        [DataRow("/forget", false)]
        [DataRow("/forgex tiger", false)]
        [DataRow("forge tiger eye", false)]
        [DataRow("@forge tiger eye", false)]
        [DataRow("", false)]
        [DataRow(null, false)]
        public void IsForgeSlashCommand(string message, bool expected)
        {
            Assert.AreEqual(expected, ForgeCommands.IsForgeSlashCommand(message));
        }

        [TestMethod]
        public void Wiring_SlashIntercept_RunsBeforeTheAtBranch()
        {
            var talk = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/GameAction/Actions/GameActionTalk.cs"),
                "public static void Handle(ClientMessage clientMessage, Session session)");

            var intercept = talk.IndexOf("ForgeCommands.IsForgeSlashCommand(message)", StringComparison.Ordinal);
            var atBranch = talk.IndexOf("if (message.StartsWith(\"@\"))", StringComparison.Ordinal);

            Assert.IsTrue(intercept > 0, "GameActionTalk does not intercept /forge");
            Assert.IsTrue(atBranch > intercept, $"intercept={intercept} atBranch={atBranch}: the rewrite must precede the @ branch");
        }

        // ---------------- dispatch ----------------

        private sealed class FakeTarget : IForgeCommandTarget
        {
            public readonly List<string> Told = new List<string>();
            public readonly List<(MaterialType material, int? count)> Forged = new List<(MaterialType, int?)>();

            public void Tell(string text) => Told.Add(text);

            public void Forge(MaterialType material, int? count) => Forged.Add((material, count));
        }

        [TestMethod]
        public void Dispatch_Forge_ReachesThePlayerWithMaterialAndCount()
        {
            var target = new FakeTarget();

            ForgeCommands.Dispatch(Parse("tiger", "eye", "all"), target);
            ForgeCommands.Dispatch(Parse("green", "jade"), target);
            ForgeCommands.Dispatch(Parse("obsidian", "4"), target);

            CollectionAssert.AreEqual(
                new[] { (MaterialType.TigerEye, (int?)null), (MaterialType.GreenJade, (int?)1), (MaterialType.Obsidian, (int?)4) },
                target.Forged);
            Assert.AreEqual(0, target.Told.Count);
        }

        [TestMethod]
        public void Dispatch_Usage_And_NoHammer_TellOneLine_AndForgeNothing()
        {
            var target = new FakeTarget();

            ForgeCommands.Dispatch(Parse(), target);
            ForgeCommands.Dispatch(Parse("white", "sapphire"), target);

            CollectionAssert.AreEqual(new[] { ForgeCommands.UsageMessage, SalvageForgeBatch.NoHammerMessage(MaterialType.WhiteSapphire) }, target.Told);
            Assert.AreEqual(0, target.Forged.Count);
        }

        [TestMethod]
        public void UsageLine_IsTheDesignText_Under255_Ascii()
        {
            Assert.AreEqual(
                "Usage: /forge <material> [count|all] - forge Hammers from full salvage bags in your pack, 5 Trade Notes each. Materials: tiger eye, obsidian, tourmaline, amethyst, serpentine, green jade, steel, iron, granite, brass, mahogany, green garnet, velvet.",
                ForgeCommands.UsageMessage);
            Assert.IsTrue(ForgeCommands.UsageMessage.Length < 255);
            Assert.IsTrue(ForgeCommands.UsageMessage.All(c => c >= 0x20 && c < 0x7F));
        }

        /// <summary>The usage line's list of materials is exactly the forge's own, so it cannot drift from MaterialTable.</summary>
        [TestMethod]
        public void UsageLine_ListsExactlyTheForgeableMaterials()
        {
            var listed = ForgeCommands.UsageMessage.Substring(ForgeCommands.UsageMessage.IndexOf("Materials: ", StringComparison.Ordinal) + "Materials: ".Length)
                .TrimEnd('.')
                .Split(", ")
                .Select(name => SalvageMaterialNames.TryParse(name, out var m) ? m : (MaterialType?)null)
                .ToList();

            CollectionAssert.AreEquivalent(SalvageForge.MaterialTable.Keys.Select(m => (MaterialType?)m).ToList(), listed);
        }
    }
}
