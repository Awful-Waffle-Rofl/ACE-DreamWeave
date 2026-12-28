using System.Collections.Generic;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    /// <summary>
    /// A retail tinker Hammer (Steel, Iron, Granite, Brass, Mahogany, Green Garnet, Velvet - wcids
    /// 1008850-1008856): a multi-charge salvage tool that
    /// stands in for its material's BAG on the shared retail tinker recipe path (Discord suggestion
    /// 1577171169910595624).
    ///
    /// THE HAMMER IS THE BAG, WITH TWO DIFFERENCES. RecipeManager looks the recipe up under the bag's wcid
    /// (<see cref="RecipeSourceWcid"/>), so the recipe, the success roll (the Hammer's own workmanship and material),
    /// the mutation, the ten-tinker cap and the tinker log are all the bag's. Only these two things change:
    /// <list type="number">
    /// <item>the retail "The material is not complete!" Source requirement, Structure (92) &gt;= 100, is replaced by
    /// <see cref="SalvageTool.HasUsableCharge"/> - the Hammer's Structure is its CHARGE count, not a fraction of a
    /// bag (see <see cref="ReplacesRequirement"/>);</item>
    /// <item>paying spends one charge through <see cref="SalvageTool.TryConsume"/> instead of destroying the item
    /// (RecipeManager.CreateDestroyItems). A failed tinker still spends a charge and still destroys the target,
    /// exactly as it spends a bag.</item>
    /// </list>
    ///
    /// WHICH HAMMERS: any salvage tool whose material has a <see cref="SalvageForge.MaterialTable"/> row with
    /// <see cref="SalvageForge.MaterialInfo.RetailRecipe"/> set. Adding a material later is one MaterialTable row plus
    /// one weenie. The six fork-system Hammers (Tiger Eye, Obsidian, Tourmaline, Amethyst, Serpentine, Green Jade) do
    /// NOT have the flag: their own intercepts in RecipeManager.UseObjectOnTarget claim them before the recipe path.
    ///
    /// For every other object - every ordinary bag, every other tinker source in the game - every method here answers
    /// exactly what the code did before the Hammer existed: own wcid, no requirement replaced.
    /// </summary>
    public static class RetailTinkerHammer
    {
        /// <summary>TRUE for a salvage tool whose material's MaterialTable row runs the retail recipe.</summary>
        public static bool IsStandIn(WorldObject wo)
        {
            if (wo == null || !SalvageTool.IsSalvageTool(wo))
                return false;

            if (wo.ItemType != ItemType.TinkeringMaterial || wo.MaterialType == null)
                return false;

            return SalvageForge.MaterialTable.TryGetValue(wo.MaterialType.Value, out var info) && info.RetailRecipe;
        }

        /// <summary>
        /// The wcid the recipe path keys on: the material's retail bag wcid for a stand-in, the object's own wcid for
        /// everything else. 0 for null.
        /// </summary>
        public static uint RecipeSourceWcid(WorldObject wo)
        {
            if (wo == null)
                return 0;

            if (IsStandIn(wo) && SalvageMaterialNames.TryGetBagWcid(wo.MaterialType.Value, out var bagWcid))
                return bagWcid;

            return wo.WeenieClassId;
        }

        /// <summary>
        /// TRUE when the requirement on <paramref name="stat"/> is judged by this class instead of the recipe row:
        /// ONLY a Source requirement on Structure (92), and ONLY for a stand-in. <paramref name="passes"/> is then
        /// <see cref="SalvageTool.HasUsableCharge"/>. FALSE for everything else, which the caller evaluates exactly as
        /// before.
        /// </summary>
        public static bool ReplacesRequirement(WorldObject obj, RequirementType reqType, int stat, out bool passes)
        {
            passes = false;

            if (reqType != RequirementType.Source || stat != (int)PropertyInt.Structure || !IsStandIn(obj))
                return false;

            passes = SalvageTool.HasUsableCharge(obj);
            return true;
        }

        /// <summary>
        /// The workmanship a forged stand-in carries: the item-count-weighted mean of the bags spent on it, the same
        /// ItemWorkmanship / NumItemsInMaterial pair a bag keeps, summed over the bags and rounded like a full bag
        /// (<see cref="Player.RoundBagWorkmanship"/>). Bags with no workmanship are skipped. FALSE when none of the
        /// bags had one, in which case the Hammer keeps its authored value.
        /// </summary>
        public static bool ForgedWorkmanship(IEnumerable<WorldObject> bags, out int itemWorkmanship, out int numItems)
        {
            var sum = 0;
            var count = 0;

            foreach (var bag in bags)
            {
                if (bag?.ItemWorkmanship == null)
                    continue;

                sum += bag.ItemWorkmanship.Value;
                count += bag.GetProperty(PropertyInt.NumItemsInMaterial) ?? 1;
            }

            if (count <= 0)
            {
                itemWorkmanship = 0;
                numItems = 0;
                return false;
            }

            numItems = count;
            itemWorkmanship = Player.RoundBagWorkmanship(sum, count);
            return true;
        }

        /// <summary>
        /// Stamps <see cref="ForgedWorkmanship"/> onto a freshly created Hammer before it is placed. The rounded mean
        /// is clamped to [1, 10], so the Workmanship getter's Structure-based legacy rewrite never fires on it.
        /// </summary>
        public static bool StampForgedWorkmanship(WorldObject hammer, IEnumerable<WorldObject> bags)
        {
            if (hammer == null || !ForgedWorkmanship(bags, out var itemWorkmanship, out var numItems))
                return false;

            hammer.SetProperty(PropertyInt.NumItemsInMaterial, numItems);
            hammer.ItemWorkmanship = itemWorkmanship;
            return true;
        }
    }
}
