using System.Collections.Generic;

using ACE.Entity;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// Everything /worldevent start (WP-07) hands the manager: the axis ids to compose from, where the
    /// event is anchored, and the per-run timer overrides. Plain data, no behaviour.
    ///
    /// Either <see cref="AnchorId"/> (a loaded AnchorDef: a city in anchors.json) or <see cref="AnchorPosition"/> plus
    /// <see cref="AnchorLabel"/> (the "--here" path, P0/P1) must be present; the composer refuses otherwise.
    /// </summary>
    public class WorldEventRequest
    {
        /// <summary>A field-for-field copy with its own <see cref="FamilyIds"/> list, so a caller can pin axes on it without writing to the original.</summary>
        internal WorldEventRequest Copy()
        {
            var copy = (WorldEventRequest)MemberwiseClone();
            copy.FamilyIds = new List<string>(FamilyIds ?? new List<string>());
            copy.WarlordIds = WarlordIds == null ? null : new List<string>(WarlordIds);
            return copy;
        }

        public string SourceId { get; set; }

        /// <summary>
        /// Set when an Allegiance Avatar's private event starts this run (Avatar phase 1, Task 12); null for every
        /// ordinary run. XP earned during a private Avatar event never feeds an Avatar.
        /// </summary>
        public uint? AvatarId { get; set; }

        /// <summary>
        /// True (the default) sends the run's announcements server-wide. False, with <see cref="AvatarId"/> set, keeps them to the
        /// Avatar's allegiance and out of Discord (a quiet private event).
        /// </summary>
        public bool AnnounceServerWide { get; set; } = true;

        /// <summary>
        /// The Favor an Avatar's private event reserved (Task 12). The run commits it when it first reaches Active and releases it
        /// if it ends before that. Zero for every ordinary run.
        /// </summary>
        public ulong AvatarFavorPrice { get; set; }

        /// <summary>
        /// The Avatar's bound monarch at purchase (null for an ordinary run). Seeds the run's monarch so a quiet private event can tell
        /// members from outsiders even if the Avatar is unbound before the first announcement resolves it.
        /// </summary>
        public uint? AvatarMonarchGuid { get; set; }

        /// <summary>
        /// Who called an Avatar's event, as it reads after "Called by " ("the allegiance Iron Order", "Asheron's allegiance"); null
        /// when unknown and for an ordinary run. Fixed at purchase, so the start and the outcome name the same allegiance even if
        /// the Avatar changes hands mid-run. Only an announced event speaks it (<see cref="WorldEvent.NameCaller"/>).
        /// </summary>
        public string AvatarCallerLabel { get; set; }

        /// <summary>
        /// The composed families, in slot order (two-family composition, 2026-08-29). One or two ids; the
        /// composer refuses three or more, and refuses a duplicate. Empty means "not pinned" - which is a
        /// refusal on the ordinary path ("missing --family") and the signal to ROLL a pair on the random
        /// path.
        ///
        /// Never null: the <see cref="FamilyId"/> proxy below writes through to this list.
        /// </summary>
        public List<string> FamilyIds { get; set; } = new List<string>();

        /// <summary>
        /// The FIRST composed family. A get/set proxy over <see cref="FamilyIds"/>[0], kept because a
        /// single-family request is still the common case and every caller and test that predates
        /// two-family composition sets one id. Setting a value replaces element 0 (leaving a second id
        /// alone); setting null or blank clears the whole list, since the only meaning that has is "no
        /// family pinned".
        /// </summary>
        public string FamilyId
        {
            get => FamilyIds != null && FamilyIds.Count > 0 ? FamilyIds[0] : null;

            set
            {
                FamilyIds ??= new List<string>();

                if (string.IsNullOrWhiteSpace(value))
                    FamilyIds.Clear();
                else if (FamilyIds.Count == 0)
                    FamilyIds.Add(value);
                else
                    FamilyIds[0] = value;
            }
        }

        public string BossId { get; set; }
        public string GoalId { get; set; }
        public string RewardId { get; set; }

        /// <summary>
        /// "/worldevent start random" (TECH-DESIGN 5.3). When set, <see cref="WorldEventComposer.TryCompose"/>
        /// fills in whichever of SourceId/FamilyId/GoalId/BossId this request left blank with a randomly
        /// chosen, mutually compatible pick before composing. Any axis already set here is honoured as a
        /// pin - "start random --source ambush" only ever rolls the rest.
        /// </summary>
        public bool Random { get; set; }

        public string AnchorId { get; set; }

        /// <summary>The "--here" anchor: the invoking admin's position.</summary>
        public Position AnchorPosition { get; set; }

        /// <summary>Display name for the "--here" anchor, used in announcement flavour text.</summary>
        public string AnchorLabel { get; set; }

        /// <summary>
        /// The synthetic anchor id an <see cref="AnchorPosition"/> run is logged under ("anchor=" in the
        /// fixed compose line). Null, the in-game value, means <see cref="WorldEventComposer.HereAnchorId"/>;
        /// the web Admin panel passes <see cref="WorldEventComposer.WebAnchorId"/> so a web-started run is
        /// identifiable from the log alone. Ignored when <see cref="AnchorId"/> names a loaded anchor.
        /// </summary>
        public string PositionAnchorId { get; set; }

        /// <summary>
        /// When non-null, the only source ids this request may compose (Docs/AdminPanel/WORLD-EVENTS-START.md).
        /// A random composition searches only these; an explicit source outside the set is refused. Null, the
        /// in-game value, allows every loaded source.
        /// </summary>
        public IReadOnlyCollection<string> AllowedSourceIds { get; set; }

        /// <summary>Who asked for this run, for the audit and log lines.</summary>
        public string Invoker { get; set; }

        /// <summary>
        /// The hazard for this run: null = the source default; "random" = any kind; "none" = no hazard; or one of
        /// "wisps" | "balls" | "rain". Validated where the request is accepted, not here.
        /// </summary>
        public string Hazard { get; set; }

        /// <summary>
        /// The pinned element of the run (--element): fire | acid | frost | lightning | earth, lowercase, or null = the source's own
        /// roll. A source with styleElements shows the matching decor colour; see <see cref="WorldEventElementPin"/>. Validated where
        /// the request is accepted and again by the composer.
        /// </summary>
        public string Element { get; set; }

        /// <summary>
        /// The pinned warlords of a Battle (--warlords a,b): two named-boss ids, side A first, or null = the random draw. Battle-only;
        /// a pinned boss may be manualOnly. See <see cref="Battle.WorldEventWarlordPin"/>. Validated where the request is accepted and
        /// again by the composer.
        /// </summary>
        public List<string> WarlordIds { get; set; }

        /// <summary>Compose and report, stage nothing.</summary>
        public bool DryRun { get; set; }

        /// <summary>Seconds between the start announcement and the event going Active. 0 is allowed.</summary>
        public int AnnounceLeadSeconds { get; set; } = WorldEvent.DefaultAnnounceLeadSeconds;

        /// <summary>
        /// The run's EXPLICIT maximum length in seconds, or null when none was given (the default for every
        /// start path today: no command flag sets it). Null resolves to the larger of
        /// <see cref="WorldEvent.DefaultMaxDurationSeconds"/> and the goal's maxDurationSeconds; an explicit value
        /// always wins over the goal's, shorter or longer. 0 or negative means "no limit" to the timers.
        /// See <see cref="WorldEvent.ResolveMaxDuration"/>.
        /// </summary>
        public int? MaxDurationSeconds { get; set; }

        /// <summary>
        /// The floor on how long the run lasts, from the moment it goes Active (TECH-DESIGN 2.15). Set by
        /// "--min-duration &lt;seconds&gt;". 0 = no completion hold (the default); the champion, hazard ramp and wave suppression pace on
        /// <see cref="WorldEvent.DefaultPacingSeconds"/> instead (<see cref="WorldEvent.PacingSeconds"/>). Anything at or above
        /// the effective maximum (<see cref="MaxDurationSeconds"/>, else the default or goal value) is refused at start, never clamped.
        /// </summary>
        public int MinDurationSeconds { get; set; } = WorldEvent.DefaultMinDurationSeconds;

        public int AbandonAfterSeconds { get; set; } = WorldEvent.DefaultAbandonAfterSeconds;

        public int WipeGraceSeconds { get; set; } = WorldEvent.DefaultWipeGraceSeconds;

        /// <summary>
        /// Seconds between the teaser broadcast and Stage(). null (the default) means "use the
        /// world_events_teaser_lead_seconds tunable"; 0 disables the teaser and stages immediately, which is
        /// exactly the pre-teaser behaviour.
        /// </summary>
        public int? TeaserLeadSeconds { get; set; }
    }
}
