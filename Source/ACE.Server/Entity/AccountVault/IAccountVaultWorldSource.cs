using System;

using log4net;

using ACE.Common;
using ACE.Common.Extensions;
using ACE.Database;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// What happened when the store asked for one vault container's biota.
    ///
    /// The distinction between <see cref="Absent"/> and <see cref="Failed"/> is the whole reason this
    /// type exists, and collapsing the two back into "null" reintroduces the defect it was added for.
    /// A container biota that is GONE is a dangling index row: the store may drop that one row and
    /// carry on, because a container whose biota does not exist provably holds nothing, and DESIGN 7.2's
    /// orphan purge deletes children whose parent container is missing anyway. A container biota that
    /// could not be READ says nothing about whether it exists, so the store must refuse the whole
    /// account rather than quietly shrink its vault set.
    ///
    /// Treating the two the same in either direction is a real failure. Read as Absent, a transient
    /// shard outage deletes live index rows and hides the player's items. Read as Failed, one missing
    /// biota bricks every OTHER vault on the account permanently, with no admin command and no
    /// self-heal.
    /// </summary>
    public enum VaultContainerLoad
    {
        /// <summary>The biota was read and rehydrated into a Container.</summary>
        Loaded,

        /// <summary>The read succeeded and there is no such biota. The index row is dangling.</summary>
        Absent,

        /// <summary>The read could not be performed, or produced something that is not a Container.</summary>
        Failed,
    }

    /// <summary>
    /// The store's second seam: everything it needs from the world-object layer.
    ///
    /// Split from <see cref="IAccountVaultBackend"/> because the two fail for different reasons and
    /// are faked differently. The backend is four database tables; this one is object construction,
    /// biota persistence and the collapse test, none of which a unit test can reach without a world
    /// database and a running SerializedShardDatabase.
    ///
    /// Nothing here may mention a vendor type. That boundary is what keeps
    /// <see cref="AccountVaultStore"/> testable at all, and Task 7's PersonalVendor depends on it
    /// holding.
    /// </summary>
    public interface IAccountVaultWorldSource
    {
        /// <summary>A brand new object of this wcid with a fresh guid, or null if the wcid is unknown.</summary>
        WorldObject CreateNewWorldObject(uint weenieClassId);

        /// <summary>
        /// A fresh dynamic guid that names no object: the display alias a mule panel row lists a stored
        /// item under (<see cref="AccountVaultStore.GetOrCreateDisplayAlias"/>). On this seam because it
        /// takes a dynamic guid from GuidManager, which a unit test has no initialized allocator for.
        /// Never recycled - see GetOrCreateDisplayAlias for why.
        /// </summary>
        uint NewDisplayAliasGuid();

        /// <summary>
        /// Rehydrates one vault container from the shard.
        ///
        /// The return value, NOT the out parameter, is the answer: see <see cref="VaultContainerLoad"/>
        /// for why a missing biota and an unreadable one must never be reported the same way.
        ///
        /// The returned container's inventory load is ASYNC: it reports InventoryLoaded false until it
        /// finishes, which is exactly what risk R4 is about.
        /// </summary>
        VaultContainerLoad LoadContainer(uint containerGuid, out Container container);

        /// <summary>
        /// <see cref="VaultCollapse.IsPristine(WorldObject)"/>. Total by construction: anything it
        /// cannot answer is false, and false keeps the item's biota.
        ///
        /// MUST be called from outside any BiotaDatabaseLock region - see IsPristine's own doc
        /// comment. The store honours that by calling it before it touches any container.
        /// </summary>
        bool IsPristine(WorldObject item);

        /// <summary>
        /// <see cref="VaultCollapse.TryDescribeClass(WorldObject, out VaultItemClassOverrides)"/>.
        /// Total by construction in exactly the same way <see cref="IsPristine"/> is: anything it
        /// cannot answer is false, and false keeps the item's biota.
        ///
        /// It is on this seam for the same reason IsPristine is - it reaches the world database for a
        /// reference weenie, so a unit test cannot call it - and the production implementation is a
        /// bare delegation. That is what keeps "one predicate" true: this is a seam, never a second
        /// copy of the rule.
        ///
        /// MUST be called from outside any BiotaDatabaseLock region, and from outside the store's own
        /// stateLock, because it takes the item's own read lock and that lock is NoRecursion.
        /// </summary>
        bool TryDescribeClass(WorldObject item, out VaultItemClassOverrides overrides);

        /// <summary>
        /// <see cref="VaultItemClass.Materialize"/>. Returns null when the wcid cannot be
        /// instantiated, which callers must read as "do not destroy anything", never as "hand the
        /// player nothing".
        ///
        /// On this seam for the same reason as the predicate above: it builds a real object through
        /// the factory and takes a dynamic guid. A bare delegation in production - there is still
        /// exactly ONE materializer.
        /// </summary>
        WorldObject MaterializeClass(uint wcid, VaultItemClassOverrides overrides, int? pooledValue);

        /// <summary>
        /// The weenie template of a wcid, for a cheap read that needs no object, or null when this source cannot say.
        /// The instance is SHARED and cached: callers must never write into it.
        /// </summary>
        ACE.Entity.Models.Weenie GetTemplate(uint weenieClassId) => null;

        /// <summary>
        /// Enqueues a biota save. "Persisted" means the callback fired with true, not that this
        /// returned (DESIGN R5) - the save is a fire-and-forget enqueue onto SerializedShardDatabase's
        /// worker thread, so the call returns long before anything reaches MySQL.
        ///
        /// The callback overload exists for the one caller that cannot proceed on a maybe: registering
        /// an account_vault index row for a container whose biota has not landed leaves the store
        /// permanently unloadable if the process dies in between. Everything else may fire and forget,
        /// because a lost save there costs at worst a re-save.
        ///
        /// <paramref name="callback"/> arrives on the database worker thread, NOT on the caller's.
        /// </summary>
        void SaveBiota(WorldObject worldObject, Action<bool> callback = null);

        /// <summary>Destroys an object and removes its biota. Only ever called on a collapsed deposit.</summary>
        void DestroyItem(WorldObject item);

        /// <summary>
        /// Destroys an object and reports whether its biota's REMOVAL reached the shard. The Salvage Roller
        /// deletes a consumed Hammer's batch row only from <paramref name="landed"/>, so the row never goes
        /// before the biota does. The default reports success at once, which is right for a source whose
        /// destroy is synchronous; the production source overrides it with the real shard callback.
        /// </summary>
        void DestroyItem(WorldObject item, Action<bool> landed)
        {
            DestroyItem(item);
            landed?.Invoke(true);
        }

        /// <summary>
        /// Resolves a character name to its guid, canonical name and owning account. False when no
        /// such character is known.
        /// </summary>
        bool TryResolveCharacter(string characterName, out uint characterGuid, out string canonicalName, out uint accountId);

        /// <summary>
        /// The account a character belongs to, or 0 when it is not known (no such character, a deleted
        /// one, or an account that could not be read). Sharing grants are account-wide, so this runs on
        /// every authorization of a non-owner: it MUST answer from memory and never read the database.
        /// </summary>
        uint ResolveCharacterAccountId(uint characterGuid);

        /// <summary>
        /// Whether the character is still on the in-memory roster. A character pending deletion is; a
        /// deleted one is not. No database read.
        /// </summary>
        bool CharacterExists(uint characterGuid);
    }

    /// <summary>
    /// Production world source. Every member is a one-liner over an existing ACE entry point; the
    /// interface exists for the tests, not to add behavior.
    /// </summary>
    public class ShardAccountVaultWorldSource : IAccountVaultWorldSource
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public WorldObject CreateNewWorldObject(uint weenieClassId)
        {
            try
            {
                return WorldObjectFactory.CreateNewWorldObject(weenieClassId);
            }
            catch (Exception ex)
            {
                log.Error($"[VAULT] CreateNewWorldObject({weenieClassId}) failed: {ex.GetFullMessage()}");
                return null;
            }
        }

        public uint NewDisplayAliasGuid() => GuidManager.NewDynamicGuid().Full;

        /// <summary>
        /// Reads the container biota through DatabaseManager.Shard.BaseDatabase and hands it to
        /// WorldObjectFactory, which is the same shape AllegianceManager uses to rehydrate an
        /// allegiance object (Managers/AllegianceManager.cs:62).
        ///
        /// "Base" here means "not through the serialized queue", NOT "uncached". At runtime BaseDatabase
        /// is a ShardDatabaseWithCaching (DatabaseManager.Initialize builds one and wraps it), and
        /// GetBiota(uint) is its caching overload: with ShardNonPlayerBiotaCacheTime above zero every
        /// container biota a load reads is added to the non-player biota cache, with a tracked context,
        /// for that retention time. A load therefore caches this account's own container biotas and
        /// nothing else; the container contents come from GetInventoryInParallel, which is a NoTracking
        /// read that does not touch the cache. The Container constructor then fires
        /// the async inventory load by itself (Container.cs:89-96), so the contents come back for
        /// free and InventoryLoaded is the signal that they have arrived.
        ///
        /// Absent and Failed are separated at exactly the place the two are still distinguishable.
        /// ShardDatabase.GetBiota resolves the row with FirstOrDefault (ShardDatabase.cs:238-241), so a
        /// null return means the row is NOT THERE, while a database that cannot be read throws and is
        /// caught below. Any later layer sees only "null" and can no longer tell them apart.
        ///
        /// The EF biota is handed to WorldObjectFactory.CreateWorldObject unconverted on purpose: that
        /// overload takes ACE.Database.Models.Shard.Biota and converts internally. Converting here
        /// first would be the classic two-Biota-types mistake this codebase keeps making.
        /// </summary>
        public VaultContainerLoad LoadContainer(uint containerGuid, out Container container)
        {
            container = null;

            try
            {
                var biota = DatabaseManager.Shard.BaseDatabase.GetBiota(containerGuid);

                if (biota == null)
                {
                    log.Error($"[VAULT] vault container 0x{containerGuid:X8} has an account_vault row but no biota. Reporting it as ABSENT so the store drops that one index row instead of refusing the whole account.");
                    return VaultContainerLoad.Absent;
                }

                container = WorldObjectFactory.CreateWorldObject(biota) as Container;

                if (container == null)
                {
                    // The biota exists but is not a Container. That is corruption rather than a
                    // dangling row, so it fails closed: deleting the index row here would abandon a
                    // biota that may well still hold the player's items.
                    log.Error($"[VAULT] vault container 0x{containerGuid:X8} has a biota that did not rehydrate as a Container. Refusing rather than dropping the index row.");
                    return VaultContainerLoad.Failed;
                }

                return VaultContainerLoad.Loaded;
            }
            catch (Exception ex)
            {
                log.Error($"[VAULT] LoadContainer(0x{containerGuid:X8}) failed: {ex.GetFullMessage()}");
                return VaultContainerLoad.Failed;
            }
        }

        public bool TryDescribeClass(WorldObject item, out VaultItemClassOverrides overrides)
        {
            return VaultCollapse.TryDescribeClass(item, out overrides);
        }

        public WorldObject MaterializeClass(uint wcid, VaultItemClassOverrides overrides, int? pooledValue)
        {
            return VaultItemClass.Materialize(wcid, overrides, pooledValue);
        }

        public ACE.Entity.Models.Weenie GetTemplate(uint weenieClassId)
        {
            return DatabaseManager.World.GetCachedWeenie(weenieClassId);
        }

        public bool IsPristine(WorldObject item)
        {
            return VaultCollapse.IsPristine(item);
        }

        /// <summary>
        /// With no callback this is exactly what it always was: WorldObject.SaveBiotaToDatabase, which
        /// flushes the position cache, stamps the save bookkeeping and enqueues
        /// (WorldObject_Database.cs:49-77).
        ///
        /// With a callback it must do the SAME bookkeeping and then enqueue with the caller's
        /// completion signal attached, which is why it calls SaveBiotaToDatabase(enqueueSave: false)
        /// first rather than going straight to the database manager. Skipping that half would leave
        /// ChangesDetected set and the position cache unflushed, so the very next ordinary save would
        /// write a biota this one had already written and the vault's Location (Task 5) could be lost
        /// between the two.
        /// </summary>
        public void SaveBiota(WorldObject worldObject, Action<bool> callback = null)
        {
            if (worldObject == null)
            {
                callback?.Invoke(false);
                return;
            }

            if (callback == null)
            {
                worldObject.SaveBiotaToDatabase();
                return;
            }

            worldObject.SaveBiotaToDatabase(enqueueSave: false);
            worldObject.CheckpointTimestamp = Time.GetUnixTime();

            DatabaseManager.Shard.SaveBiota(worldObject.Biota, worldObject.BiotaDatabaseLock, callback);
        }

        public void DestroyItem(WorldObject item)
        {
            item?.Destroy();
        }

        /// <summary>
        /// Destroy() removes the biota with no callback (WorldObject.RemoveBiotaFromDatabase), and only
        /// when the object was ever saved. A second RemoveBiota with the caller's callback is queued behind
        /// it on the same FIFO worker, so the callback cannot fire before the first removal ran, and
        /// ShardDatabase.RemoveBiota reports true for a row that is already gone, so the repeat is harmless.
        /// </summary>
        public void DestroyItem(WorldObject item, Action<bool> landed)
        {
            if (item == null)
            {
                landed?.Invoke(false);
                return;
            }

            var guid = item.Guid.Full;

            item.Destroy();

            if (landed == null)
                return;

            DatabaseManager.Shard.RemoveBiota(guid, landed);
        }

        public bool TryResolveCharacter(string characterName, out uint characterGuid, out string canonicalName, out uint accountId)
        {
            return AccountVaultManager.TryResolveCharacter(characterName, out characterGuid, out canonicalName, out accountId);
        }

        public uint ResolveCharacterAccountId(uint characterGuid)
        {
            return AccountVaultManager.ResolveCharacterAccountId(characterGuid);
        }

        public bool CharacterExists(uint characterGuid)
        {
            return PlayerManager.FindByGuid(characterGuid) != null;
        }
    }
}
