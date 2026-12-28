namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C NavRoute (0x44570015), Docs/WebClient/nav-route-v1.md. The body is built by
    /// <see cref="ACE.Server.QuestTracker.Portals.Nav.NavRouteWire"/>. Sent only to a session that asked for a route
    /// with 0x44570014, which the retail client never does.
    /// </summary>
    public class GameMessageNavRoute : GameMessage
    {
        public GameMessageNavRoute(byte[] body)
            : base(GameMessageOpcode.NavRoute, GameMessageGroup.UIQueue)
        {
            Writer.Write(body);
        }
    }
}
