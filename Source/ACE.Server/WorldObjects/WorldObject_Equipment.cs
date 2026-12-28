using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Common;
using ACE.Common.Extensions;
using ACE.Database.Models.World;
using ACE.Entity.Enum;
using ACE.Server.Factories;

namespace ACE.Server.WorldObjects
{
    partial class WorldObject
    {
        public List<WorldObject> GetCreateListForSlumLord(DestinationType type)
        {
            var items = new List<WorldObject>();

            foreach (var item in Biota.PropertiesCreateList.Where(x => x.DestinationType == type))
            {
                var wo = WorldObjectFactory.CreateNewWorldObject(item.WeenieClassId);

                if (item.Palette > 0)
                    wo.PaletteTemplate = item.Palette;

                if (item.Shade > 0)
                    wo.Shade = item.Shade;

                if (item.StackSize > 0)
                {
                    if (wo is Stackable)
                        wo.SetStackSize(item.StackSize);
                    else
                        wo.StackSize = item.StackSize;  // item isn't a stackable object, but we want multiples of it while not displaying multiple single items in the profile. Munge stacksize to get us there.
                }

                items.Add(wo);
            }
            return items;
        }

        public static List<WorldObject> GenerateWieldedTreasureSets(List<TreasureWielded> items)
        {
            List<WorldObject> results = null;

            WalkWieldedTreasureSets(items, () => ThreadSafeRandom.Next(0.0f, 1.0f), item =>
            {
                var wo = CreateWieldedTreasure(item);

                if (wo != null)
                {
                    if (results == null)
                        results = new List<WorldObject>();

                    results.Add(wo);
                }
            });

            return results;
        }

        /// <summary>
        /// The one reading of a wielded-treasure table's set, subset and continuation flags: calls
        /// <paramref name="onWin"/> for each row that wins, in table order, at the moment it wins.
        /// <paramref name="nextUnit"/> answers a number in [0, 1). <see cref="GenerateWieldedTreasureSets(List{TreasureWielded})"/>
        /// passes the server's random source; a caller that needs a repeatable roll (the fighting mule's outfit) passes a seeded one.
        /// </summary>
        internal static void WalkWieldedTreasureSets(List<TreasureWielded> items, Func<double> nextUnit, Action<TreasureWielded> onWin)
        {
            var curIdx = 0;
            WalkWieldedTreasureSets(items, nextUnit, onWin, ref curIdx, false);
        }

        private static void WalkWieldedTreasureSets(List<TreasureWielded> items, Func<double> nextUnit, Action<TreasureWielded> onWin, ref int curIdx, bool skip)
        {
            var rng = nextUnit();
            var probability = 0.0f;
            var rolled = false;
            var continued = false;

            for ( ; curIdx < items.Count; curIdx++)
            {
                var item = items[curIdx];

                if (item.ContinuesPreviousSet)
                {
                    if (!continued)
                    {
                        curIdx--;
                        return;
                    }
                    else
                        continued = false;
                }

                var skipNext = true;

                if (!skip)
                {
                    if (item.SetStart || probability >= 1.0f)
                    {
                        rng = nextUnit();
                        probability = 0.0f;
                        rolled = false;
                    }

                    probability += item.Probability;

                    if (rng < probability && !rolled)
                    {
                        rolled = true;
                        skipNext = false;

                        // item roll successful
                        onWin(item);
                    }
                }

                if (item.HasSubSet)
                {
                    curIdx++;
                    WalkWieldedTreasureSets(items, nextUnit, onWin, ref curIdx, skipNext);
                    continued = true;
                }
            }
        }

        /*public static List<WorldObject> GenerateWieldedTreasureSets(TreasureWieldedTable table)
        {
            var wieldedTreasure = new List<WorldObject>();

            foreach (var set in table.Sets)
                wieldedTreasure.AddRange(GenerateWieldedTreasureSet(set));

            return wieldedTreasure;
        }

        public static List<WorldObject> GenerateWieldedTreasureSet(TreasureWieldedSet set)
        {
            var wieldedTreasure = new List<WorldObject>();

            var rng = ThreadSafeRandom.Next(0.0f, 1.0f);
            var probability = 0.0f;
            var rolled = false;

            foreach (var item in set.Items)
            {
                if (item.Item.SetStart || probability >= 1.0f)
                {
                    rng = ThreadSafeRandom.Next(0.0f, 1.0f);
                    probability = 0.0f;
                    rolled = false;
                }
                probability += item.Item.Probability;

                if (rng >= probability || rolled) continue;

                rolled = true;

                // item roll successful, spawn item in creature inventory
                var wo = CreateWieldedTreasure(item.Item);
                if (wo == null) continue;

                wieldedTreasure.Add(wo);

                // traverse into possible subsets
                if (item.Subset != null)
                    wieldedTreasure.AddRange(GenerateWieldedTreasureSet(item.Subset));
            }

            return wieldedTreasure;
        }*/

        public static WorldObject CreateWieldedTreasure(TreasureWielded item)
        {
            var wo = WorldObjectFactory.CreateNewWorldObject(item.WeenieClassId);
            if (wo == null) return null;

            if (item.PaletteId > 0)
                wo.PaletteTemplate = (int)item.PaletteId;

            if (item.Shade > 0)
                wo.Shade = item.Shade;

            if (item.StackSize > 0)
            {
                var stackSize = item.StackSize;

                var hasVariance = item.StackSizeVariance > 0;
                if (hasVariance)
                {
                    var minStack = Math.Max(1, (item.StackSize * (1.0f - item.StackSizeVariance)).Round());
                    var maxStack = item.StackSize;
                    stackSize = ThreadSafeRandom.Next(minStack, maxStack);
                }
                wo.SetStackSize(stackSize);
            }
            return wo;
        }

        public virtual void OnWield(Creature creature)
        {
            EmoteManager.OnWield(creature);
        }

        public virtual void OnUnWield(Creature creature)
        {
            EmoteManager.OnUnwield(creature);
        }
    }
}
