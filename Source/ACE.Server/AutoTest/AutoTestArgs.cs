using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace ACE.Server.AutoTest
{
    public enum AutoTestOp
    {
        Ping,
        ResetQuests,
        ResetInv,
        StampSet,
        StampErase,
        AssertStamp,
        AssertStep,
        AssertGuide,
        AssertItem,
        GotoNpc,
        GotoStep,
        GotoLoc,
        Give,
        Spawn,
        SnapshotInv,
        SnapshotStamps,
        Track,
        AssertTracked,
        Kill,
        GotoSet,
        GotoItem,
        LocateItem,
        RegenItem,
        ReloadLb,
    }

    /// <summary>How an assert compares: "=n" is exact, ">=n" (and no comparator at all, as ">=1") is at least.</summary>
    public enum AutoTestCmp
    {
        AtLeast,
        Equal,
    }

    /// <summary>One parsed /test command. Every action targets the caller's own character; no field names another player.</summary>
    internal sealed class AutoTestCommand
    {
        public AutoTestOp Op { get; init; }
        public string Seq { get; init; } = AutoTestReply.NoSeq;
        public string Verb => Navto ? "navto" : AutoTestArgs.VerbOf(Op);

        /// <summary>
        /// navto: the command parsed as a goto (<see cref="Op"/> is the goto op) but starts a Nav route to the same destination instead of
        /// teleporting. Set by the parser on the command it just built; replies then carry the verb "navto".
        /// </summary>
        public bool Navto { get; internal set; }

        /// <summary>Stamp name (stamp ops, assert stamp).</summary>
        public string Name { get; init; }

        /// <summary>Guide id (assert step, assert guide, goto step).</summary>
        public string GuideId { get; init; }

        /// <summary>Step id or numeric index, as typed.</summary>
        public string StepRef { get; init; }

        /// <summary>reset quests: the guide ids named (empty with <see cref="All"/>).</summary>
        public IReadOnlyList<string> GuideIds { get; init; } = Array.Empty<string>();

        public bool All { get; init; }

        /// <summary>reset inv keep: wcids that survive.</summary>
        public IReadOnlyList<uint> Keep { get; init; } = Array.Empty<uint>();

        public uint Wcid { get; init; }

        /// <summary>
        /// navto npc W1,W2,...: every wcid of a comma list, in the order given (<see cref="Wcid"/> is the first). Empty unless the list names two or
        /// more different wcids; a single wcid is the ordinary <see cref="Wcid"/> form, and an index never goes with a list.
        /// </summary>
        public IReadOnlyList<uint> Wcids { get; init; } = Array.Empty<uint>();

        /// <summary>Count for give, spawn and stamp set (n=); the comparand for an assert.</summary>
        public int Count { get; init; } = 1;

        public AutoTestCmp Cmp { get; init; } = AutoTestCmp.AtLeast;

        /// <summary>assert step: done (true) or notdone (false).</summary>
        public bool WantDone { get; init; }

        /// <summary>goto npc: 0-based pick among several placements (placements are put in a stable order first).</summary>
        public int PlacementIndex { get; init; }

        public bool PlacementIndexGiven { get; init; }

        public uint Cell { get; init; }
        public float X { get; init; }
        public float Y { get; init; }
        public float Z { get; init; }

        /// <summary>goto loc: realm id, or null for realm 0 (the same default as goto npc's base placements, never the realm the player stands in).</summary>
        public int? Realm { get; init; }

        /// <summary>snapshot stamps: a guide id or a stamp-name prefix.</summary>
        public string Filter { get; init; }

        /// <summary>track and assert tracked: the word "none" (untrack, or assert that nothing is tracked) instead of a guide id.</summary>
        public bool None { get; init; }

        /// <summary>goto set: the landblockSets key of the guide.</summary>
        public string SetKey { get; init; }

        /// <summary>reload lb: the landblock ids (the high 16 bits of a cell id), in the order typed, repeats collapsed. Realm 0 only.</summary>
        public IReadOnlyList<ushort> Landblocks { get; init; } = Array.Empty<ushort>();
    }

    internal sealed class AutoTestParse
    {
        /// <summary>The echoed seq token, or <see cref="AutoTestReply.NoSeq"/>. Set even when the rest fails to parse.</summary>
        public string Seq { get; init; } = AutoTestReply.NoSeq;

        /// <summary>The reply verb to use for an error (the best guess, or "-").</summary>
        public string Verb { get; init; } = "-";

        public AutoTestCommand Command { get; init; }

        public string Error { get; init; }

        public bool Ok => Command != null;
    }

    /// <summary>
    /// Parser for the arguments of /test (grammar in the PR description). Pure; no Player, no PropertyManager. The command line has
    /// already been split on spaces by the command layer, so every token here is one word.
    /// </summary>
    internal static class AutoTestArgs
    {
        public const int MaxGive = 250;
        public const int MaxSpawn = 10;
        public const int MaxKill = 20;
        public const int MaxStampSet = 1000;
        public const int MaxIds = 64;

        /// <summary>The most distinct landblocks one <c>reload lb</c> names.</summary>
        public const int MaxReloadLandblocks = 16;

        private static readonly Regex LandblockHex = new Regex("^[0-9A-Fa-f]{4}$", RegexOptions.CultureInvariant);

        /// <summary>The most wcids <c>navto npc W1,W2,..</c> prices together (every copy of every one is ranked and priced as one set).</summary>
        public const int MaxNavtoWcids = 8;

        private static readonly Regex SeqPattern = new Regex("^[A-Za-z0-9_-]{1,16}$", RegexOptions.CultureInvariant);
        private static readonly Regex NamePattern = new Regex("^[\\x21-\\x7E]{1,100}$", RegexOptions.CultureInvariant);

        public static string VerbOf(AutoTestOp op) => op switch
        {
            AutoTestOp.Ping => "ping",
            AutoTestOp.ResetQuests => "reset-quests",
            AutoTestOp.ResetInv => "reset-inv",
            AutoTestOp.StampSet => "stamp-set",
            AutoTestOp.StampErase => "stamp-erase",
            AutoTestOp.AssertStamp => "assert-stamp",
            AutoTestOp.AssertStep => "assert-step",
            AutoTestOp.AssertGuide => "assert-guide",
            AutoTestOp.AssertItem => "assert-item",
            AutoTestOp.GotoNpc => "goto-npc",
            AutoTestOp.GotoStep => "goto-step",
            AutoTestOp.GotoLoc => "goto-loc",
            AutoTestOp.Give => "give",
            AutoTestOp.Spawn => "spawn",
            AutoTestOp.SnapshotInv => "snapshot-inv",
            AutoTestOp.SnapshotStamps => "snapshot-stamps",
            AutoTestOp.Track => "track",
            AutoTestOp.AssertTracked => "assert-tracked",
            AutoTestOp.Kill => "kill",
            AutoTestOp.GotoSet => "goto-set",
            AutoTestOp.GotoItem => "goto-item",
            AutoTestOp.LocateItem => "locate-item",
            AutoTestOp.RegenItem => "regen-item",
            AutoTestOp.ReloadLb => "reload-lb",
            _ => "-",
        };

        /// <summary>The seq echoed by a command line, without parsing the rest (used to answer a closed gate). "-" when none or malformed.</summary>
        public static string PeekSeq(string[] parameters)
        {
            if (parameters != null && parameters.Length > 0 && TryReadSeq(parameters[0], out var seq))
                return seq;

            return AutoTestReply.NoSeq;
        }

        private static bool TryReadSeq(string token, out string seq)
        {
            seq = AutoTestReply.NoSeq;

            if (token == null || token.Length < 2 || token[0] != '#')
                return false;

            var body = token.Substring(1);

            if (!SeqPattern.IsMatch(body))
                return false;

            seq = body;
            return true;
        }

        public static AutoTestParse Parse(string[] parameters)
        {
            var seq = AutoTestReply.NoSeq;
            var i = 0;

            if (parameters != null && parameters.Length > 0 && parameters[0].StartsWith("#", StringComparison.Ordinal))
            {
                if (!TryReadSeq(parameters[0], out seq))
                    return Fail(AutoTestReply.NoSeq, "-", "seq must be # then 1-16 letters, digits, _ or -");

                i = 1;
            }

            var rest = parameters == null ? Array.Empty<string>() : parameters.Skip(i).ToArray();

            if (rest.Length == 0)
                return Fail(seq, "-", "missing verb");

            var verb = rest[0].ToLowerInvariant();
            var args = rest.Skip(1).ToArray();

            switch (verb)
            {
                case "ping":
                    return args.Length == 0 ? Done(seq, new AutoTestCommand { Op = AutoTestOp.Ping, Seq = seq }) : Fail(seq, "ping", "ping takes no arguments");

                case "reset":
                    return ParseReset(seq, args);

                case "stamp":
                    return ParseStamp(seq, args);

                case "assert":
                    return ParseAssert(seq, args);

                case "goto":
                    return ParseGoto(seq, args);

                case "navto":
                    return AsNavto(seq, ParseGoto(seq, args, navto: true));

                case "locate":
                    return ParseItemVerb(seq, "locate", AutoTestOp.LocateItem, args);

                case "regen":
                    return ParseItemVerb(seq, "regen", AutoTestOp.RegenItem, args);

                case "reload":
                    return ParseReload(seq, args);

                case "give":
                    return ParseCount(seq, "give", AutoTestOp.Give, args, MaxGive);

                case "spawn":
                    return ParseCount(seq, "spawn", AutoTestOp.Spawn, args, MaxSpawn);

                case "snapshot":
                    return ParseSnapshot(seq, args);

                case "track":
                    return ParseTrack(seq, args);

                case "kill":
                    return ParseCount(seq, "kill", AutoTestOp.Kill, args, MaxKill, allowNPrefix: true);

                default:
                    return Fail(seq, "-", "unknown verb " + Clip(verb));
            }
        }

        /// <summary>
        /// <c>reload lb &lt;hex4&gt;[,&lt;hex4&gt;..]</c>: each id is exactly four hex digits (<c>XXYY</c>, no 0x), comma separated with no empty element.
        /// Repeats collapse to the first; more than <see cref="MaxReloadLandblocks"/> distinct ids is refused.
        /// </summary>
        private static AutoTestParse ParseReload(string seq, string[] a)
        {
            const string usage = "usage: reload lb <hex4>[,<hex4>..] (four hex digits each, up to 16)";

            if (a.Length != 2 || !string.Equals(a[0], "lb", StringComparison.OrdinalIgnoreCase))
                return Fail(seq, "reload-lb", usage);

            var ids = new List<ushort>();

            foreach (var part in a[1].Split(','))
            {
                if (!LandblockHex.IsMatch(part))
                    return Fail(seq, "reload-lb", usage);

                var id = ushort.Parse(part, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

                if (!ids.Contains(id))
                    ids.Add(id);
            }

            if (ids.Count > MaxReloadLandblocks)
                return Fail(seq, "reload-lb", $"at most {MaxReloadLandblocks} landblocks: {usage}");

            return Done(seq, new AutoTestCommand { Op = AutoTestOp.ReloadLb, Seq = seq, Landblocks = ids });
        }

        private static AutoTestParse ParseReset(string seq, string[] a)
        {
            if (a.Length == 0)
                return Fail(seq, "reset", "reset needs quests or inv");

            switch (a[0].ToLowerInvariant())
            {
                case "quests":
                {
                    if (a.Length != 2)
                        return Fail(seq, "reset-quests", "usage: reset quests <guideId[,..]|all>");

                    if (string.Equals(a[1], "all", StringComparison.OrdinalIgnoreCase))
                        return Done(seq, new AutoTestCommand { Op = AutoTestOp.ResetQuests, Seq = seq, All = true });

                    var ids = a[1].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                    if (ids.Count == 0 || ids.Count > MaxIds || ids.Any(id => !NamePattern.IsMatch(id)))
                        return Fail(seq, "reset-quests", "bad guide id list");

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.ResetQuests, Seq = seq, GuideIds = ids });
                }

                case "inv":
                {
                    if (a.Length == 1)
                        return Done(seq, new AutoTestCommand { Op = AutoTestOp.ResetInv, Seq = seq });

                    if (a.Length != 3 || !string.Equals(a[1], "keep", StringComparison.OrdinalIgnoreCase))
                        return Fail(seq, "reset-inv", "usage: reset inv [keep <wcid,..>]");

                    if (!TryWcidList(a[2], out var keep))
                        return Fail(seq, "reset-inv", "bad wcid list");

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.ResetInv, Seq = seq, Keep = keep });
                }

                default:
                    return Fail(seq, "reset", "reset needs quests or inv");
            }
        }

        private static AutoTestParse ParseStamp(string seq, string[] a)
        {
            if (a.Length < 2)
                return Fail(seq, "stamp", "usage: stamp set <name> [n=1] | stamp erase <name>");

            var name = a[1];

            if (!NamePattern.IsMatch(name))
                return Fail(seq, "stamp", "bad stamp name");

            switch (a[0].ToLowerInvariant())
            {
                case "erase":
                    return a.Length == 2
                        ? Done(seq, new AutoTestCommand { Op = AutoTestOp.StampErase, Seq = seq, Name = name })
                        : Fail(seq, "stamp-erase", "usage: stamp erase <name>");

                case "set":
                {
                    var n = 1;

                    if (a.Length > 3)
                        return Fail(seq, "stamp-set", "usage: stamp set <name> [n=1]");

                    if (a.Length == 3)
                    {
                        var text = a[2].StartsWith("n=", StringComparison.OrdinalIgnoreCase) ? a[2].Substring(2) : a[2];

                        if (!TryInt(text, 1, MaxStampSet, out n))
                            return Fail(seq, "stamp-set", $"n must be 1-{MaxStampSet}");
                    }

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.StampSet, Seq = seq, Name = name, Count = n });
                }

                default:
                    return Fail(seq, "stamp", "usage: stamp set <name> [n=1] | stamp erase <name>");
            }
        }

        private static AutoTestParse ParseAssert(string seq, string[] a)
        {
            if (a.Length == 0)
                return Fail(seq, "assert", "assert needs stamp, step, guide or item");

            switch (a[0].ToLowerInvariant())
            {
                case "stamp":
                {
                    if (a.Length < 2 || a.Length > 3 || !NamePattern.IsMatch(a[1]))
                        return Fail(seq, "assert-stamp", "usage: assert stamp <name> [=n|>=n]");

                    if (!TryCmp(a.Length == 3 ? a[2] : null, out var cmp, out var n))
                        return Fail(seq, "assert-stamp", "bad comparator, use =n or >=n");

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.AssertStamp, Seq = seq, Name = a[1], Cmp = cmp, Count = n });
                }

                case "item":
                {
                    if (a.Length < 2 || a.Length > 3 || !uint.TryParse(a[1], NumberStyles.None, CultureInfo.InvariantCulture, out var wcid))
                        return Fail(seq, "assert-item", "usage: assert item <wcid> [=n|>=n]");

                    if (!TryCmp(a.Length == 3 ? a[2] : null, out var cmp, out var n))
                        return Fail(seq, "assert-item", "bad comparator, use =n or >=n");

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.AssertItem, Seq = seq, Wcid = wcid, Cmp = cmp, Count = n });
                }

                case "step":
                {
                    if (a.Length != 4 || !NamePattern.IsMatch(a[1]) || !NamePattern.IsMatch(a[2]))
                        return Fail(seq, "assert-step", "usage: assert step <guideId> <stepId|idx> done|notdone");

                    var want = a[3].ToLowerInvariant();

                    if (want != "done" && want != "notdone")
                        return Fail(seq, "assert-step", "last word must be done or notdone");

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.AssertStep, Seq = seq, GuideId = a[1], StepRef = a[2], WantDone = want == "done" });
                }

                case "guide":
                {
                    if (a.Length != 3 || !NamePattern.IsMatch(a[1]) || !string.Equals(a[2], "complete", StringComparison.OrdinalIgnoreCase))
                        return Fail(seq, "assert-guide", "usage: assert guide <guideId> complete");

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.AssertGuide, Seq = seq, GuideId = a[1] });
                }

                case "tracked":
                {
                    if (a.Length != 2 || !NamePattern.IsMatch(a[1]))
                        return Fail(seq, "assert-tracked", "usage: assert tracked <guideId|none>");

                    var none = string.Equals(a[1], "none", StringComparison.OrdinalIgnoreCase);

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.AssertTracked, Seq = seq, GuideId = none ? null : a[1], None = none });
                }

                default:
                    return Fail(seq, "assert", "assert needs stamp, step, guide or item");
            }
        }

        private static AutoTestParse ParseGoto(string seq, string[] a, bool navto = false)
        {
            if (a.Length == 0)
                return Fail(seq, "goto", "goto needs npc, step, set, loc or item");

            switch (a[0].ToLowerInvariant())
            {
                case "npc":
                    if (navto && a.Length >= 2 && a[1].Contains(','))
                        return ParseNpcList(seq, a);

                    return ParseWcidIndex(seq, "goto-npc", "goto npc", AutoTestOp.GotoNpc, a);

                case "item":
                    return ParseWcidIndex(seq, "goto-item", "goto item", AutoTestOp.GotoItem, a);

                case "step":
                {
                    if (a.Length != 3 || !NamePattern.IsMatch(a[1]) || !NamePattern.IsMatch(a[2]))
                        return Fail(seq, "goto-step", "usage: goto step <guideId> <stepId|idx>");

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.GotoStep, Seq = seq, GuideId = a[1], StepRef = a[2] });
                }

                case "loc":
                {
                    if (a.Length < 5 || a.Length > 6 || !TryHex(a[1], out var cell)
                        || !TryFloat(a[2], out var x) || !TryFloat(a[3], out var y) || !TryFloat(a[4], out var z))
                        return Fail(seq, "goto-loc", "usage: goto loc <cellHex> <x> <y> <z> [realm]");

                    int? realm = null;

                    if (a.Length == 6)
                    {
                        if (!TryInt(a[5], 0, 0x7FFF, out var r))
                            return Fail(seq, "goto-loc", "realm must be 0-32767");

                        realm = r;
                    }

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.GotoLoc, Seq = seq, Cell = cell, X = x, Y = y, Z = z, Realm = realm });
                }

                case "set":
                {
                    if (a.Length < 3 || a.Length > 4 || !NamePattern.IsMatch(a[1]) || !NamePattern.IsMatch(a[2]))
                        return Fail(seq, "goto-set", "usage: goto set <guideId> <setKey> [i=0]");

                    var idx = 0;

                    if (a.Length == 4)
                    {
                        var text = a[3].StartsWith("i=", StringComparison.OrdinalIgnoreCase) ? a[3].Substring(2) : a[3];

                        if (!TryInt(text, 0, 1000, out idx))
                            return Fail(seq, "goto-set", "i must be 0 or more");
                    }

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.GotoSet, Seq = seq, GuideId = a[1], SetKey = a[2], PlacementIndex = idx, PlacementIndexGiven = a.Length == 4 });
                }

                default:
                    return Fail(seq, "goto", "goto needs npc, step, set, loc or item");
            }
        }

        /// <summary><c>&lt;head&gt; &lt;wcid&gt; [i]</c>, the shape goto npc has always had. <paramref name="a"/> is the tokens after the first verb, so a[0] is the noun (npc, item) and a[1] the wcid.</summary>
        private static AutoTestParse ParseWcidIndex(string seq, string verb, string usageHead, AutoTestOp op, string[] a)
        {
            if (a.Length < 2 || a.Length > 3 || !uint.TryParse(a[1], NumberStyles.None, CultureInfo.InvariantCulture, out var wcid))
                return Fail(seq, verb, $"usage: {usageHead} <wcid> [i]");

            var idx = 0;

            if (a.Length == 3 && !TryInt(a[2], 0, 1000, out idx))
                return Fail(seq, verb, "i must be 0 or more");

            return Done(seq, new AutoTestCommand { Op = op, Seq = seq, Wcid = wcid, PlacementIndex = idx, PlacementIndexGiven = a.Length == 3 });
        }

        /// <summary>
        /// <c>navto npc &lt;wcid,wcid,..&gt;</c>: several wcids priced together, no index (an index names one wcid's stable order, so it stays single-wcid only).
        /// Strict: no empty element, no zero, no letters, at most <see cref="MaxNavtoWcids"/>. Repeats collapse to the first; a list that collapses to one
        /// wcid is the ordinary single-wcid command. Errors name goto (AsNavto swaps the word).
        /// </summary>
        private static AutoTestParse ParseNpcList(string seq, string[] a)
        {
            const string usage = "usage: goto npc <wcid> [i] | goto npc <wcid,wcid,..> (up to 8 wcids, no index)";

            if (a.Length != 2)
                return Fail(seq, "goto-npc", a.Length > 2 ? "an index goes with ONE wcid, not a list: " + usage : usage);

            var wcids = new List<uint>();

            foreach (var part in a[1].Split(','))
            {
                if (!uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var w) || w == 0)
                    return Fail(seq, "goto-npc", usage);

                if (!wcids.Contains(w))
                    wcids.Add(w);
            }

            if (wcids.Count > MaxNavtoWcids)
                return Fail(seq, "goto-npc", $"at most {MaxNavtoWcids} wcids: {usage}");

            return Done(seq, new AutoTestCommand { Op = AutoTestOp.GotoNpc, Seq = seq, Wcid = wcids[0], Wcids = wcids.Count > 1 ? wcids : Array.Empty<uint>() });
        }

        /// <summary><c>locate item &lt;wcid&gt; [i]</c> and <c>regen item &lt;wcid&gt; [i]</c>: the noun is "item" for now, the shape is goto npc's.</summary>
        private static AutoTestParse ParseItemVerb(string seq, string name, AutoTestOp op, string[] a)
        {
            if (a.Length == 0 || !string.Equals(a[0], "item", StringComparison.OrdinalIgnoreCase))
                return Fail(seq, name, $"{name} needs item");

            return ParseWcidIndex(seq, name + "-item", name + " item", op, a);
        }

        /// <summary>
        /// navto: the grammar IS goto's (the same parse, token for token); the result is the same command flagged to start a route. A failure keeps goto's
        /// message with the word navto in place of goto, under the reply verb navto.
        /// </summary>
        private static AutoTestParse AsNavto(string seq, AutoTestParse goto_)
        {
            if (!goto_.Ok)
                return Fail(seq, "navto", (goto_.Error ?? "bad arguments").Replace("goto ", "navto "));

            goto_.Command.Navto = true;
            return Done(seq, goto_.Command);
        }

        private static AutoTestParse ParseTrack(string seq, string[] a)
        {
            if (a.Length != 1 || !NamePattern.IsMatch(a[0]))
                return Fail(seq, "track", "usage: track <guideId|none>");

            var none = string.Equals(a[0], "none", StringComparison.OrdinalIgnoreCase);

            return Done(seq, new AutoTestCommand { Op = AutoTestOp.Track, Seq = seq, GuideId = none ? null : a[0], None = none });
        }

        private static AutoTestParse ParseCount(string seq, string verb, AutoTestOp op, string[] a, int max, bool allowNPrefix = false)
        {
            if (a.Length < 1 || a.Length > 2 || !uint.TryParse(a[0], NumberStyles.None, CultureInfo.InvariantCulture, out var wcid) || wcid == 0)
                return Fail(seq, verb, $"usage: {verb} <wcid> [n]");

            var n = 1;

            if (a.Length == 2)
            {
                var text = allowNPrefix && a[1].StartsWith("n=", StringComparison.OrdinalIgnoreCase) ? a[1].Substring(2) : a[1];

                if (!TryInt(text, 1, max, out n))
                    return Fail(seq, verb, $"n must be 1-{max}");
            }

            return Done(seq, new AutoTestCommand { Op = op, Seq = seq, Wcid = wcid, Count = n });
        }

        private static AutoTestParse ParseSnapshot(string seq, string[] a)
        {
            if (a.Length == 0)
                return Fail(seq, "snapshot", "snapshot needs inv or stamps");

            switch (a[0].ToLowerInvariant())
            {
                case "inv":
                    return a.Length == 1
                        ? Done(seq, new AutoTestCommand { Op = AutoTestOp.SnapshotInv, Seq = seq })
                        : Fail(seq, "snapshot-inv", "snapshot inv takes no filter");

                case "stamps":
                {
                    if (a.Length > 2 || (a.Length == 2 && !NamePattern.IsMatch(a[1])))
                        return Fail(seq, "snapshot-stamps", "usage: snapshot stamps [guideId|prefix]");

                    return Done(seq, new AutoTestCommand { Op = AutoTestOp.SnapshotStamps, Seq = seq, Filter = a.Length == 2 ? a[1] : null });
                }

                default:
                    return Fail(seq, "snapshot", "snapshot needs inv or stamps");
            }
        }

        // ---- token helpers -------------------------------------------------------------------------------------------

        /// <summary>"=n" exact, ">=n" at least, null (nothing typed) at least 1.</summary>
        private static bool TryCmp(string token, out AutoTestCmp cmp, out int n)
        {
            cmp = AutoTestCmp.AtLeast;
            n = 1;

            if (token == null)
                return true;

            string number;

            if (token.StartsWith(">=", StringComparison.Ordinal))
            {
                number = token.Substring(2);
            }
            else if (token.StartsWith("=", StringComparison.Ordinal))
            {
                cmp = AutoTestCmp.Equal;
                number = token.Substring(1);
            }
            else
                return false;

            return TryInt(number, 0, int.MaxValue, out n);
        }

        private static bool TryInt(string s, int min, int max, out int value)
            => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

        private static bool TryFloat(string s, out float value)
            => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool TryHex(string s, out uint value)
        {
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(2);

            return uint.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryWcidList(string s, out List<uint> wcids)
        {
            wcids = new List<uint>();

            foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var w) || w == 0)
                    return false;

                wcids.Add(w);
            }

            return wcids.Count > 0 && wcids.Count <= MaxIds;
        }

        private static string Clip(string s) => s.Length <= 20 ? s : s.Substring(0, 20);

        private static AutoTestParse Done(string seq, AutoTestCommand cmd) => new AutoTestParse { Seq = seq, Verb = cmd.Verb, Command = cmd };

        private static AutoTestParse Fail(string seq, string verb, string error) => new AutoTestParse { Seq = seq, Verb = verb, Error = error };
    }
}
