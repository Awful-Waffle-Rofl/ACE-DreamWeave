using ACE.Common;
using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.Network;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// The three-part gate in front of every /test subcommand. All three must hold, else the reply is <c>@@T1 - gate ERR disabled</c>:
    /// Developer access, the shard bool <c>autotest_commands_enabled</c> (default false), and Config.js Server.AutoTestCommandsAllowed
    /// (default false). The whole gate is this one function; nothing else decides whether /test runs.
    /// </summary>
    internal static class AutoTestGate
    {
        public const string ShardKey = "autotest_commands_enabled";

        /// <summary>The pure decision, so each of the three conditions can be tested without a PropertyManager or a Config.</summary>
        public static bool IsOpen(AccessLevel level, bool shardFlag, bool configAllowed)
            => level >= AccessLevel.Developer && shardFlag && configAllowed;

        /// <summary>The live decision for a caller of this access level: reads the shard bool and the Config.js flag.</summary>
        public static bool IsOpenLive(AccessLevel level)
            => IsOpen(level, PropertyManager.GetBool(ShardKey).Item, ConfigManager.Config.Server.AutoTestCommandsAllowed);

        /// <summary>The live decision for a session.</summary>
        public static bool IsOpen(Session session) => session != null && IsOpenLive(session.AccessLevel);
    }
}
