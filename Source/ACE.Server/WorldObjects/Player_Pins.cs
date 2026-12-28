using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

using ACE.Common;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pins;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// World Pins (Docs/WebClient/pins-v1.md): the five-slot pin pool on a player, persisted in PropertyString
    /// PinSlot1..PinSlot5 (9039-9043), plus the per-session web feed. The pool is a <see cref="PinBook"/>; nothing here
    /// changes its rules. The feed is null unless this session sent PinSubscribe (0x44570009), which the retail client never
    /// does. Pin state is shown only through the web feed and chat; a retail client sees chat lines and nothing else.
    /// </summary>
    partial class Player
    {
        /// <summary>A player-set pin clears itself when the player gets this close (metres). PinBook does not apply it.</summary>
        public const float DefaultPlayerPinRadius = 10f;

        public const string PinsDisabledMessage = "Pins are turned off.";
        public const string PinNotInViewMessage = "That target is not in view.";
        public const string PinOffMapMessage = "Those coordinates are off the map.";

        /// <summary>The map is -101.95 to 102.05 on each axis; the server refuses anything beyond 101.9.</summary>
        private const float PinMapLimit = 101.9f;

        private static readonly PropertyString[] PinSlotProperties =
        {
            PropertyString.PinSlot1, PropertyString.PinSlot2, PropertyString.PinSlot3, PropertyString.PinSlot4, PropertyString.PinSlot5,
        };

        // Created on first use rather than by a field initializer, so the quest-erase hook is safe on a Player built without
        // its constructor (the quest-status hook tests do that).
        private object pinSyncRoot;

        private object pinSync => Volatile.Read(ref pinSyncRoot) ?? (Interlocked.CompareExchange(ref pinSyncRoot, new object(), null) ?? pinSyncRoot);

        private PinBook pins;
        private PinFeed pinFeed;

        private double nextPinCheckTime;
        private ushort pinViewerRealm = ushort.MaxValue;

        private string[] pinLabelScratch;

        private Func<IReadOnlyList<PinWireEntry>> pinSnapshotDelegate;
        private Func<PinRecord, float?> pinDistanceDelegate;

        /// <summary>
        /// The pin pool, loaded from the PinSlotN properties on first use. NOT thread-safe on its own: read or change it only
        /// on this player's action queue or tick (the web handlers hand off through EnqueueAction), or through the lock-taking
        /// methods in this file.
        /// </summary>
        public PinBook Pins
        {
            get
            {
                var book = Volatile.Read(ref pins);

                if (book != null)
                    return book;

                lock (pinSync)
                {
                    return pins ??= new PinBook(
                        slot => GetProperty(PinSlotProperties[slot - 1]),
                        (slot, value) =>
                        {
                            if (value == null)
                                RemoveProperty(PinSlotProperties[slot - 1]);
                            else
                                SetProperty(PinSlotProperties[slot - 1], value);
                        });
                }
            }
        }

        /// <summary>
        /// Handles an accepted PinSubscribe, on the player's action queue. The first one creates the feed (its first flush sends
        /// a Snapshot, or Disabled when the kill switch is off); a later one forces a resync Snapshot.
        /// </summary>
        public void SubscribePins(uint version)
        {
            var feed = Volatile.Read(ref pinFeed);

            if (feed == null)
            {
                var session = Session;

                var created = new PinFeed(
                    body => session?.Network.EnqueueSend(new GameMessagePinUpdate(body)),
                    () => PropertyManager.GetBool("world_pins_enabled").Item,
                    () => (uint)Time.GetUnixTime());

                feed = Interlocked.CompareExchange(ref pinFeed, created, null) ?? created;
            }

            feed.Subscribe();
        }

        /// <summary>
        /// Sets or replaces the pin a quest owns. <paramref name="questKey"/> is normalised like QuestManager does (the
        /// "@comment" is dropped), so the same name clears it from QuestManager.Erase. A quest pin is never auto-cleared unless
        /// the caller passes a radius. When all five slots are full the oldest player pin (else the oldest quest pin) is
        /// replaced and the player is told.
        /// </summary>
        public PinResult SetQuestPin(string questKey, Position target, string label, float autoClearRadius = 0)
        {
            if (string.IsNullOrEmpty(questKey) || target == null)
                return new PinResult(false, 0, null, null);

            var record = new PinRecord(PinSource.Quest, QuestManager.GetQuestName(questKey), target.Cell,
                target.PositionX, target.PositionY, target.PositionZ, target.RealmID, label ?? "", "",
                (long)Time.GetUnixTime(), false, autoClearRadius);

            lock (pinSync)
                return PinOps.ApplyQuestPin(Pins, pinFeed, message => SendMessage(message, ChatMessageType.Broadcast), record, lb => PinPlaceRule.IsDungeonFromDat((ushort)lb));
        }

        /// <summary>The pin in a slot as stored (null when empty), read under the pin lock.</summary>
        public PinRecord GetPin(int slot)
        {
            lock (pinSync)
                return Pins[slot];
        }

        /// <summary>
        /// Clears the pins a quest owns; returns how many. A null key clears every quest pin (QuestManager.EraseAll). Called
        /// from QuestManager on whichever thread erased the quest, so it takes the pin lock.
        /// </summary>
        public int ClearQuestPins(string questKey)
        {
            var cleared = 0;

            lock (pinSync)
            {
                var book = Pins;

                if (questKey != null)
                    cleared = book.ClearBySource(QuestManager.GetQuestName(questKey));
                else
                {
                    for (var slot = 1; slot <= PinBook.SlotCount; slot++)
                    {
                        var r = book[slot];

                        if (r != null && r.Source == PinSource.Quest)
                            cleared += book.ClearBySource(r.SourceKey);
                    }
                }
            }

            if (cleared > 0)
                pinFeed?.MarkDirty();

            return cleared;
        }

        /// <summary>
        /// The one entry point for a player-driven pin change: the web PinRequest handler and the /pin command both come here,
        /// on the player's action queue. Every message the outcome carries (a refusal, a bad slot) is sent to the player as chat
        /// here, so a caller must not send <see cref="PinResult.Message"/> again.
        /// </summary>
        public PinResult RequestPin(PinRequestBody body)
        {
            if (!PropertyManager.GetBool("world_pins_enabled").Item)
                return Refuse(PinsDisabledMessage);

            PinResult result;

            switch (body.Op)
            {
                case PinOp.SetHere:
                    if (Location == null)
                        return Refuse(PinNotInViewMessage);
                    result = SetPlayerPin(Location, body.Slot, body.Label);
                    break;

                case PinOp.SetTarget:
                {
                    var wo = FindPinTarget(body.TargetGuid);

                    if (wo?.Location == null)
                        return Refuse(PinNotInViewMessage);

                    result = SetPlayerPin(wo.Location, body.Slot, string.IsNullOrEmpty(body.Label) ? wo.Name : body.Label);
                    break;
                }

                case PinOp.SetMap:
                {
                    if (Location == null)
                        return Refuse(PinNotInViewMessage);

                    if (!TryMapPosition(body.NorthSouth, body.EastWest, Location.Instance, out var at))
                        return Refuse(PinOffMapMessage);

                    result = SetPlayerPin(at, body.Slot, body.Label);
                    break;
                }

                case PinOp.Clear:
                    lock (pinSync)
                        result = Pins.Clear(body.Slot);
                    break;

                case PinOp.Hide:
                    lock (pinSync)
                        result = Pins.SetHidden(body.Slot, true);
                    break;

                case PinOp.Unhide:
                    lock (pinSync)
                        result = Pins.SetHidden(body.Slot, false);
                    break;

                case PinOp.Rename:
                    lock (pinSync)
                        result = Pins.Rename(body.Slot, body.Label);
                    break;

                case PinOp.ClearAllPlayer:
                {
                    int n;

                    lock (pinSync)
                        n = Pins.ClearAllPlayer();

                    result = n > 0 ? new PinResult(true, 0, null, null) { Count = n } : new PinResult(false, 0, NoOwnPinsMessage, null);
                    break;
                }

                default:
                    return new PinResult(false, 0, null, null);
            }

            if (result.Ok)
                pinFeed?.MarkDirty();

            if (result.Message != null)
                SendMessage(result.Message, ChatMessageType.Broadcast);

            return result;
        }

        public const string NoPinsMessage = "You have no pins.";
        public const string NoOwnPinsMessage = "You have no pins of your own to clear.";

        /// <summary>
        /// The /pin list output, one chat line per occupied slot (PinText.Describe), or "You have no pins.". On the player's
        /// action queue, like RequestPin; refuses with the kill-switch text while pins are off.
        /// </summary>
        public void ListPins()
        {
            if (!PropertyManager.GetBool("world_pins_enabled").Item)
            {
                Refuse(PinsDisabledMessage);
                return;
            }

            var lines = new List<string>();

            lock (pinSync)
            {
                var book = Pins;

                for (var slot = 1; slot <= PinBook.SlotCount; slot++)
                {
                    var r = book[slot];

                    if (r != null)
                        lines.Add(PinText.Describe(slot, r, Location));
                }
            }

            if (lines.Count == 0)
                lines.Add(NoPinsMessage);

            foreach (var line in lines)
                SendMessage(line, ChatMessageType.Broadcast);
        }

        private PinResult Refuse(string message)
        {
            SendMessage(message, ChatMessageType.Broadcast);
            return new PinResult(false, 0, message, null);
        }

        private PinResult SetPlayerPin(Position at, int slot, string label)
        {
            var record = new PinRecord(PinSource.Player, "", at.Cell, at.PositionX, at.PositionY, at.PositionZ, at.RealmID,
                label ?? "", "", (long)Time.GetUnixTime(), false, DefaultPlayerPinRadius);

            lock (pinSync)
                return PinOps.ApplyPlayerPin(Pins, slot, record, lb => PinPlaceRule.IsDungeonFromDat((ushort)lb));
        }

        /// <summary>
        /// The object a SetTarget names, only if this session currently knows it (the physics known-objects table, the same
        /// set TrackObject sent a CreateObject for), minus the objects the client was never shown.
        /// </summary>
        private WorldObject FindPinTarget(uint guid)
        {
            if (guid == 0)
                return null;

            var wo = PhysicsObj?.ObjMaint?.GetKnownObject(guid)?.WeenieObj?.WorldObject;

            return PinTargetVisible(wo != null, wo?.Visibility ?? false, Adminvision) ? wo : null;
        }

        /// <summary>
        /// Whether a known object may be pinned: it exists, and it is not a Visibility object the client was never shown
        /// (unless the player has Adminvision on).
        /// </summary>
        internal static bool PinTargetVisible(bool exists, bool visibilityObject, bool adminvision)
            => exists && (!visibilityObject || adminvision);

        /// <summary>
        /// A SetMap coordinate pair as a Position, by the same conversion /telepoi-style commands use
        /// (CommandParameterHelpers.TryParsePosition): new Position(new Vector2(ew, ns)) then AdjustMapCoords. False for a
        /// non-finite value or one past 101.9 either way. <paramref name="instance"/> is the player's own instance: the
        /// terrain Z is read from that copy of the landblock and the pin's realm is that instance's realm.
        /// </summary>
        private static bool TryMapPosition(float northSouth, float eastWest, uint instance, out Position at)
        {
            at = null;

            try
            {
                var position = BuildMapPosition(northSouth, eastWest, instance);

                if (position == null)
                    return false;

                PlaceOnTerrain(position, instance, LandblockManager.IsLoaded, p => p.AdjustMapCoords(), DatTerrainZ);
                at = position;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// The unadjusted Position for a map coordinate pair in the given instance (Z is still 0, AdjustMapCoords sets it), or
        /// null when the pair is off the map. new Position(Vector2) never sets Instance, so it is set here, before anything
        /// reads terrain.
        /// </summary>
        internal static Position BuildMapPosition(float northSouth, float eastWest, uint instance)
        {
            if (!MapCoordsInRange(northSouth, eastWest))
                return null;

            return new Position(new Vector2(eastWest, northSouth)) { Instance = instance };
        }

        /// <summary>
        /// Sets a map-coordinate Position's Z. AdjustMapCoords goes through LScape, which would LOAD (and run the population of)
        /// whatever landblock a player names, so it is used only when that landblock is already loaded in this instance;
        /// otherwise Z comes from the client dat alone (WorldEventDatLandscape, which touches no landblock), or 0 when the dat
        /// has no height there. A pin only needs a Z near the ground for its beam and arrival distance.
        /// </summary>
        internal static void PlaceOnTerrain(Position position, uint instance, Func<LandblockId, uint, bool> isLoaded, Action<Position> adjust, Func<double, double, float?> datTerrainZ)
        {
            if (isLoaded(new LandblockId(position.LandblockId.Raw | 0xFFFF), instance))
            {
                adjust(position);
                return;
            }

            var global = position.ToGlobal();

            position.PositionZ = datTerrainZ(global.X, global.Y) ?? 0f;
        }

        internal static float? DatTerrainZ(double globalX, double globalY)
        {
            try
            {
                return new ACE.Server.WorldEvents.WorldEventDatLandscape().TerrainZ(globalX, globalY);
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static bool MapCoordsInRange(float northSouth, float eastWest)
            => float.IsFinite(northSouth) && float.IsFinite(eastWest) && Math.Abs(northSouth) <= PinMapLimit && Math.Abs(eastWest) <= PinMapLimit;

        internal static string PinDisplayName(PinRecord r, int slot) => ACE.Server.QuestTracker.Portals.Nav.NavTargets.PinName(r, slot);

        /// <summary>
        /// Metres from the player to a pin, or null when they are not comparable: another realm, or either one indoors in a
        /// different landblock. Same maths as Position.DistanceTo, without building a Position.
        /// </summary>
        internal static float? PinDistance(PinRecord pin, uint playerCell, float playerX, float playerY, float playerZ, ushort playerRealm)
        {
            if (pin.RealmId != playerRealm)
                return null;

            var indoor = (pin.CellId & 0xFFFF) >= 0x100 || (playerCell & 0xFFFF) >= 0x100;

            if (indoor && (pin.CellId >> 16) != (playerCell >> 16))
                return null;

            var dx = ((int)(playerCell >> 24) - (int)(pin.CellId >> 24)) * 192 + playerX - pin.X;
            var dy = ((int)((playerCell >> 16) & 0xFF) - (int)((pin.CellId >> 16) & 0xFF)) * 192 + playerY - pin.Y;
            var dz = playerZ - pin.Z;

            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>
        /// Player_Tick, this player's own thread, every tick: flush the web feed (a field read for a session that never
        /// subscribed), then at most once a second clear player pins the player has walked up to.
        /// </summary>
        private void PinTick(double currentUnixTime)
        {
            var feed = Volatile.Read(ref pinFeed);

            if (feed != null)
            {
                var realm = Location?.RealmID ?? ushort.MaxValue;

                if (realm != pinViewerRealm)
                {
                    pinViewerRealm = realm;
                    feed.MarkDirty();
                }

                feed.Flush(pinSnapshotDelegate ??= PinSnapshot);
            }

            if (nextPinCheckTime > currentUnixTime)
                return;

            nextPinCheckTime = currentUnixTime + 1.0;

            PinArrivalCheck();
        }

        private IReadOnlyList<PinWireEntry> PinSnapshot()
        {
            lock (pinSync)
                return Pins.ToWire(Location?.RealmID ?? 0);
        }

        private void PinArrivalCheck()
        {
            var loc = Location;

            if (loc == null || !FirstEnterWorldDone || Teleporting || IsLoggingOut)
                return;

            if (!PropertyManager.GetBool("world_pins_enabled").Item)
                return;

            IReadOnlyList<int> cleared;

            lock (pinSync)
            {
                var book = Pins;
                var any = false;
                var labels = pinLabelScratch ??= new string[PinBook.SlotCount + 1];

                for (var slot = 1; slot <= PinBook.SlotCount; slot++)
                {
                    var r = book[slot];
                    labels[slot] = null;

                    if (r != null && r.Source == PinSource.Player && r.AutoClearRadius > 0)
                    {
                        labels[slot] = PinDisplayName(r, slot);
                        any = true;
                    }
                }

                if (!any)
                    return;

                cleared = book.ClearArrived(pinDistanceDelegate ??= PlayerPinDistance);
            }

            if (cleared.Count == 0)
                return;

            pinFeed?.MarkDirty();

            foreach (var slot in cleared)
                SendMessage($"Pin '{pinLabelScratch[slot]}' reached.", ChatMessageType.Broadcast);
        }

        private float? PlayerPinDistance(PinRecord pin)
        {
            var loc = Location;

            return loc == null ? null : PinDistance(pin, loc.Cell, loc.PositionX, loc.PositionY, loc.PositionZ, loc.RealmID);
        }
    }
}
