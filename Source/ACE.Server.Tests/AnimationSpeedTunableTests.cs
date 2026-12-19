using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The sanitize rule shared by healing_kit_animation_speed and consumable_animation_speed
    /// (ACE.Server/Entity/AnimationSpeedTunable.cs). Exercised directly rather than through the
    /// PropertyManager-backed getters, because PropertyManager needs a live shard config table.
    /// </summary>
    [TestClass]
    public class AnimationSpeedTunableTests
    {
        [DataTestMethod]
        [DataRow(1.0)]
        [DataRow(0.1)]
        [DataRow(0.5)]
        [DataRow(1.5)]
        [DataRow(2.0)]
        [DataRow(10.0)]
        public void Sanitize_InRange_PassesThrough(double value)
        {
            Assert.AreEqual((float)value, AnimationSpeedTunable.Sanitize(value), 0.0001f);
        }

        [DataTestMethod]
        [DataRow(0.0)]
        [DataRow(-1.0)]
        [DataRow(0.05)]
        [DataRow(10.5)]
        [DataRow(double.NaN)]
        [DataRow(double.PositiveInfinity)]
        [DataRow(double.NegativeInfinity)]
        public void Sanitize_OutOfRangeOrNonFinite_FallsBackToRetail(double value)
        {
            Assert.AreEqual(1.0f, AnimationSpeedTunable.Sanitize(value), 0.0001f);
        }
    }
}
