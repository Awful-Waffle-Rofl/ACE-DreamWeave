using System;

using ACE.Entity.Enum.Properties;
using ACE.Server.WebCharacterSelect;

namespace ACE.Server.WorldObjects
{
    partial class Player
    {
        /// <summary>
        /// Persists PropertyString.WebLookSnapshot (9035): the ObjDesc this player presents right now, for the DreamWeave
        /// web character-select screen (Docs/WebClient/character-summaries-v1.md). Called when the first login completes
        /// (CompleteArrival) and from FinalizeLogout BEFORE the landblock removal, the point SendFinalLogOffMessages waits
        /// for: once CurrentLandblock is null the character list goes out and a web client may ask for summaries at once,
        /// so the snapshot must already be on the biota by then.
        /// <para/>
        /// Never throws: a failure only logs, so it can block neither a login nor a logout (nor PlayerManager's
        /// final-logoff replay). Writes only when the value changed, so an unchanged look does not dirty the biota.
        /// </summary>
        internal void RecordWebLookSnapshot(string reason)
        {
            try
            {
                var encoded = WebLookSnapshot.Encode(SetupTableId, MotionTableId, CalculateObjDesc());

                // No early return: the held snapshot below must be recorded even when the look is out of bounds.
                if (encoded == null)
                    log.Warn($"[WEB_LOOK] {Name} (0x{Guid.Full:X8}) at {reason}: look is outside the snapshot bounds; keeping the previous snapshot");
                else if (GetProperty(PropertyString.WebLookSnapshot) != encoded)
                    SetProperty(PropertyString.WebLookSnapshot, encoded);
            }
            catch (Exception ex)
            {
                log.Warn($"[WEB_LOOK] {Name} (0x{Guid.Full:X8}) at {reason}: snapshot failed", ex);
            }

            RecordWebHeldSnapshot(reason);
        }

        /// <summary>
        /// Persists PropertyString.WebHeldSnapshot beside the look: the items held in hand (look.held in the summaries
        /// contract). Removed when nothing is held, so a stale snapshot never outlives an unequip. Never throws and
        /// writes only on change, like the look.
        /// </summary>
        private void RecordWebHeldSnapshot(string reason)
        {
            try
            {
                var encoded = WebHeldSnapshot.Encode(WebHeldSelection.Select(EquippedObjects.Values, item => item.CalculateObjDesc()));

                if (string.IsNullOrEmpty(encoded))
                {
                    if (GetProperty(PropertyString.WebHeldSnapshot) != null)
                        RemoveProperty(PropertyString.WebHeldSnapshot);
                }
                else if (GetProperty(PropertyString.WebHeldSnapshot) != encoded)
                    SetProperty(PropertyString.WebHeldSnapshot, encoded);
            }
            catch (Exception ex)
            {
                log.Warn($"[WEB_LOOK] {Name} (0x{Guid.Full:X8}) at {reason}: held snapshot failed", ex);
            }
        }
    }
}
