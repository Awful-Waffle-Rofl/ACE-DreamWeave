using System;
using System.Globalization;

using ACE.Server.WorldObjects;

namespace ACE.Server.Pins
{
    /// <summary>A parsed /pin line: either a list request or a request body for Player.RequestPin.</summary>
    public readonly record struct PinCommand(bool IsList, PinRequestBody Request);

    /// <summary>Pure parser for the /pin command line (arguments after the command word).</summary>
    public static class PinCommandParser
    {
        public const string HelpText =
            "/pin here [label] - pin where you stand\n" +
            "/pin target [label] - pin your selected target\n" +
            "/pin <NS> <EW> [label] - pin map coordinates, e.g. /pin 42.1N 33.6E Hub\n" +
            "/pin list - show your pins\n" +
            "/pin clear <n|all> - remove pin n, or all your own pins\n" +
            "/pin hide <n> | /pin show <n> - hide or show pin n on the web map\n" +
            "/pin rename <n> <label> - rename pin n";

        public const string Usage = "Usage: /pin here|target|list|clear|hide|show|rename, or /pin <NS> <EW> [label]. Example: /pin 42.1N 33.6E Hub";
        public const string BadSlotMessage = "Pin slot must be a number from 1 to 5.";
        public const string OffMapMessage = "Those coordinates are off the map.";

        public static bool TryParse(string[] args, out PinCommand cmd, out string error)
        {
            cmd = default;
            error = Usage;

            if (args == null || args.Length == 0)
                return false;

            switch (args[0].ToLowerInvariant())
            {
                case "list":
                    cmd = new PinCommand(true, default);
                    error = null;
                    return true;

                case "here":
                    return Done(PinOp.SetHere, 0, Join(args, 1), out cmd, out error);

                case "target":
                    return Done(PinOp.SetTarget, 0, Join(args, 1), out cmd, out error);

                case "clear":
                    if (args.Length == 2 && args[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                        return Done(PinOp.ClearAllPlayer, 0, "", out cmd, out error);
                    return Slot(args, 2, PinOp.Clear, false, out cmd, out error);

                case "hide":
                    return Slot(args, 2, PinOp.Hide, false, out cmd, out error);

                case "show":
                    return Slot(args, 2, PinOp.Unhide, false, out cmd, out error);

                case "rename":
                    return Slot(args, 3, PinOp.Rename, true, out cmd, out error);
            }

            return TryMap(args, out cmd, out error);
        }

        private static bool Slot(string[] args, int minLength, PinOp op, bool needsLabel, out PinCommand cmd, out string error)
        {
            cmd = default;
            error = Usage;

            if (args.Length < 2)
                return false;

            if (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var slot) || slot < 1 || slot > PinBook.SlotCount)
            {
                error = BadSlotMessage;
                return false;
            }

            if (args.Length < minLength || (!needsLabel && args.Length > minLength))
            {
                error = Usage;
                return false;
            }

            return Done(op, slot, needsLabel ? Join(args, 2) : "", out cmd, out error);
        }

        private static bool TryMap(string[] args, out PinCommand cmd, out string error)
        {
            cmd = default;
            error = Usage;

            args = SplitComma(args);

            if (args.Length < 2 || !Axis(args[0], out var a, out var aIsNs) || !Axis(args[1], out var b, out var bIsNs) || aIsNs == bIsNs)
                return false;

            var ns = aIsNs ? a : b;
            var ew = aIsNs ? b : a;

            if (!Player.MapCoordsInRange(ns, ew))
            {
                error = OffMapMessage;
                return false;
            }

            cmd = new PinCommand(false, new PinRequestBody(PinOp.SetMap, 0, 0, ns, ew, Join(args, 2)));
            error = null;
            return true;
        }

        /// <summary>
        /// Accepts the "42.1N, 33.6E" form GetMapCoordStr prints: a comma after the first coordinate, with or without a space.
        /// Only the first token is touched, so a comma in the label is kept.
        /// </summary>
        private static string[] SplitComma(string[] args)
        {
            var comma = args[0].IndexOf(',');

            if (comma < 0)
                return args;

            var rest = args[0].Substring(comma + 1);
            var list = new System.Collections.Generic.List<string> { args[0].Substring(0, comma) };

            if (rest.Length > 0)
                list.Add(rest);

            for (var i = 1; i < args.Length; i++)
                list.Add(args[i]);

            return list.ToArray();
        }

        /// <summary>"42.1N" -> 42.1 (north-south axis); "33.6W" -> -33.6 (east-west axis). The letter is required.</summary>
        private static bool Axis(string token, out float value, out bool isNorthSouth)
        {
            value = 0;
            isNorthSouth = false;

            if (token.Length < 2)
                return false;

            var letter = char.ToUpperInvariant(token[token.Length - 1]);

            if (letter != 'N' && letter != 'S' && letter != 'E' && letter != 'W')
                return false;

            if (!char.IsDigit(token[0]) && token[0] != '.')
                return false;

            if (!float.TryParse(token.Substring(0, token.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return false;

            isNorthSouth = letter == 'N' || letter == 'S';

            if (letter == 'S' || letter == 'W')
                value = -value;

            return true;
        }

        private static string Join(string[] args, int from) => args.Length > from ? string.Join(" ", args, from, args.Length - from) : "";

        private static bool Done(PinOp op, int slot, string label, out PinCommand cmd, out string error)
        {
            cmd = new PinCommand(false, new PinRequestBody(op, (byte)slot, 0, 0, 0, label));
            error = null;
            return true;
        }
    }
}
