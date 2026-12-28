namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C DebuffUpdate (0x44570013), Docs/WebClient/debuff-feed-v1.md. The body is built by
    /// <see cref="ACE.Server.DebuffFeed.DebuffFeedWire"/>. Sent only to a session that subscribed with 0x44570012,
    /// which the retail client never does.
    /// </summary>
    public class GameMessageDebuffUpdate : GameMessage
    {
        public GameMessageDebuffUpdate(byte[] body)
            : base(GameMessageOpcode.DebuffUpdate, GameMessageGroup.UIQueue)
        {
            Writer.Write(body);
        }
    }
}
