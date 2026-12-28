namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C UiLayoutUpdate (0x44570010), Docs/WebClient/ui-layout-v1.md. The body is built by
    /// <see cref="ACE.Server.WebUiLayout.UiLayoutWire"/>. Sent only in answer to a 0x4457000F request, which the retail client
    /// never makes.
    /// </summary>
    public class GameMessageUiLayoutUpdate : GameMessage
    {
        public GameMessageUiLayoutUpdate(byte[] body)
            : base(GameMessageOpcode.UiLayoutUpdate, GameMessageGroup.UIQueue)
        {
            Writer.Write(body);
        }
    }
}
