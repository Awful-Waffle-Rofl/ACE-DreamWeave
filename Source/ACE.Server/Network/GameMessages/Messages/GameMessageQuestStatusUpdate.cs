using System.Collections.Generic;

using ACE.Server.WebQuestStatus;

namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C QuestStatusUpdate (0x44570004), Docs/WebClient/quest-status-v1.md. The body is built by
    /// <see cref="QuestStatusWire"/>. Sent only to a session that subscribed with 0x44570003, which the retail
    /// client never does.
    /// </summary>
    public class GameMessageQuestStatusUpdate : GameMessage
    {
        public GameMessageQuestStatusUpdate(QuestStatusKind kind, uint serverNowUnix, IReadOnlyCollection<QuestStatusEntry> entries)
            : base(GameMessageOpcode.QuestStatusUpdate, GameMessageGroup.UIQueue)
        {
            Writer.Write(QuestStatusWire.EncodeUpdate(kind, serverNowUnix, entries));
        }

        /// <summary>An update whose body <see cref="QuestStatusWire"/> already encoded (the per-session tracker's path).</summary>
        public GameMessageQuestStatusUpdate(byte[] body)
            : base(GameMessageOpcode.QuestStatusUpdate, GameMessageGroup.UIQueue)
        {
            Writer.Write(body);
        }
    }
}
