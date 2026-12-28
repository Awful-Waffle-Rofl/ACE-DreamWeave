using System;
using System.Threading.Tasks;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Entity.RewardClaims;
using ACE.Server.Factories;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldEvents;

namespace ACE.Server.WorldObjects
{
    partial class Player
    {
        /// <summary>
        /// EmoteType.ClaimQuestStampRewards (Deed-Counter Watari Jun): claims every quest stamp reward crate and Drift Pack this ACCOUNT has reached
        /// and not yet claimed. Synchronous inside the emote, on the NPC's emote chain. Two characters of one account can run it at the same time; the ledger primary key (claim_Key, account_Id) is what prevents a double grant. See <see cref="QuestStampRewardClaims"/>. Never throws.
        /// <paramref name="address"/> is the raw client address for the ledger's ip_Address audit column, passed in by the emote (the one place that reads it,
        /// RawClientIpReadGuardTests); it never keys anything.
        /// </summary>
        public void ClaimQuestStampRewards(string address)
        {
            if (Session == null)
                return;

            try
            {
                QuestStampRewardClaims.Execute(new QuestStampClaimHost(this, address));
            }
            catch (Exception ex)
            {
                log.Error($"[QSCLAIM] {Name} (0x{Guid.Full:X8}): ClaimQuestStampRewards threw", ex);
            }
        }

        /// <summary>
        /// Loads this account's claimed crate and pack keys into <see cref="QuestStampRewardClaimCache"/> on a pool thread (one read of at most the ladder's crate and
        /// pack keys by primary key, never on the world thread), then flags the web ladder to refresh. Called once at login. A failed read is logged and leaves the cache unloaded.
        /// </summary>
        internal void PreloadQuestStampRewardClaims()
        {
            var accountId = Account?.AccountId ?? 0;

            if (accountId == 0)
                return;

            var ladder = QuestStampMilestones.Rows;
            var name = Name;

            Task.Run(() =>
            {
                try
                {
                    if (!QuestStampRewardClaimCache.Load(accountId, RewardClaimService.Store, ladder, out var changed))
                        log.Warn($"[QSCLAIM] {name}: the login read of account {accountId}'s claimed quest stamp rewards failed; the ladder shows them unclaimed until the next claim");
                    else if (changed)
                        QuestTracker?.OnStampsChanged();
                }
                catch (Exception ex)
                {
                    log.Error($"[QSCLAIM] {name}: the login read of account {accountId}'s claimed quest stamp rewards threw", ex);
                }
            });
        }

        /// <summary>True when the account's ledger holds <paramref name="key"/> (QuestStampRewardKeys). Reads the cache only: no database, any thread.</summary>
        internal bool QuestStampRewardClaimed(string key) => QuestStampRewardClaimCache.IsClaimed(Account?.AccountId ?? 0, key);

        /// <summary>Changes exactly when this account's claimed set does. Part of <see cref="QuestStampsSignature"/>.</summary>
        internal long QuestStampRewardClaimsVersion => QuestStampRewardClaimCache.Version(Account?.AccountId ?? 0);

        private sealed class QuestStampClaimHost : IStampClaimHost
        {
            private readonly Player player;

            public QuestStampClaimHost(Player player, string address)
            {
                this.player = player;
                Address = address;
            }

            public uint AccountId => player.Session?.AccountId ?? 0;
            public uint CharacterId => player.Guid.Full;
            public string Address { get; }
            public bool IsPvpTemplated => player.IsPvpTemplated;
            public long HighWater => player.GetAccountQuestStampHighWater();

            public IClaimRoom BeginRoom() => new ItemsRoom(new ItemsToReceive(player));

            public IClaimItem CreateItem(StampGrant grant)
            {
                var item = QuestStampRewardClaims.CreateGrantObject(grant, WorldObjectFactory.CreateNewWorldObject);

                return item == null ? null : new Item(item);
            }

            public bool TryGive(IClaimItem item) => player.TryCreateInInventoryWithNetworking(((Item)item).Object);

            public bool Holds(IClaimItem item) => player.HasInventoryItem(((Item)item).Object.Guid);

            public void Destroy(IClaimItem item)
            {
                var wo = ((Item)item).Object;

                if (!wo.IsDestroyed)
                    wo.Destroy();
            }

            public void Say(string text) => player.Session?.Network.EnqueueSend(new GameMessageSystemChat(text, ChatMessageType.Broadcast));

            public void OnClaimsChanged() => player.QuestTracker?.OnStampsChanged();

            private sealed class Item : IClaimItem
            {
                public readonly WorldObject Object;

                public Item(WorldObject o) => Object = o;

                public string Name => Object.Name;
            }

            /// <summary>One <see cref="ItemsToReceive"/> for the whole claim: Add reserves, a refused Add is taken back out so it leaves no reservation behind.</summary>
            private sealed class ItemsRoom : IClaimRoom
            {
                private readonly ItemsToReceive items;

                public ItemsRoom(ItemsToReceive items) => this.items = items;

                public bool TryReserve(uint wcid)
                {
                    if (items.Add(wcid, 1))
                        return true;

                    items.Remove(wcid, 1);
                    return false;
                }
            }
        }
    }
}
