using System;
using System.Collections.Generic;

using log4net;

using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.Network.Managers;

namespace ACE.Server.WebRynthPolicy
{
    /// <summary>One client that can be told the Rynth policy. <see cref="Network.Session"/> is the only live one.</summary>
    internal interface IRynthPolicySubscriber
    {
        bool RynthPolicySubscribed { get; }

        void MarkRynthPolicySubscribed();

        void SendRynthPolicy(bool allowed);
    }

    /// <summary>
    /// Who is told the Rynth policy, and when (Docs/WebClient/rynth-policy-v1.md). The setting is web_rynth_enabled.
    ///
    /// Ordering: <see cref="Subscribe"/> runs on the world thread (a game message handler), and a change, which can
    /// come from any thread (console command, the database resync timer), only queues its push onto the world thread.
    /// The two therefore never run at the same time, and both read the setting at the moment they send. A change that
    /// lands while a Subscribe is being handled is pushed after it, so the last update a session gets is the current
    /// value. Nothing here takes a lock.
    /// </summary>
    internal static class RynthPolicyFeed
    {
        internal const string SettingKey = "web_rynth_enabled";

        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        // Test seams, restored by tests in finally.
        internal static Action<IAction> EnqueueOnWorld = action => WorldManager.ActionQueue.EnqueueAction(action);
        internal static Func<IEnumerable<IRynthPolicySubscriber>> Sessions = () => NetworkManager.GetSessions();

        internal static bool Allowed => PropertyManager.GetBool(SettingKey, true).Item;

        /// <summary>An accepted RynthPolicySubscribe: marks the session subscribed and sends the current value.</summary>
        internal static void Subscribe(IRynthPolicySubscriber subscriber)
        {
            subscriber.MarkRynthPolicySubscribed();
            subscriber.SendRynthPolicy(Allowed);
        }

        /// <summary>
        /// Called by PropertyManager, outside its lock, once per real change of the setting. Never throws: the
        /// setting has already changed, so a failed push must not fail the edit.
        /// </summary>
        internal static void SettingChanged()
        {
            try
            {
                EnqueueOnWorld(new ActionEventDelegate(() => Broadcast(Sessions(), Allowed)));
            }
            catch (Exception ex)
            {
                log.Error("Rynth policy: queueing the push failed", ex);
            }
        }

        /// <summary>Sends <paramref name="allowed"/> to the subscribed ones. One failure does not stop the rest.</summary>
        internal static void Broadcast(IEnumerable<IRynthPolicySubscriber> sessions, bool allowed)
        {
            foreach (var subscriber in sessions)
            {
                try
                {
                    if (subscriber.RynthPolicySubscribed)
                        subscriber.SendRynthPolicy(allowed);
                }
                catch (Exception ex)
                {
                    log.Warn("Rynth policy: the update to one subscriber failed", ex);
                }
            }
        }
    }
}
