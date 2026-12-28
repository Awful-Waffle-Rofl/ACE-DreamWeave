using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.AutoTest
{
    /// <summary>What <c>regen item</c> did: a failure code, or how many items the owning generator spawned (and where the first one stands) and how many were already there.</summary>
    internal readonly record struct AutoTestRegenOutcome(string Error, int Spawned, int Present, Position At = null)
    {
        public static AutoTestRegenOutcome Fail(string error) => new AutoTestRegenOutcome(error, 0, 0);
    }

    /// <summary>
    /// Production sources of the item locator behind <c>/test locate|goto|navto|regen item</c>: the live scan of the loaded landblocks, the static
    /// world-database answer (cached, loaded on a worker), and the generator respawn. Every one is replaceable through <see cref="AutoTestSeams"/>.
    /// </summary>
    internal static class AutoTestItemSource
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>The process-wide cache of static answers: a cold wcid loads on a worker and answers PEND until it is in.</summary>
        public static readonly AutoTestLoadCache<uint, IReadOnlyList<AutoTestItemCandidate>> Cache =
            new AutoTestLoadCache<uint, IReadOnlyList<AutoTestItemCandidate>>(Load, Array.Empty<AutoTestItemCandidate>(), wcid => $"the static placements of item wcid {wcid}");

        public static bool TryGetStatic(uint wcid, out IReadOnlyList<AutoTestItemCandidate> candidates) => Cache.TryGet(wcid, out candidates);

        /// <summary>The database rows of one item wcid, classified (<see cref="AutoTestItemLocator.Classify"/>). Runs on a worker, never on a player's queue.</summary>
        public static IReadOnlyList<AutoTestItemCandidate> Load(uint wcid)
        {
            var db = DatabaseManager.World;

            var instances = db.GetInstancePlacementsByWcid(wcid);
            var links = db.GetLinkParentsOfWcidInstances(wcid);
            var generatorParents = db.GetWeenieIdsWithGeneratorProfiles(links.Select(l => l.ParentWcid).Distinct().ToList());
            // A treasure profile rolls loot from a death table: its wcid column is not an item, so it never answers for one.
            var profiles = db.GetGeneratorProfilesCreating(wcid).Where(p => (p.WhereCreate & (uint)RegenLocationType.Treasure) == 0).ToList();

            var placements = new Dictionary<uint, IReadOnlyList<WorldDatabase.InstancePlacement>>();

            foreach (var generatorWcid in profiles.Select(p => p.ObjectId).Distinct())
                placements[generatorWcid] = db.GetInstancePlacementsByWcid(generatorWcid);

            return AutoTestItemLocator.Classify(new AutoTestItemRows
            {
                Instances = instances,
                Links = links,
                GeneratorParents = generatorParents,
                Profiles = profiles.Select(p => new AutoTestProfileRow(p.ObjectId, p.ObjCellId ?? 0, p.OriginX ?? 0f, p.OriginY ?? 0f, p.OriginZ ?? 0f, p.WhereCreate)).ToList(),
                GeneratorPlacements = placements,
            });
        }

        /// <summary>
        /// The items of this wcid standing in a loaded landblock now: on the ground (not in a container or worn), not destroyed. Read from the player's
        /// thread the way the other /test scans are (<c>GetAllWorldObjectsForDiagnostics</c> copies the list; a landblock that changes under the copy is skipped).
        /// </summary>
        public static IReadOnlyList<AutoTestItemCandidate> Live(uint wcid)
        {
            var found = new List<AutoTestItemCandidate>();

            foreach (var landblock in LandblockManager.GetLoadedLandblocks())
            {
                List<WorldObject> objects;

                try
                {
                    objects = landblock.GetAllWorldObjectsForDiagnostics();
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is IndexOutOfRangeException)
                {
                    // The landblock's own tick changed its dictionary under the copy (see GetAllWorldObjectsForDiagnostics): skip it this pass.
                    log.Debug($"[AutoTest] item scan skipped landblock {landblock.Id.Landblock:X4}: {ex.GetType().Name}");
                    continue;
                }

                foreach (var wo in objects)
                {
                    if (wo.WeenieClassId != wcid || wo.IsDestroyed || wo.Location == null || wo.ContainerId != null || wo.WielderId != null || wo is Player)
                        continue;

                    var at = wo.Location;
                    var generator = wo.GeneratorId ?? 0u;

                    found.Add(new AutoTestItemCandidate(AutoTestItemKind.Live, at.Cell, at.PositionX, at.PositionY, at.PositionZ, at.RealmID,
                        generator == 0 ? 0u : wo.Generator?.WeenieClassId ?? 0u, generator, 0, wo.Guid.Full, generator == 0 ? 0u : wo.Generator?.Location?.Cell ?? 0u));
                }
            }

            return found;
        }

        /// <summary>
        /// Makes the owning generator spawn the item now, on the landblock's own thread (where generators run): every non-placeholder profile of that
        /// generator that creates this wcid (for a link child, the profile of that child) and is not already at its maximum gets one spawn through the
        /// profile's normal path (so the object carries its GeneratorId and a pickup stamps). <paramref name="done"/> runs on the landblock's thread.
        /// </summary>
        public static void Regen(AutoTestItemCandidate candidate, uint wcid, Action<AutoTestRegenOutcome> done)
        {
            if (candidate.GenGuid == 0 || candidate.Kind == AutoTestItemKind.Plain)
            {
                done(AutoTestRegenOutcome.Fail("nogenerator"));
                return;
            }

            // The generator's landblock, not the item's: a profile can name an absolute cell in another landblock.
            var position = candidate.GeneratorPosition();
            var landblock = LandblockManager.GetLoadedLandblock(position.LandblockId, position.Instance);

            if (landblock == null)
            {
                done(AutoTestRegenOutcome.Fail("notloaded"));
                return;
            }

            landblock.EnqueueAction(new ActionEventDelegate(() =>
            {
                try
                {
                    done(RegenOn(landblock, candidate, wcid));
                }
                catch (Exception ex)
                {
                    done(AutoTestRegenOutcome.Fail("exception " + ex.GetType().Name));
                }
            }));
        }

        private static AutoTestRegenOutcome RegenOn(Landblock landblock, AutoTestItemCandidate candidate, uint wcid)
        {
            var generator = landblock.GetObject(new ObjectGuid(candidate.GenGuid));

            if (generator?.GeneratorProfiles == null)
                return AutoTestRegenOutcome.Fail("nogenerator");

            var all = generator.GeneratorProfiles;
            var facts = all.Select(p => new AutoTestProfileFacts(p.Id, p.WeenieClassId, p.IsPlaceholder, p.IsMaxed, p.RegenLocationType.HasFlag(RegenLocationType.Treasure))).ToList();

            // The generator's own cap (the one its heartbeat obeys: GenStopSelectProfileConditions) counts too, so regen never overspawns past MaxCreate.
            var room = generator.MaxCreate - generator.CurrentCreate;
            var pick = AutoTestRegenPlan.Select(facts, candidate.Kind, wcid, candidate.ProfileId, room);

            if (pick.Eligible == 0)
                return AutoTestRegenOutcome.Fail("noprofile");

            var present = pick.Present;
            var spawned = new List<uint>();

            foreach (var index in pick.Spawn)
            {
                var profile = all[index];
                var before = new HashSet<uint>(profile.Spawned.Keys);

                profile.Enqueue(1);
                profile.ProcessQueue();

                spawned.AddRange(profile.Spawned.Keys.Where(k => !before.Contains(k)));
            }

            Position at = null;

            if (spawned.Count > 0)
                at = landblock.GetObject(new ObjectGuid(spawned[0]))?.Location;

            return new AutoTestRegenOutcome(spawned.Count == 0 && present == 0 ? "spawnfailed" : null, spawned.Count, present, at);
        }
    }
}
