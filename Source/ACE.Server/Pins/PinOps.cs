using System;

using log4net;

using ACE.Server.WorldObjects;

namespace ACE.Server.Pins
{
    /// <summary>Pin operations that need only a book, a feed and a chat sink, so they are testable without a Player.</summary>
    public static class PinOps
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// A player-driven set into <paramref name="slot"/> (0 = lowest free). Refused, before the book is touched, when the
        /// pin's own cell is inside a dungeon: the rule reads the pin, never where the player stands. Not thread-safe: the
        /// caller holds the player's pin lock.
        /// </summary>
        public static PinResult ApplyPlayerPin(PinBook book, int slot, PinRecord record, Func<uint, bool> isDungeonLandblock)
        {
            if (!PinPlaceRule.Allowed(record.CellId, isDungeonLandblock))
                return new PinResult(false, 0, PinPlaceRule.DungeonMessage, null);

            return book.TrySetPlayerAt(slot, record);
        }

        /// <summary>
        /// Sets or replaces the pin a quest owns, tells the feed, and, when a full pool evicted a pin, tells the player. The chat
        /// line names the pins as stored (labels truncated to the wire limit), not as the caller passed them. Not thread-safe:
        /// the caller holds the player's pin lock.
        /// </summary>
        public static PinResult ApplyQuestPin(PinBook book, PinFeed feed, Action<string> chat, PinRecord record, Func<uint, bool> isDungeonLandblock)
        {
            if (!PinPlaceRule.Allowed(record.CellId, isDungeonLandblock))
            {
                log.Debug($"Quest pin '{record.SourceKey}' refused: cell 0x{record.CellId:X8} is inside a dungeon.");
                return new PinResult(false, 0, null, null);
            }

            var result = book.SetQuest(record);

            if (!result.Ok)
                return result;

            feed?.MarkDirty();

            if (result.Replaced != null)
                chat?.Invoke($"Pin '{Player.PinDisplayName(result.Replaced, result.Slot)}' was replaced by quest pin '{Player.PinDisplayName(book[result.Slot], result.Slot)}'.");

            return result;
        }
    }
}
