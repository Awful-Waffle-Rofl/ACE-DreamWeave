using System;
using System.Collections.Generic;

namespace ACE.Server.Pins
{
    public readonly record struct PinResult(bool Ok, int Slot, string Message, PinRecord Replaced)
    {
        /// <summary>How many pins an operation affected, for ClearAllPlayer (whose Slot is 0). 0 otherwise.</summary>
        public int Count { get; init; }
    }

    /// <summary>
    /// The five-slot pool of world pins shared by player-set and quest-set pins. Pure rules: persistence goes through
    /// the injected load/save delegates (save receives null to remove a slot), so there is no Player, DB or property
    /// manager in here. Slots are 1-based.
    /// </summary>
    public sealed class PinBook
    {
        public const int SlotCount = 5;

        public const string FullMessage = "All 5 pins are in use - clear one first.";
        public const string QuestOwnedMessage = "That pin belongs to a quest - you can hide it.";
        public const string EmptySlotMessage = "That pin slot is empty.";
        public const string BadSlotMessage = "Pin slots are 1 to 5.";
        public const string QuestSlotMessageFormat = "Pin {0} is a quest pin.";

        /// <summary>Metres past the arrival radius a pin's owner must get before the pin can clear on arrival.</summary>
        public const float ArmMargin = 5f;

        private readonly PinRecord[] _slots = new PinRecord[SlotCount + 1];

        // Runtime only, never persisted: a slot is armed once its owner has been away from it (distance unknown or past
        // radius + ArmMargin). A pin set at your feet, or a fresh book after login, starts unarmed so it cannot clear at once.
        private readonly bool[] _armed = new bool[SlotCount + 1];
        private readonly Action<int, string> _save;

        public PinBook(Func<int, string> load, Action<int, string> save)
        {
            _save = save ?? ((_, _) => { });
            for (var i = 1; i <= SlotCount; i++)
            {
                var raw = load?.Invoke(i);
                if (PinRecord.TryDecode(raw, out var r))
                    _slots[i] = r.Clamped();
            }
        }

        public PinRecord this[int slot] => slot >= 1 && slot <= SlotCount ? _slots[slot] : null;

        public PinResult TrySetPlayer(PinRecord r)
        {
            var slot = LowestFree();
            if (slot == 0)
                return Fail(FullMessage);

            Put(slot, r.Clamped() with { Source = PinSource.Player, SourceKey = "" });
            return new PinResult(true, slot, null, null);
        }

        /// <summary>
        /// Sets a player pin in a chosen slot. Slot 0 is the lowest free slot (<see cref="TrySetPlayer"/>). An empty slot
        /// takes the pin, a player pin there is replaced in place (shown again, and unarmed because Put sees the move),
        /// a quest pin there is refused, and anything outside 1-5 is refused with <see cref="BadSlotMessage"/>.
        /// </summary>
        public PinResult TrySetPlayerAt(int slot, PinRecord r)
        {
            if (slot == 0)
                return TrySetPlayer(r);
            if (slot < 1 || slot > SlotCount)
                return Fail(BadSlotMessage);

            var cur = _slots[slot];
            if (cur != null && cur.Source == PinSource.Quest)
                return Fail(string.Format(QuestSlotMessageFormat, slot));

            Put(slot, r.Clamped() with { Source = PinSource.Player, SourceKey = "", Hidden = false });
            return new PinResult(true, slot, null, cur);
        }

        public PinResult SetQuest(PinRecord r)
        {
            var incoming = r.Clamped() with { Source = PinSource.Quest };

            for (var i = 1; i <= SlotCount; i++)
            {
                var cur = _slots[i];
                if (cur != null && cur.Source == PinSource.Quest && string.Equals(cur.SourceKey, incoming.SourceKey, StringComparison.OrdinalIgnoreCase))
                {
                    Put(i, incoming with { CreatedUnix = cur.CreatedUnix, Hidden = cur.Hidden });
                    return new PinResult(true, i, null, null);
                }
            }

            var slot = LowestFree();
            if (slot != 0)
            {
                Put(slot, incoming);
                return new PinResult(true, slot, null, null);
            }

            slot = Oldest(PinSource.Player);
            if (slot == 0)
                slot = Oldest(PinSource.Quest);

            var replaced = _slots[slot];
            Put(slot, incoming);
            return new PinResult(true, slot, null, replaced);
        }

        public PinResult Clear(int slot)
        {
            var bad = CheckPlayerSlot(slot);
            if (bad != null)
                return Fail(bad);

            var old = _slots[slot];
            Put(slot, null);
            return new PinResult(true, slot, null, old);
        }

