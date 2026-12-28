using ACE.Server.WebRynthPolicy;

namespace ACE.Server.Network.GameMessages.Messages
{
    /// <summary>
    /// S2C RynthPolicyUpdate (0x44570017), Docs/WebClient/rynth-policy-v1.md. The body is built by
    /// <see cref="RynthPolicyWire"/>. Sent only to a session that subscribed with 0x44570016, which the retail
    /// client never does.
    /// </summary>
    public class GameMessageRynthPolicyUpdate : GameMessage
    {
        public GameMessageRynthPolicyUpdate(bool allowed)
            : base(GameMessageOpcode.RynthPolicyUpdate, GameMessageGroup.UIQueue)
        {
            Writer.Write(RynthPolicyWire.BuildBody(allowed));
        }
    }
}
