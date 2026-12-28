using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using ACE.Entity;
using ACE.Entity.Models;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.WorldEvents;

namespace ACE.Server.WebCharacterSelect
{
    /// <summary>
    /// The facts one character summary is built from, read once from an <see cref="IPlayer"/> by
    /// <see cref="CharacterSummaryFacts.From"/> so the JSON builder stays pure and testable.
    /// </summary>
    public sealed class CharacterSummaryFacts
    {
        public uint Guid { get; init; }
        public string Name { get; init; }
        public int Level { get; init; }
        public int Heritage { get; init; }
        public int Gender { get; init; }
        public string Template { get; init; }

        /// <summary>The character's saved (offline) or live (online) location; null when unknown.</summary>
        public Position Location { get; init; }

        /// <summary>PropertyFloat.LogoffTimestamp as stored: unix seconds, possibly in the FUTURE (a PK-delayed logout stamps now + pk_timer).</summary>
        public double? LogoffTimestamp { get; init; }

        /// <summary>PropertyFloat.OfflineExperienceBonusRemaining as stored, in seconds (absent reads as 0).</summary>
        public double OfflineBonusRemaining { get; init; }

        /// <summary>PropertyBool.OfflineExperienceBonusDisabled as stored: the player opted out of the offline bonus (/offlinebonus off). Absent reads as false.</summary>
        public bool OfflineBonusDisabled { get; init; }

        /// <summary>PropertyString.WebLookSnapshot as stored; null when absent.</summary>
        public string LookSnapshot { get; init; }

        /// <summary>PropertyString.WebHeldSnapshot as stored; null when absent.</summary>
        public string HeldSnapshot { get; init; }

        /// <summary>True when the summary was taken from the live, in-world Player rather than the stored character.</summary>
        public bool IsOnline { get; init; }

        /// <summary>
        /// Reads the facts from whatever PlayerManager holds for the character: the live <see cref="WorldObjects.Player"/>
        /// while it is online (including the moments a logout is still finishing), otherwise the
        /// <see cref="OfflinePlayer"/>. No database access: both read their in-memory biota under its own lock.
        /// </summary>
        public static CharacterSummaryFacts From(IPlayer player)
        {
            Position location = null;
            var isOnline = false;

            switch (player)
            {
                case WorldObjects.Player live:
                    location = live.Location;
                    isOnline = true;
                    break;

                case OfflinePlayer offline:
                    location = offline.Biota.GetPosition(ACE.Entity.Enum.Properties.PositionType.Location, offline.BiotaDatabaseLock);
                    break;
            }

            return new CharacterSummaryFacts
            {
                Guid = player.Guid.Full,
                Name = player.Name,
                Level = player.Level ?? 0,
                Heritage = player.Heritage ?? 0,
                Gender = player.Gender ?? 0,
                Template = player.GetProperty(PropertyString.Template),
                Location = location,
                LogoffTimestamp = player.GetProperty(PropertyFloat.LogoffTimestamp),
                OfflineBonusRemaining = player.GetProperty(PropertyFloat.OfflineExperienceBonusRemaining) ?? 0,
                OfflineBonusDisabled = player.GetProperty(PropertyBool.OfflineExperienceBonusDisabled) ?? false,
                LookSnapshot = player.GetProperty(PropertyString.WebLookSnapshot),
                HeldSnapshot = player.GetProperty(PropertyString.WebHeldSnapshot),
                IsOnline = isOnline,
            };
        }
    }

    /// <summary>The offline-bonus tunables a summary projects with: offline_bonus_enabled, offline_bonus_multiplier, offline_bonus_max_seconds.</summary>
    public readonly struct OfflineBonusSettings
    {
        public bool Enabled { get; }
        public double Multiplier { get; }
        public long MaxSeconds { get; }

        public OfflineBonusSettings(bool enabled, double multiplier, long maxSeconds)
        {
            Enabled = enabled;
            Multiplier = multiplier;
            MaxSeconds = maxSeconds;
        }
    }

