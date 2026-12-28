using System;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// The routing of one /test line over delegates, so "the gate comes first" is a tested behaviour, not a source scan. With the gate closed
    /// nothing is parsed or enqueued and the only effect is the disabled reply.
    /// </summary>
    internal static class AutoTestRouter
    {
        /// <summary>Handler side: gate, then parse, then hand the command to <paramref name="enqueue"/>.</summary>
        public static void Route(string[] parameters, Func<bool> gateOpen, Action<string> reply, Action<AutoTestCommand> enqueue)
        {
            if (!gateOpen())
            {
                reply(AutoTestReply.Disabled(AutoTestArgs.PeekSeq(parameters)));
                return;
            }

            var parsed = AutoTestArgs.Parse(parameters);

            if (!parsed.Ok)
            {
                reply(AutoTestReply.Error(parsed.Seq, parsed.Verb, "badargs", ("reason", parsed.Error)));
                return;
            }

            enqueue(parsed.Command);
        }

        /// <summary>Queued-action side (defense in depth): the gate is checked again where the work runs, so a flag flipped after enqueue still wins.</summary>
        public static void Run(AutoTestCommand cmd, Func<bool> gateOpen, Action<string> reply, Action<AutoTestCommand> execute)
        {
            if (!gateOpen())
            {
                reply(AutoTestReply.Disabled(cmd.Seq));
                return;
            }

            execute(cmd);
        }
    }
}
