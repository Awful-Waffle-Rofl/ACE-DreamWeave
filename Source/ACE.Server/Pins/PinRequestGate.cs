using System;
using System.Collections.Generic;

namespace ACE.Server.Pins
{
    /// <summary>
    /// Per-session limit on PinRequest: at most <see cref="Limit"/> pass in any rolling <see cref="Window"/>. A request over
    /// the limit is dropped by the handler without an answer.
    /// </summary>
    public sealed class PinRequestGate
    {
        public const int Limit = 8;

        public static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

        private readonly object sync = new object();
        private readonly Queue<long> passed = new Queue<long>();

        public bool TryPass(long nowTicks)
        {
            lock (sync)
            {
                while (passed.Count > 0 && nowTicks - passed.Peek() >= Window.Ticks)
                    passed.Dequeue();

                if (passed.Count >= Limit)
                    return false;

                passed.Enqueue(nowTicks);
                return true;
            }
        }
    }
}
