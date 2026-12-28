using System.Threading;

using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.ThreadDungeons;
using ACE.Server.WebAutoPlayZone;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// DreamWeave autoplay-zone feed (Docs/WebClient/autoplay-zone-v1.md). Nothing is sent unless this session sent
    /// AutoPlayZoneSubscribe (0x44570005), which the retail client never does, so a desktop player pays one volatile
    /// read per teleport and is never sent a 0x4457 message.
    /// </summary>
    partial class Player
    {
        private int autoPlayZoneSubscribed;

        /// <summary>Handles an accepted AutoPlayZoneSubscribe: marks the session subscribed and sends the current state.</summary>
        public void SubscribeAutoPlayZone()
        {
            Volatile.Write(ref autoPlayZoneSubscribed, 1);
            SendAutoPlayZone();
        }

        /// <summary>Sends the current zone state when subscribed. Called from OnTeleportComplete (which also runs at login).</summary>
        private void SendAutoPlayZoneIfSubscribed()
        {
            if (Volatile.Read(ref autoPlayZoneSubscribed) == 0)
                return;

            SendAutoPlayZone();
        }

        private void SendAutoPlayZone()
        {
            // Any run state counts, so a just-ended copy is still a Thread until the player has left it.
            var inThread = AutoPlayZoneRules.InThread(Location?.Instance ?? 0, i => ThreadDungeonManager.GetRegisteredRun(i) != null);

            Session?.Network.EnqueueSend(new GameMessageAutoPlayZoneUpdate(inThread));
        }
    }
}
