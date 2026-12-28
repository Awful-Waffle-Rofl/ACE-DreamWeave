using System.Text;

namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C DreamWeaveCharacterSummariesResponse (0x44570002), answering the web client's request on the character
    /// select screen (Docs/WebClient/character-summaries-v1.md). Body: u32 version (1), u32 byteLength, then
    /// byteLength bytes of UTF-8 JSON. Sent only in reply to a request, which the retail client never makes.
    /// </summary>
    public class GameMessageDreamWeaveCharacterSummaries : GameMessage
    {
        public const uint Version = 1;

        public GameMessageDreamWeaveCharacterSummaries(string json)
            : base(GameMessageOpcode.DreamWeaveCharacterSummariesResponse, GameMessageGroup.UIQueue)
        {
            var bytes = Encoding.UTF8.GetBytes(json ?? "");

            Writer.Write(Version);
            Writer.Write((uint)bytes.Length);
            Writer.Write(bytes);
        }
    }
}
