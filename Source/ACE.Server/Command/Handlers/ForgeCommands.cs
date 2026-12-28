using System;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Network;
using ACE.Server.RefireStations;
using ACE.Server.WorldObjects;

namespace ACE.Server.Command.Handlers
{
    public enum ForgeCommandKind
    {
        Usage,
        NoHammer,
        Forge,
    }

    public sealed class ForgeCommandResult
    {
        public ForgeCommandKind Kind { get; set; }

        public MaterialType Material { get; set; }

        /// <summary>Hammers asked for; null means "all" (as many as possible).</summary>
        public int? Count { get; set; }
    }

    /// <summary>What the command core needs from the player; the live implementation wraps a Player, a test supplies a fake.</summary>
    internal interface IForgeCommandTarget
    {
        void Tell(string text);

        void Forge(MaterialType material, int? count);
    }

    /// <summary>
    /// /forge &lt;material&gt; [count|all] (Docs/MuleVendor/2026-11-28-bulk-salvage-withdraw.md, Part B): forge Hammers
    /// from full salvage bags in the pack, anywhere, 5 Trade Notes each, behind one confirmation. Thin by the house
    /// pattern: a pure parse, then a dispatch over <see cref="IForgeCommandTarget"/>; the work is
    /// Entity.SalvageForgeBatch, shared with the Salvage Forge NPC's give path.
    ///
    /// GRAMMAR. The last token is the count when it is a positive whole number or "all"; everything before it is the
    /// material, parsed by Entity.SalvageMaterialNames. With no count a bare "/forge tiger eye" forges EXACTLY ONE
    /// Hammer (owner ruling 2026-11-28). A last token that is a number but not a positive int (0, -3, or too large) is a usage
    /// error rather than part of the material name, because the material parser drops non-letters and would
    /// otherwise read "tiger eye 0" as "tiger eye". For the same reason any digit left in the material text
    /// ("/forge 3 tiger eye") is a usage error.
    /// </summary>
    public static class ForgeCommands
    {
        internal const string UsageMessage =
            "Usage: /forge <material> [count|all] - forge Hammers from full salvage bags in your pack, 5 Trade Notes each. " +
            "Materials: tiger eye, obsidian, tourmaline, amethyst, serpentine, green jade, steel, iron, granite, brass, mahogany, green garnet, velvet.";

        [CommandHandler("forge", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, 0,
            "Forge Hammers from full salvage bags in your pack.",
            "<material> [count|all]")]
        public static void HandleForge(Session session, params string[] parameters)
        {
            var player = session.Player;

            if (player == null)
                return;

            Dispatch(Parse(parameters), new PlayerTarget(player));
        }

        /// <summary>
        /// Pure recognition of a leading "/forge", the same rules as MuleCommands.IsMuleSlashCommand: acclient sends a
        /// command it does not ship with as ordinary local chat, so GameActionTalk rewrites this one onto the "@" path
        /// before the chat fallthrough. "/forgeX" is left alone as ordinary chat.
        /// </summary>
        internal static bool IsForgeSlashCommand(string message)
        {
            const string word = "/forge";

            if (string.IsNullOrEmpty(message) || !message.StartsWith(word, StringComparison.OrdinalIgnoreCase))
                return false;

            return message.Length == word.Length || char.IsWhiteSpace(message[word.Length]);
        }

        /// <summary>Pure. See the class remarks for the grammar.</summary>
        public static ForgeCommandResult Parse(string[] parameters)
        {
            var tokens = (parameters ?? Array.Empty<string>())
                .Where(p => p != null)
                .SelectMany(p => p.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                .ToList();

            if (tokens.Count == 0)
                return Usage();

            int? count = 1;
            var last = tokens[tokens.Count - 1];

            if (string.Equals(last, "all", StringComparison.OrdinalIgnoreCase))
            {
                count = null;
                tokens.RemoveAt(tokens.Count - 1);
            }
            else if (IsNumberToken(last))
            {
                if (!int.TryParse(last, out var n) || n < 1)
                    return Usage();

                count = n;
                tokens.RemoveAt(tokens.Count - 1);
            }

            var materialText = string.Join(" ", tokens);

            // A digit left in the material ("/forge 3 tiger eye") is a misplaced count. The material parser drops
            // non-letters and would read it as "tiger eye", forging one instead of three, so it is a usage error.
            if (tokens.Count == 0 || materialText.Any(char.IsDigit) || !SalvageMaterialNames.TryParse(materialText, out var material))
                return Usage();

            if (!SalvageMaterialNames.IsForgeable(material))
                return new ForgeCommandResult { Kind = ForgeCommandKind.NoHammer, Material = material };

            return new ForgeCommandResult { Kind = ForgeCommandKind.Forge, Material = material, Count = count };
        }

        private static ForgeCommandResult Usage() => new ForgeCommandResult { Kind = ForgeCommandKind.Usage };

        /// <summary>Digits with an optional leading sign: a count, valid or not, never part of a material name.</summary>
        private static bool IsNumberToken(string token)
        {
            var digits = token.Length > 0 && (token[0] == '-' || token[0] == '+') ? token.Substring(1) : token;

            return digits.Length > 0 && digits.All(char.IsDigit);
        }

        internal static void Dispatch(ForgeCommandResult result, IForgeCommandTarget target)
        {
            switch (result.Kind)
            {
                case ForgeCommandKind.Forge:
                    target.Forge(result.Material, result.Count);
                    return;

                case ForgeCommandKind.NoHammer:
                    target.Tell(SalvageForgeBatch.NoHammerMessage(result.Material));
                    return;

                default:
                    target.Tell(UsageMessage);
                    return;
            }
        }

        private sealed class PlayerTarget : IForgeCommandTarget
        {
            private readonly Player player;

            public PlayerTarget(Player player) => this.player = player;

            public void Tell(string text) => RefireStationCommon.SendCraftMessage(player, text);

            public void Forge(MaterialType material, int? count) => player.HandleActionForge(material, count);
        }
    }
}
