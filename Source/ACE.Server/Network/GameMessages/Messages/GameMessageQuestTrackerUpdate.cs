namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C QuestTrackerUpdate (0x4457000D), Docs/WebClient/quest-tracker-v1.md. The body is built by
    /// <see cref="ACE.Server.QuestTracker.QuestTrackerWire"/>. Sent only to a session that subscribed with 0x4457000C,
    /// which the retail client never does.
    /// </summary>
    public class GameMessageQuestTrackerUpdate : GameMessage
    {
        public GameMessageQuestTrackerUpdate(byte[] body)
            : base(GameMessageOpcode.QuestTrackerUpdate, GameMessageGroup.UIQueue)
        {
            Writer.Write(body);
        }
    }
}
