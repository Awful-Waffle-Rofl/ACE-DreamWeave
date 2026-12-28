using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Models;
using ACE.Server.Avatars;
using ACE.Server.Entity;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Avatars
{
    /// <summary>
    /// Guards that Tailoring and the Allegiance Avatar look path copy the same ObjDesc row kinds. The Avatar capture
    /// (AvatarLookCapture.CapturePiece) and applier (AvatarLookApplier.Overlay) mirror Tailoring.CopyObjDescRows by hand, so a
    /// row kind added to one and not the other silently renders a tailored item wrong on an Avatar fighter (the anim-part gap
    /// of 2026-11-28 was exactly that). Part 1 compares the two paths' results; part 2 counts the row collections each side
    /// covers, mechanically, so a NEW kind fails here even before anyone writes a behavioural test for it.
    /// </summary>
    [TestClass]
    public class AvatarLookTailoringParityTests
    {
        private const string UpdateBoth =
            "Tailoring.CopyObjDescRows (Source/ACE.Server/Entity/Tailoring.cs) and the Avatar look path "
            + "(AvatarLookCapture.CapturePiece in AvatarLookCapture.cs, AvatarLookApplier.Overlay in AvatarLookApplier.cs, "
            + "AvatarLookRowKind in AvatarLook.cs) must copy the same row kinds - update both";

        [ClassInitialize]
        public static void InitTables(TestContext _) => TestGameTables.EnsureInitialized();

        private static readonly MethodInfo OverlayMethod =
            typeof(AvatarLookApplier).GetMethod("Overlay", BindingFlags.NonPublic | BindingFlags.Static);

        private static void Populate(WorldObject wo, byte part, uint a, uint b)
        {
            wo.Biota.PropertiesTextureMap = new List<PropertiesTextureMap>
            {
                new PropertiesTextureMap { PartIndex = part, OldTexture = a, NewTexture = b },
                new PropertiesTextureMap { PartIndex = (byte)(part + 1), OldTexture = a + 1, NewTexture = b + 1 },
            };
            wo.Biota.PropertiesPalette = new List<PropertiesPalette>
            {
                new PropertiesPalette { SubPaletteId = a + 2, Offset = (ushort)(part + 8), Length = (ushort)(part + 16) },
            };
            wo.Biota.PropertiesAnimPart = new List<PropertiesAnimPart>
            {
                new PropertiesAnimPart { Index = part, AnimationId = a + 3 },
                new PropertiesAnimPart { Index = (byte)(part + 2), AnimationId = b + 3 },
            };
        }

        private static (string, uint, uint, uint)[] Textures(WorldObject w) =>
            w.Biota.PropertiesTextureMap.Select(r => ("tex", (uint)r.PartIndex, r.OldTexture, r.NewTexture)).OrderBy(t => t).ToArray();

        private static (string, uint, uint, uint)[] Palettes(WorldObject w) =>
            w.Biota.PropertiesPalette.Select(r => ("pal", r.SubPaletteId, (uint)r.Offset, (uint)r.Length)).OrderBy(t => t).ToArray();

        private static (string, uint, uint, uint)[] AnimParts(WorldObject w) =>
            w.Biota.PropertiesAnimPart.Select(r => ("anim", (uint)r.Index, r.AnimationId, 0u)).OrderBy(t => t).ToArray();

        [TestMethod]
        public void TailoringAndAvatarLookPath_LeaveTheSameObjDescRows()
        {
            Assert.IsNotNull(OverlayMethod, "AvatarLookApplier.Overlay moved or was renamed; update this guard. " + UpdateBoth + ".");

            var source = TestCreatures.CreateQuestBearer("parity source");
            var targetA = TestCreatures.CreateQuestBearer("tailoring target");
            var targetB = TestCreatures.CreateQuestBearer("avatar target");

            Populate(source, 3, 0x05000100, 0x05000200);
            // both targets start with rows of every kind that differ from the source's, so replacement (not merge) is exercised
            Populate(targetA, 9, 0x05009900, 0x05009A00);
            Populate(targetB, 9, 0x05009900, 0x05009A00);

            Tailoring.CopyObjDescRows(source, targetA);

            var piece = AvatarLookCapture.CapturePiece(source);
            OverlayMethod.Invoke(null, new object[] { targetB, piece });

            CollectionAssert.AreEqual(Textures(targetA), Textures(targetB), "texture-map rows differ. " + UpdateBoth + ".");
            CollectionAssert.AreEqual(Palettes(targetA), Palettes(targetB), "palette rows differ. " + UpdateBoth + ".");
            CollectionAssert.AreEqual(AnimParts(targetA), AnimParts(targetB), "anim-part rows differ. " + UpdateBoth + ".");

            // sanity: the path really replaced the targets' own rows with the source's
            Assert.AreEqual(2, Textures(targetA).Length);
            Assert.AreEqual(0x05000100u, Textures(targetA).Min(t => t.Item3));
            Assert.AreEqual(2, AnimParts(targetA).Length);
        }

        /// <summary>Every generic IList / ICollection property on Biota: the candidate row collections.</summary>
        private static List<PropertyInfo> RowCollectionProperties() =>
            typeof(Biota).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.PropertyType.IsGenericType
                    && (p.PropertyType.GetGenericTypeDefinition() == typeof(IList<>) || p.PropertyType.GetGenericTypeDefinition() == typeof(ICollection<>)))
                .ToList();

        [TestMethod]
        public void RowCollectionsCopiedByTailoring_AreExactlyTheKindsTheAvatarLookCovers()
        {
            var props = RowCollectionProperties();
            Assert.IsTrue(props.Count >= 3, "the census found too few Biota row collections to be meaningful");

            var source = TestCreatures.CreateQuestBearer("census source");
            var target = TestCreatures.CreateQuestBearer("census target");

            foreach (var p in props)
            {
                var elementType = p.PropertyType.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType));
                list.Add(Activator.CreateInstance(elementType));
                p.SetValue(source.Biota, list);
                p.SetValue(target.Biota, null);
            }

            Tailoring.CopyObjDescRows(source, target);

            var changed = props
                .Where(p => p.GetValue(target.Biota) is IEnumerable e && e.Cast<object>().Any())
                .Select(p => p.Name)
                .OrderBy(n => n)
                .ToArray();

            // Map by name: a kind is the Biota collection "Properties" + its name, except Texture, whose collection is TextureMap.
            var covered = Enum.GetNames(typeof(AvatarLookRowKind))
                .Select(n => n == "Texture" ? "PropertiesTextureMap" : "Properties" + n)
                .OrderBy(n => n).ToArray();

            Assert.IsTrue(changed.Length >= 3, "the census saw CopyObjDescRows change fewer than 3 collections; it is not measuring what it claims");
            CollectionAssert.AreEqual(covered, changed,
                $"CopyObjDescRows changes [{string.Join(", ", changed)}] but AvatarLookRowKind covers [{string.Join(", ", covered)}]. " + UpdateBoth + ".");
        }
    }
}
