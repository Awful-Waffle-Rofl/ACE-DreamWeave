using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;

using ACE.Entity.Enum;
using ACE.Entity.Models;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// The real ace_world emote rows of a set of retail NPCs, embedded from <c>Fixtures/retail-npc-emotes.tsv</c>
    /// (dumped by <c>Fixtures/dump-retail-npc-emotes.py</c> with the read-only account), plus the world quest rows
    /// their emotes name. Quest names the world table has no row for are left out, as the live cache would.
    /// </summary>
    internal static class RetailNpcFixture
    {
        internal sealed class Npc
        {
            public uint Wcid { get; init; }
            public string Name { get; init; }
            public bool AllowGive { get; init; }
            public List<PropertiesEmote> Emotes { get; } = new List<PropertiesEmote>();
        }

        private static readonly Lazy<(Dictionary<uint, Npc> Npcs, List<(string Name, uint MinDelta, int MaxSolves)> Quests)> data = new Lazy<(Dictionary<uint, Npc>, List<(string, uint, int)>)>(Load);

        public static IReadOnlyDictionary<uint, Npc> Npcs => data.Value.Npcs;

        public static IReadOnlyList<(string Name, uint MinDelta, int MaxSolves)> Quests => data.Value.Quests;

        /// <summary>The fixed audit clock: real quest rows, Level 1 unless the state says otherwise.</summary>
        public const long NowUnix = 1_800_000_000;

        /// <summary>
        /// Facts for one labelled-sample state, in the audit's notation joined by '+':
        /// <c>fresh-L&lt;n&gt;</c>, <c>hold:&lt;wcid&gt;:x&lt;n&gt;</c>, <c>quest:&lt;name&gt;:solved&lt;n&gt;</c> or
        /// <c>quest:&lt;name&gt;:many&lt;n&gt;</c> (last completed long ago, no cooldown), or <c>quest:&lt;name&gt;:cooldown</c>
        /// (one solve, completed now, so inside any MinDelta).
        /// </summary>
        public static FakeQuestFacts Facts(string state)
        {
            var facts = new FakeQuestFacts { NowUnix = NowUnix, Level = 1 };

            foreach (var (name, minDelta, maxSolves) in Quests)
                facts.WorldQuest(name, minDelta, maxSolves);

            foreach (var part in state.Split('+'))
            {
                var bits = part.Split(':');

                if (bits[0].StartsWith("fresh-L", StringComparison.Ordinal))
                    facts.Level = int.Parse(bits[0].Substring("fresh-L".Length), CultureInfo.InvariantCulture);
                else if (bits[0] == "hold")
                    facts.AddToPack(uint.Parse(bits[1], CultureInfo.InvariantCulture), int.Parse(bits[2].TrimStart('x'), CultureInfo.InvariantCulture));
                else if (bits[0] == "quest" && bits[2] == "cooldown")
                    facts.Row(bits[1], 1, lastCompleted: NowUnix);
                else if (bits[0] == "quest")
                    facts.Row(bits[1], int.Parse(bits[2].Replace("solved", "").Replace("many", ""), CultureInfo.InvariantCulture), lastCompleted: 1);
                else
                    throw new ArgumentException("unknown state part: " + part);
            }

            return facts;
        }

        private static (Dictionary<uint, Npc>, List<(string, uint, int)>) Load()
        {
            var assembly = Assembly.GetExecutingAssembly();
            var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("retail-npc-emotes.tsv", StringComparison.Ordinal));

            var npcs = new Dictionary<uint, Npc>();
            var quests = new List<(string, uint, int)>();
            var setsById = new Dictionary<uint, PropertiesEmote>();

            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource));

            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0 || line[0] == '#')
                    continue;

                var f = line.Split('\t');

                switch (f[0])
                {
                    case "N":
                        npcs[U(f[1])] = new Npc { Wcid = U(f[1]), AllowGive = f[2] == "1", Name = f[3] };
                        break;

                    case "S":
                    {
                        var set = new PropertiesEmote
                        {
                            Category = (EmoteCategory)U(f[3]),
                            Probability = float.Parse(f[4], CultureInfo.InvariantCulture),
                            WeenieClassId = NU(f[5]),
                            Quest = S(f[6]),
                        };
                        setsById[U(f[2])] = set;
                        npcs[U(f[1])].Emotes.Add(set);
                        break;
                    }

                    case "A":
                        setsById[U(f[1])].PropertiesEmoteAction.Add(new PropertiesEmoteAction
                        {
                            Type = U(f[3]),
                            Message = S(f[4]),
                            TestString = S(f[5]),
                            Min = NI(f[6]),
                            Max = NI(f[7]),
                            Min64 = NL(f[8]),
                            Max64 = NL(f[9]),
                            MinDbl = ND(f[10]),
                            MaxDbl = ND(f[11]),
                            Stat = NI(f[12]),
                            Amount = NI(f[13]),
                            Amount64 = NL(f[14]),
                            WeenieClassId = NU(f[15]),
                            StackSize = NI(f[16]),
                        });
                        break;

                    case "Q":
                        quests.Add((f[1], U(f[2]), int.Parse(f[3], CultureInfo.InvariantCulture)));
                        break;

                    default:
                        throw new InvalidDataException("unknown fixture row: " + line);
                }
            }

            return (npcs, quests);
        }

        private static string S(string v) => v == "~" ? null : v;
        private static uint U(string v) => uint.Parse(v, CultureInfo.InvariantCulture);
        private static uint? NU(string v) => v == "~" ? null : U(v);
        private static int? NI(string v) => v == "~" ? null : int.Parse(v, CultureInfo.InvariantCulture);
        private static long? NL(string v) => v == "~" ? null : long.Parse(v, CultureInfo.InvariantCulture);
        private static double? ND(string v) => v == "~" ? null : double.Parse(v, CultureInfo.InvariantCulture);
    }
}
