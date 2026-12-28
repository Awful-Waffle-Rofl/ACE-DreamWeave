using System.Text;

namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C DreamWeaveCommandListResponse (0x44570008), answering the web client's request
    /// (Docs/WebClient/command-list-v1.md). Body: u32 version (1), u32 byteLength, then byteLength bytes of UTF-8
    /// JSON. Sent only in reply to a request, which the retail client never makes.
    /// </summary>
    public class GameMessageDreamWeaveCommandList : GameMessage
    {
        public const uint Version = 1;

        public GameMessageDreamWeaveCommandList(string json)
            : base(GameMessageOpcode.DreamWeaveCommandListResponse, GameMessageGroup.UIQueue)
        {
            var bytes = Encoding.UTF8.GetBytes(json ?? "");

            Writer.Write(Version);
            Writer.Write((uint)bytes.Length);
            Writer.Write(bytes);
        }
    }
}