    /// <summary>
    /// Pure builder for the character-summaries v1 JSON (Docs/WebClient/character-summaries-v1.md). Every input is
    /// a parameter, so the output is fully determined by them; nothing here reads PropertyManager, the database or
    /// the clock.
    /// </summary>
    public static class CharacterSummaryBuilder
    {
        public const int ContractVersion = 1;

        /// <summary>The whole response body when web_character_summaries_enabled is false.</summary>
        public const string DisabledJson = "{\"v\":1,\"enabled\":false,\"characters\":[]}";

        // Relaxed escaping keeps apostrophes and non-ASCII names readable. Safe here: the JSON is never embedded in
        // HTML or script by the server, and quotes, backslashes and control characters are still escaped.
        private static readonly JsonWriterOptions WriterOptions = new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Indented = false,
        };

        public static string Build(IReadOnlyList<CharacterSummaryFacts> characters, double nowUnix, OfflineBonusSettings bonus, IReadOnlyList<WorldEventTown> towns)
        {
            using var stream = new MemoryStream();

            using (var w = new Utf8JsonWriter(stream, WriterOptions))
            {
                w.WriteStartObject();
                w.WriteNumber("v", ContractVersion);
                w.WriteBoolean("enabled", true);
                w.WriteStartArray("characters");

                if (characters != null)
                {
                    foreach (var c in characters)
                    {
                        if (c != null)
                            WriteCharacter(w, c, nowUnix, bonus, towns);
                    }
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static void WriteCharacter(Utf8JsonWriter w, CharacterSummaryFacts c, double nowUnix, OfflineBonusSettings bonus, IReadOnlyList<WorldEventTown> towns)
        {
            w.WriteStartObject();
            w.WriteNumber("guid", c.Guid);
            w.WriteString("name", c.Name ?? "");
            w.WriteNumber("level", c.Level);
            w.WriteNumber("heritage", c.Heritage);
            w.WriteNumber("gender", c.Gender);
            WriteStringOrNull(w, "template", string.IsNullOrEmpty(c.Template) ? null : c.Template);

            var indoors = c.Location?.Indoors ?? false;
            var nearest = c.Location == null ? null : WorldEventTownIndex.Nearest(c.Location, towns);
            WriteStringOrNull(w, "town", nearest?.Town.Name);
            w.WriteBoolean("indoors", indoors);

            var lastPlayed = LastPlayedUnix(c, nowUnix);
            if (lastPlayed.HasValue)
                w.WriteNumber("last_played_unix", lastPlayed.Value);
            else
                w.WriteNull("last_played_unix");

            var projected = ProjectOfflineBonusSeconds(c, nowUnix, bonus);
            w.WriteStartObject("offline_bonus");
            w.WriteBoolean("enabled", bonus.Enabled);
            w.WriteNumber("multiplier", double.IsFinite(bonus.Multiplier) ? bonus.Multiplier : 0);
            w.WriteNumber("seconds", projected);
            w.WriteBoolean("disabled", c.OfflineBonusDisabled);
            w.WriteEndObject();

            if (WebLookSnapshot.TryDecode(c.LookSnapshot, out var look))
                WriteLook(w, look, WebHeldSnapshot.TryDecode(c.HeldSnapshot, out var held) ? held : null);
            else
                w.WriteNull("look");

            w.WriteEndObject();
        }

        private static void WriteLook(Utf8JsonWriter w, WebLook look, IReadOnlyList<WebHeldItem> held)
        {
            w.WriteStartObject("look");
            w.WriteNumber("setup", look.SetupId);
            w.WriteNumber("motion", look.MotionTableId);
            w.WriteNumber("palette", look.PaletteId);

            w.WriteStartArray("sub_palettes");
            foreach (var (id, offset, length) in look.SubPalettes)
            {
                w.WriteStartObject();
                w.WriteNumber("id", id);
                w.WriteNumber("offset", offset);
                w.WriteNumber("length", length);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("texture_changes");
            foreach (var (part, oldTexture, newTexture) in look.TextureChanges)
            {
                w.WriteStartObject();
                w.WriteNumber("part", part);
                w.WriteNumber("old", oldTexture);
                w.WriteNumber("new", newTexture);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("anim_parts");
            foreach (var (part, model) in look.AnimParts)
            {
                w.WriteStartObject();
                w.WriteNumber("part", part);
                w.WriteNumber("model", model);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            // Optional and additive: present only when the character holds something, so a character holding nothing
            // serializes byte-for-byte as before.
            if (held != null && held.Count > 0)
            {
                w.WriteStartArray("held");
                foreach (var item in held)
                    WriteHeld(w, item);
                w.WriteEndArray();
            }

            w.WriteEndObject();
        }

        private static void WriteHeld(Utf8JsonWriter w, WebHeldItem item)
        {
            w.WriteStartObject();
            w.WriteNumber("loc", item.Loc);
            w.WriteNumber("placement", item.Placement);
            w.WriteNumber("setup", item.SetupId);
            w.WriteNumber("scale", item.Scale);
            w.WriteNumber("palette", item.PaletteId);

            w.WriteStartArray("sub_palettes");
            foreach (var (id, offset, length) in item.SubPalettes)
            {
                w.WriteStartObject();
                w.WriteNumber("id", id);
                w.WriteNumber("offset", offset);
                w.WriteNumber("length", length);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("texture_changes");
            foreach (var (part, oldTexture, newTexture) in item.TextureChanges)
            {
                w.WriteStartObject();
                w.WriteNumber("part", part);
                w.WriteNumber("old", oldTexture);
                w.WriteNumber("new", newTexture);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("anim_parts");
            foreach (var (part, model) in item.AnimParts)
            {
                w.WriteStartObject();
                w.WriteNumber("part", part);
                w.WriteNumber("model", model);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }

        private static void WriteStringOrNull(Utf8JsonWriter w, string name, string value)
        {
            if (value == null)
                w.WriteNull(name);
            else
                w.WriteString(name, value);
        }

        /// <summary>
        /// Unix seconds the character was last played. An online character is being played now. An offline one
        /// reports its LogoffTimestamp, clamped to now: a PK-delayed logout stamps now + pk_timer (Player.LogOut), so
        /// a stored value can sit in the future. No logoff ever recorded (a brand-new character) is null.
        /// </summary>
        public static long? LastPlayedUnix(CharacterSummaryFacts c, double nowUnix)
        {
            if (c.IsOnline)
                return (long)Math.Floor(nowUnix);

            var logoff = c.LogoffTimestamp ?? 0;

            if (!(logoff > 0) || !double.IsFinite(logoff))
                return null;

            return (long)Math.Floor(Math.Min(logoff, nowUnix));
        }

        /// <summary>
        /// The bank the character would hold if it logged in at <paramref name="nowUnix"/>, in whole seconds.
        /// Offline: the offline gap exactly as Player.AccrueOfflineBonus measures it (0 without a positive logoff,
        /// and 0 for a logoff in the future), handed to <see cref="OfflineBonus.Accrue"/> itself, so an over-cap bank
        /// (the Allegiance Avatar's Blessing) stays over the cap here too. Online: the live bank, which the player's
        /// own heartbeat reconciles. Disabled: the stored bank, unprojected, because a disabled system accrues nothing.
        /// </summary>
        public static long ProjectOfflineBonusSeconds(CharacterSummaryFacts c, double nowUnix, OfflineBonusSettings bonus)
        {
            var bank = c.OfflineBonusRemaining;

            if (bonus.Enabled && !c.IsOnline)
            {
                var logoff = c.LogoffTimestamp ?? 0;
                var offlineSeconds = (logoff > 0 && nowUnix > logoff) ? nowUnix - logoff : 0;

                bank = OfflineBonus.Accrue(bank, offlineSeconds, bonus.MaxSeconds);
            }

            if (!(bank > 0) || !double.IsFinite(bank))
                return 0;

            return (long)Math.Floor(bank);
        }
    }
}