        public int ClearBySource(string questKey)
        {
            var n = 0;
            for (var i = 1; i <= SlotCount; i++)
            {
                if (_slots[i] != null && _slots[i].Source == PinSource.Quest && string.Equals(_slots[i].SourceKey, questKey, StringComparison.OrdinalIgnoreCase))
                {
                    Put(i, null);
                    n++;
                }
            }
            return n;
        }

        /// <summary>Hide or unhide works on any pin, quest pins included.</summary>
        public PinResult SetHidden(int slot, bool hidden)
        {
            if (slot < 1 || slot > SlotCount) return Fail(BadSlotMessage);
            if (_slots[slot] == null) return Fail(EmptySlotMessage);

            Put(slot, _slots[slot] with { Hidden = hidden });
            return new PinResult(true, slot, null, null);
        }

        public PinResult Rename(int slot, string label)
        {
            var bad = CheckPlayerSlot(slot);
            if (bad != null)
                return Fail(bad);

            Put(slot, _slots[slot] with { Label = PinRecord.Truncate(label, PinWire.MaxLabelBytes) });
            return new PinResult(true, slot, null, null);
        }

        public int ClearAllPlayer()
        {
            var n = 0;
            for (var i = 1; i <= SlotCount; i++)
            {
                if (_slots[i] != null && _slots[i].Source == PinSource.Player)
                {
                    Put(i, null);
                    n++;
                }
            }
            return n;
        }

        /// <summary>
        /// Clears player pins with a positive auto-clear radius whose distance is within it, once the pin is armed. A pin
        /// arms when its distance is null (not comparable: another landblock indoors, another realm) or more than the
        /// radius plus <see cref="ArmMargin"/>, so a pin set where you stand, or within the radius, clears only after you
        /// have left and come back. A null distance never clears. Returns the cleared slots.
        /// </summary>
        public IReadOnlyList<int> ClearArrived(Func<PinRecord, float?> distanceTo)
        {
            var cleared = new List<int>();
            for (var i = 1; i <= SlotCount; i++)
            {
                var r = _slots[i];
                if (r == null || r.Source != PinSource.Player || r.AutoClearRadius <= 0)
                    continue;

                var d = distanceTo(r);

                if (!d.HasValue || d.Value > r.AutoClearRadius + ArmMargin)
                    _armed[i] = true;

                if (_armed[i] && d.HasValue && d.Value <= r.AutoClearRadius)
                {
                    Put(i, null);
                    cleared.Add(i);
                }
            }
            return cleared;
        }

        public IReadOnlyList<PinWireEntry> ToWire(ushort viewerRealmId)
        {
            var list = new List<PinWireEntry>();
            for (var i = 1; i <= SlotCount; i++)
            {
                var r = _slots[i];
                if (r == null)
                    continue;

                var flags = r.Source == PinSource.Quest ? PinFlags.Quest : 0;
                if (r.Hidden) flags |= PinFlags.Hidden;
                if ((r.CellId & 0xFFFF) >= 0x100) flags |= PinFlags.Indoor;
                if (r.RealmId != viewerRealmId) flags |= PinFlags.OtherRealm;

                list.Add(new PinWireEntry((byte)i, flags, r.CellId, r.X, r.Y, r.Z, r.RealmId, r.Label, r.Place));
            }
            return list;
        }

        private string CheckPlayerSlot(int slot)
        {
            if (slot < 1 || slot > SlotCount) return BadSlotMessage;
            var r = _slots[slot];
            if (r == null) return EmptySlotMessage;
            if (r.Source == PinSource.Quest) return QuestOwnedMessage;
            return null;
        }

        private static PinResult Fail(string message) => new PinResult(false, 0, message, null);

        private int LowestFree()
        {
            for (var i = 1; i <= SlotCount; i++)
                if (_slots[i] == null) return i;
            return 0;
        }

        /// <summary>Slot of the oldest pin of a source by CreatedUnix, ties to the lower slot; 0 if none.</summary>
        private int Oldest(PinSource source)
        {
            var best = 0;
            for (var i = 1; i <= SlotCount; i++)
            {
                var r = _slots[i];
                if (r == null || r.Source != source) continue;
                if (best == 0 || r.CreatedUnix < _slots[best].CreatedUnix) best = i;
            }
            return best;
        }

        private void Put(int slot, PinRecord r)
        {
            var before = _slots[slot];
            if (Equals(before, r))
                return;

            _slots[slot] = r;

            // Only a change to WHERE the pin is or how near counts as a fresh pin; hiding or renaming one must not make a
            // pin the player has already walked away from unarmed again.
            if (before == null || r == null || before.CellId != r.CellId || before.X != r.X || before.Y != r.Y || before.Z != r.Z
                || before.RealmId != r.RealmId || before.AutoClearRadius != r.AutoClearRadius)
                _armed[slot] = false;

            _save(slot, r?.Encode());
        }
    }
}
