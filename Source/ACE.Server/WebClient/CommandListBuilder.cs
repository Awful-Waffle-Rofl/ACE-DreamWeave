using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using ACE.Entity.Enum;
using ACE.Server.Command;

namespace ACE.Server.WebCommandList
{
    /// <summary>
    /// Pure builder and parser for the DreamWeave command list, contract v1 (Docs/WebClient/command-list-v1.md).
    /// Nothing here touches a session or the network.
    /// </summary>
    public static class CommandListBuilder
    {
        public const uint Version = 1;

        /// <summary>
        /// Whether a request body (everything after the opcode) is acted on: at least a u32 version, and the version
        /// is not 0. Extra trailing bytes are ignored. Never throws.
        /// </summary>
        public static bool TryParseRequest(ReadOnlySpan<byte> payload, out uint version)
        {
            version = 0;

            if (payload.Length < 4)
                return false;

            var v = BinaryPrimitives.ReadUInt32LittleEndian(payload);
            if (v == 0)
                return false;

            version = v;
            return true;
        }

        /// <summary>
        /// The commands a session at <paramref name="access"/> may use: the same filter as @acecommands for a session
        /// (access at or below the session's, never a console-only command), distinct by name ignoring case (first
        /// wins), sorted by name ordinal-ignore-case.
        /// </summary>
        public static List<CommandHandlerAttribute> Select(AccessLevel access, IEnumerable<CommandHandlerInfo> commands)
        {
            var result = new List<CommandHandlerAttribute>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (commands == null)
                return result;

            foreach (var info in commands)
            {
                var a = info?.Attribute;

                if (a == null || string.IsNullOrEmpty(a.Command))
                    continue;

                if (a.Access > access || (a.Flags & CommandHandlerFlag.ConsoleInvoke) != 0)
                    continue;

                if (seen.Add(a.Command))
                    result.Add(a);
            }

            result.Sort((x, y) => string.Compare(x.Command, y.Command, StringComparison.OrdinalIgnoreCase));
            return result;
        }

        /// <summary>Compact JSON: {"v":1,"commands":[{"name","usage","description","access"}...]}.</summary>
        public static string BuildJson(AccessLevel access, IEnumerable<CommandHandlerInfo> commands)
        {
            using var stream = new MemoryStream();

            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                w.WriteStartObject();
                w.WriteNumber("v", Version);
                w.WriteStartArray("commands");

                foreach (var a in Select(access, commands))
                {
                    w.WriteStartObject();
                    w.WriteString("name", a.Command);
                    w.WriteString("usage", a.Usage ?? "");
                    w.WriteString("description", a.Description ?? "");
                    w.WriteString("access", a.Access.ToString());
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
    }
}
