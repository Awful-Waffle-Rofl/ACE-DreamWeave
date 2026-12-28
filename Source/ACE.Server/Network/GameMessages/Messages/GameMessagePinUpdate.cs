namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C PinUpdate (0x4457000A), Docs/WebClient/pins-v1.md. The body is built by <see cref="ACE.Server.Pins.PinWire"/>. Sent
    /// only to a session that subscribed with 0x44570009, which the retail client never does.
    /// </summary>
    public class GameMessagePinUpdate : GameMessage
    {
        public GameMessagePinUpdate(byte[] body)
            : base(GameMessageOpcode.PinUpdate, GameMessageGroup.UIQueue)
        {
            Writer.Write(body);
        }
    }
}
