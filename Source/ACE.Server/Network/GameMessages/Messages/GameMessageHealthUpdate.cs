namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C HealthUpdate (0x44570019), Docs/WebClient/health-feed-v1.md. The body is built by
    /// <see cref="ACE.Server.HealthFeed.HealthFeedWire"/>. Sent only to a session that subscribed with 0x44570018,
    /// which the retail client never does.
    /// </summary>
    public class GameMessageHealthUpdate : GameMessage
    {
        public GameMessageHealthUpdate(byte[] body)
            : base(GameMessageOpcode.HealthUpdate, GameMessageGroup.UIQueue)
        {
            Writer.Write(body);
        }
    }
}
