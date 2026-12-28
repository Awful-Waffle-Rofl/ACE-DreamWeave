using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Common;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A RealTime stopgap generator on a server that stays up across its window: open, close, a year's wait, open again. The generator is a real
    /// in-memory WorldObject driven through GeneratorUpdate and GeneratorRegeneration with an injected clock. Only the helper's creation is stood
    /// in for (it needs the world database and the guid allocator); its Generation and Death emotes are content and are not run here.
    /// </summary>
    [TestClass]
    public class SeasonalGeneratorCycleTests
    {
        private static uint nextGuid = 0x7A510000;

        private static long Utc(int year, int month, int day, int hour = 0, int minute = 0)
            => new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeSeconds();

        // The stored prod window of the spring generator 87093.
        private static readonly long Start = Utc(2026, 4, 1, 5, 1), End = Utc(2026, 5, 2, 4, 59);

        private Func<double> savedClock;
        private long now;

        [ClassInitialize]
        public static void ClassInit(TestContext _)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void InjectClock()
        {
            savedClock = WorldObject.RealTimeClock;
            WorldObject.RealTimeClock = () => now;
        }

        [TestCleanup]
        public void RestoreClock() => WorldObject.RealTimeClock = savedClock;

        private sealed class Rig
        {
            public WorldObject Generator;
            public readonly List<WorldObject> Helpers = new();

            public bool Disabled => Generator.GeneratorDisabled;
            public int Alive => Generator.GeneratorProfiles[0].Spawned.Count;

            /// <summary>Several landblock passes: the status change is staged over two updates.</summary>
            public void Run()
            {
                for (var i = 0; i < 3; i++)
                {
                    Generator.GeneratorUpdate(Time.GetUnixTime());
                    Generator.GeneratorRegeneration(Time.GetUnixTime());
                }
            }
        }

        private static Rig Build(long start, long end, GeneratorDestruct atEnd)
        {
            var ints = new Dictionary<PropertyInt, int>
            {
                [PropertyInt.MaxGeneratedObjects] = 1,
                [PropertyInt.InitGeneratedObjects] = 1,
                [PropertyInt.GeneratorTimeType] = (int)GeneratorTimeType.RealTime,
                [PropertyInt.GeneratorEndDestructionType] = (int)atEnd,
                [PropertyInt.GeneratorStartTime] = (int)start,
            };

            if (end != 0)
                ints[PropertyInt.GeneratorEndTime] = (int)end;

            var weenie = new Weenie
            {
                WeenieClassId = 87093,
                WeenieType = WeenieType.Generic,
                PropertiesInt = ints,
                PropertiesFloat = new Dictionary<PropertyFloat, double>
                {
                    [PropertyFloat.RegenerationInterval] = 60,
                    [PropertyFloat.GeneratorInitialDelay] = 10,
                },
                PropertiesGenerator = new List<PropertiesGenerator>
                {
                    new PropertiesGenerator { Probability = -1, WeenieClassId = 87092, InitCreate = 1, MaxCreate = 1, Delay = 1, WhenCreate = RegenerationType.Destruction, WhereCreate = RegenLocationType.Specific },
                },
            };

            var rig = new Rig { Generator = new GenericObject(weenie, new ObjectGuid(nextGuid++)) };

            rig.Generator.GeneratorProfiles[0].SpawnOverride = () =>
            {
                var helper = new GenericObject(new Weenie { WeenieClassId = 87092, WeenieType = WeenieType.Generic }, new ObjectGuid(nextGuid++))
                {
                    Generator = rig.Generator,
                };
                helper.GeneratorId = rig.Generator.Guid.Full;
                rig.Helpers.Add(helper);
                return new List<WorldObject> { helper };
            };

            return rig;
        }

        [TestMethod]
        [DataRow(GeneratorDestruct.Kill)]
        [DataRow(GeneratorDestruct.Destroy)]
        public void AServerThatStaysUp_ClosesAtTheEnd_AndOpensAgainEveryYear(GeneratorDestruct atEnd)
        {
            var rig = Build(Start, End, atEnd);

            now = Start + 60;
            rig.Run();
            Assert.IsFalse(rig.Disabled);
            Assert.AreEqual(1, rig.Alive, "open in the stored window");

            for (var year = 2027; year <= 2029; year++)
            {
                var helper = rig.Helpers.Last();

                now = year == 2027 ? End + 1 : Utc(year - 1, 5, 2, 5, 0);
                rig.Run();
                Assert.IsTrue(rig.Disabled, $"{year}: closed after the end");
                Assert.AreEqual(0, rig.Alive, $"{year}: the helper left the registry");
                Assert.AreEqual(atEnd == GeneratorDestruct.Destroy, helper.IsDestroyed, $"{year}: a Kill smites creatures only, a Destroy removes anything");

                var spawns = rig.Helpers.Count;
                now = Utc(year, 4, 1, 5, 1) - 1;
                rig.Run();
                Assert.IsTrue(rig.Disabled, $"{year}: still waiting a second before the start");
                Assert.AreEqual(spawns, rig.Helpers.Count);

                now = Utc(year, 4, 1, 5, 1) + 60;
                rig.Run();
                Assert.IsFalse(rig.Disabled, $"{year}: open again");
                Assert.AreEqual(1, rig.Alive, $"{year}: the helper is back");
                Assert.AreEqual(spawns + 1, rig.Helpers.Count, $"{year}: exactly one new helper");
            }
        }

        [TestMethod]
        public void AWindowThatClosesBeforeTheFirstRegeneration_StillOpensTheNextYear()
        {
            var rig = Build(Start, End, GeneratorDestruct.Kill);

            now = End - 1;
            rig.Generator.GeneratorUpdate(Time.GetUnixTime());
            Assert.IsTrue(rig.Generator.CurrentlyPoweringUp, "started, and no regeneration has run yet");

            // Status updates only: the close is staged over two of them, and no regeneration runs in between.
            now = End + 1;
            rig.Generator.GeneratorUpdate(Time.GetUnixTime());
            rig.Generator.GeneratorUpdate(Time.GetUnixTime());
            Assert.IsTrue(rig.Disabled);
            Assert.IsTrue(rig.Generator.CurrentlyPoweringUp, "closed still powering up, so the next StartGenerator returns early");
            Assert.AreEqual(0, rig.Helpers.Count);

            now = Utc(2027, 4, 2);
            rig.Run();
            Assert.AreEqual(1, rig.Alive);
        }

        [TestMethod]
        public void AServerStartedInsideARepeatedWindow_OpensAtOnce()
        {
            var rig = Build(Start, End, GeneratorDestruct.Kill);

            now = Utc(2028, 4, 15);
            rig.Run();

            Assert.IsFalse(rig.Disabled);
            Assert.AreEqual(1, rig.Alive);
        }

        [TestMethod]
        public void AServerStartedBetweenWindows_StaysClosed_ThenOpensOnTheDate()
        {
            var rig = Build(Start, End, GeneratorDestruct.Kill);

            now = Utc(2026, 12, 27);
            rig.Run();
            Assert.IsTrue(rig.Disabled);
            Assert.AreEqual(0, rig.Helpers.Count);

            now = Utc(2027, 4, 1, 5, 2);
            rig.Run();
            Assert.IsFalse(rig.Disabled);
            Assert.AreEqual(1, rig.Alive);
        }

        [TestMethod]
        public void AWindowStoredInTheFuture_WaitsForItsStoredDate()
        {
            var rig = Build(Start, End, GeneratorDestruct.Kill);

            now = Utc(2025, 4, 15);
            rig.Run();

            Assert.IsTrue(rig.Disabled, "the same dates a year before the stored window");
            Assert.AreEqual(0, rig.Helpers.Count);
        }

        [TestMethod]
        public void AWindowOfAYearOrLonger_DoesNotRepeat_AndAStartWithoutAnEndStaysOpen()
        {
            var longWindow = Build(Start, Utc(2027, 4, 1, 5, 1), GeneratorDestruct.Kill);
            var noEnd = Build(Start, 0, GeneratorDestruct.Kill);

            now = Utc(2028, 1, 1);
            longWindow.Run();
            noEnd.Run();

            Assert.IsTrue(longWindow.Disabled);
            Assert.AreEqual(0, longWindow.Helpers.Count);
            Assert.IsFalse(noEnd.Disabled);
            Assert.AreEqual(1, noEnd.Alive);
        }
    }
}
