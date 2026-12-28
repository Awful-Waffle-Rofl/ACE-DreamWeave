using ACE.Server.WebAutoPlayZone;

namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C AutoPlayZoneUpdate (0x44570006), Docs/WebClient/autoplay-zone-v1.md. The body is built by
    /// <see cref="AutoPlayZoneWire"/>. Sent only to a session that subscribed with 0x44570005, which the retail
    /// client never does.
    /// </summary>
    public class GameMessageAutoPlayZoneUpdate : GameMessage
    {
        public GameMessageAutoPlayZoneUpdate(bool inThread)
            : base(GameMessageOpcode.AutoPlayZoneUpdate, GameMessageGroup.UIQueue)
        {
            Writer.Write(AutoPlayZoneWire.BuildBody(inThread));
        }
    }
}
