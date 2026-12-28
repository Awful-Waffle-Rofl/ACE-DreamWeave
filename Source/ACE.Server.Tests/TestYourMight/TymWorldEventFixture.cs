using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Objectives;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// A run with a live presence window and a settable clock, built the way WorldEventPresencePayoutTests builds one:
    /// the presence sampler and the clock are seams, so a test decides who is "inside" at every tick without a landblock.
    /// </summary>
    internal sealed class TymWorldEventFixture
    {
        public const double T0 = 1_700_000_000d;
        public const uint Coal = 1003850;

        public double Clock = T0;
        public readonly List<PresenceSample> Samples = new List<PresenceSample>();
        public WorldEvent Event;
        public Position Anchor;

        private sealed class OpenObjective : IWorldEventObjective
        {
            public bool IsComplete => false;
            public string ProgressText => "";
            public void OnCreatureDied(Creature creature, DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager) { }
            public void Tick(double now) { }
            public WorldEventMvp Mvp() => WorldEventMvp.None;
        }

        public static TymWorldEventFixture Build(uint coalWcid = Coal, uint consolationCrateWcid = 1002601, uint? avatarId = null, uint avatarMonarch = 0, bool announceServerWide = true)
        {
            var h = new TymWorldEventFixture();

            var source = new SourceThemeDef
            {
                Id = "ambush",
                DisplayName = "Ambush",
                Geometry = "single",
                GeometryKind = SourceGeometry.Single,
                GeometryRadius = 0f,
                GeometryPoints = 1,
                WaveIntervalSeconds = 45,
                MaxAlive = 24,
                WaveCount = new ScaledCount { Base = 4, PerParticipant = 1, Cap = 18 },
                RewardRadius = 60f,
                CompatibleGoals = new List<string> { "kill_count" }
            };

            var goal = new GoalDef
            {
                Id = "kill_count",
                DisplayName = "Kill Count",
                Type = "KillCount",
                TypeKind = GoalType.KillCount,
                MvpRule = "mostKills",
                RuleKind = ACE.Server.WorldEvents.Defs.MvpRule.MostKills,
                Count = new ScaledCount { Base = 20, PerParticipant = 6, Cap = 150 },
                ProgressTemplate = "{killed} of {target} slain."
            };

            var reward = new RewardDef
            {
                Id = "standard",
                DisplayName = "Event Crate",
                SuccessCrateWcid = 1002600,
                ConsolationCrateWcid = consolationCrateWcid,
                CoalWcid = coalWcid,
                CacheWcid = 1002602,
                ParticipantsPerCache = 8,
                ClaimWindowSeconds = 120
            };

            var family = new FamilyDef
            {
                Id = "emberwrought",
                DisplayName = "the Emberwrought",
                HueKey = "ember",
                BiomeTags = new List<string>(),
                Members = new List<FamilyMember> { new FamilyMember { Wcid = 1002604, Name = "Thrall", Level = 20, Role = 0 } }
            };

            // A non-zero instance, so a hand-off that drops the anchor's instance fails an equality check.
            h.Anchor = new Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 7);

            var anchorDef = new AnchorDef { Id = "here", DisplayName = "the test anchor", CellId = h.Anchor.LandblockId.Raw, BiomeTags = new List<string>() };
            var composition = new WorldEventComposition(source, new[] { family }, BossDef.None, goal, reward, anchorDef, h.Anchor, WorldEventAxisStore.Empty);

            var request = new WorldEventRequest
            {
                SourceId = "ambush",
                FamilyId = "emberwrought",
                GoalId = "kill_count",
                AnnounceLeadSeconds = 0,
                MinDurationSeconds = WorldEvent.DefaultMinDurationSeconds,
                Invoker = "test",
                AvatarId = avatarId,
                AvatarMonarchGuid = avatarMonarch == 0 ? null : avatarMonarch,
                AnnounceServerWide = announceServerWide
            };

            h.Event = new WorldEvent(1, composition, request, new OpenObjective(),
                audienceSampler: () => new AudienceEstimate(3, 100, 150),
                clock: () => h.Clock,
                presenceCounter: () => 1,
                presenceSampler: () => h.Samples.ToList(),
                presenceSettings: () => (120, 2),
                ringFlag: () => false);

            return h;
        }

        /// <summary>Stage, then the Announced -> Active edge at T0 (announce lead 0).</summary>
        public void GoActive()
        {
            Event.Stage(T0);
            Event.Tick(T0);
        }

        public void TickAt(double t)
        {
            Clock = t;
            Event.Tick(t);
        }

        /// <summary>One tick per second at T0+1 .. T0+<paramref name="seconds"/> with the current <see cref="Samples"/>.</summary>
        public void TickSeconds(int seconds)
        {
            for (var t = 1; t <= seconds; t++)
                TickAt(T0 + t);
        }
    }
}
