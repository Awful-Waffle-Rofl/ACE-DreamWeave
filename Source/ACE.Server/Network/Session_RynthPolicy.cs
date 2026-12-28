using System.Threading;

using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WebRynthPolicy;

namespace ACE.Server.Network
{
    /// <summary>
    /// DreamWeave Rynth policy feed (Docs/WebClient/rynth-policy-v1.md). Nothing is sent unless this session sent
    /// RynthPolicySubscribe (0x44570016), which the retail client never does. The subscription lives on the session,
    /// not the character: a client back at character select is still told, and it ends with the session.
    /// </summary>
    public partial class Session : IRynthPolicySubscriber
    {
        private int rynthPolicySubscribed;

        /// <summary>False once the session is being dropped, whatever it asked for before.</summary>
        bool IRynthPolicySubscriber.RynthPolicySubscribed => Volatile.Read(ref rynthPolicySubscribed) != 0 && PendingTermination == null;

        void IRynthPolicySubscriber.MarkRynthPolicySubscribed() => Volatile.Write(ref rynthPolicySubscribed, 1);

        void IRynthPolicySubscriber.SendRynthPolicy(bool allowed)
            => Network?.EnqueueSend(new GameMessageRynthPolicyUpdate(allowed));
    }
}
