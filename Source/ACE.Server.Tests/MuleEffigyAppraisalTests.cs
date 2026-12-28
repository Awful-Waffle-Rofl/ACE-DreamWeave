using System;
using System.Collections.Generic;
using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: the Beast Effigy appraisal level line. Uses the examiner's account, is added to the appraisal's
    /// copy of LongDesc only, and is never written to the item. No settings are read; MuleLevelStore's load seam is
    /// replaced and put back.
    /// </summary>
    [TestClass]
    public class MuleEffigyAppraisalTests
    {
        private const uint ExaminerAccount = 7001;
        private const uint OtherAccount = 7002;
        private const uint Form = 1003151;

        private static uint nextGuid = 0x50007000;
        private static uint nextWcid = 9_500_000;

        private static string Name(uint wcid) => wcid == Form ? "Lugian" : null;

        private static WorldObject MakeEffigy(uint? formWcid, string longDesc = "A carved effigy.")
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Gem,
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)ItemType.Gem } },
                PropertiesString = new Dictionary<PropertyString, string>
                {
                    { PropertyString.Name, "Beast Effigy" },
                    { PropertyString.LongDesc, longDesc },
                },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.MuleFormToken, true } },
            };

            if (formWcid != null)
                weenie.PropertiesInt[PropertyInt.MuleFormWcid] = (int)formWcid.Value;

            return new Gem(weenie, new ObjectGuid(nextGuid++));
        }

        private static Dictionary<PropertyString, string> Appraisal(WorldObject item)
            => new Dictionary<PropertyString, string>(item.GetAllPropertyString());

        [TestMethod]
        public void LevelLine_IsTheSpecString()
            => Assert.AreEqual("Your Lugian mule is level 12.", MuleEffigyText.LevelLine("Lugian", 12));

        [TestMethod]
        public void Trained_form_shows_examiner_account_level()
        {
            using (new MuleLevelSeed().Add(ExaminerAccount, Form, 12).Add(OtherAccount, Form, 40))
            {
                var token = MakeEffigy(Form);
                var props = Appraisal(token);

                MuleEffigyText.ApplyToAppraisal(props, token, ExaminerAccount, Name);

                Assert.AreEqual("A carved effigy.\nYour Lugian mule is level 12.", props[PropertyString.LongDesc]);
            }
        }

        [TestMethod]
        public void Untrained_form_shows_the_floor_level_for_examiner_account()
        {
            using (new MuleLevelSeed().Add(OtherAccount, Form, 40))
            {
                var token = MakeEffigy(Form);
                var props = Appraisal(token);

                MuleEffigyText.ApplyToAppraisal(props, token, ExaminerAccount, Name);

                // another account's level 40 never leaks; an account with no row reads the floor, 10
                Assert.AreEqual("A carved effigy.\nYour Lugian mule is level 10.", props[PropertyString.LongDesc]);
            }
        }

        [TestMethod]
        public void Unattuned_effigy_has_no_level_line()
        {
            using (new MuleLevelSeed().Add(ExaminerAccount, Form, 12))
            {
                var token = MakeEffigy(null);
                var props = Appraisal(token);

                MuleEffigyText.ApplyToAppraisal(props, token, ExaminerAccount, Name);

                Assert.AreEqual("A carved effigy.", props[PropertyString.LongDesc]);
            }
        }

        [TestMethod]
        public void Unreadable_account_progress_adds_no_line()
        {
            var oldLoad = MuleLevelStore.LoadSource;
            MuleLevelStore.LoadSource = _ => (false, null);
            MuleLevelStore.ResetForTests();

            try
            {
                var token = MakeEffigy(Form);
                var props = Appraisal(token);

                MuleEffigyText.ApplyToAppraisal(props, token, ExaminerAccount, Name);

                Assert.AreEqual("A carved effigy.", props[PropertyString.LongDesc], "no claim of a level when the read failed");
            }
            finally
            {
                MuleLevelStore.LoadSource = oldLoad;
                MuleLevelStore.ResetForTests();
            }
        }

        [TestMethod]
        public void MissingFormName_FallsBackToLugian()
        {
            using (new MuleLevelSeed().Add(ExaminerAccount, 1003999, 23))
            {
                var token = MakeEffigy(1003999);
                var props = Appraisal(token);

                MuleEffigyText.ApplyToAppraisal(props, token, ExaminerAccount, _ => null);

                // the examiner's stored row, above the floor so it cannot be mistaken for it
                StringAssert.EndsWith(props[PropertyString.LongDesc], "\nYour Lugian mule is level 23.");
            }
        }

        [TestMethod]
        public void EmptyLongDesc_GetsJustTheLine()
        {
            using (new MuleLevelSeed().Add(ExaminerAccount, Form, 23))
            {
                var token = MakeEffigy(Form, longDesc: "");
                var props = Appraisal(token);

                MuleEffigyText.ApplyToAppraisal(props, token, ExaminerAccount, Name);

                // the examiner's stored row, above the floor so it cannot be mistaken for it
                Assert.AreEqual("Your Lugian mule is level 23.", props[PropertyString.LongDesc]);
            }
        }

        [TestMethod]
        public void Item_LongDesc_property_unchanged_after_appraisal()
        {
            using (new MuleLevelSeed().Add(ExaminerAccount, Form, 12))
            {
                var token = MakeEffigy(Form);
                var props = Appraisal(token);

                MuleEffigyText.ApplyToAppraisal(props, token, ExaminerAccount, Name);

                Assert.AreEqual("A carved effigy.", token.GetProperty(PropertyString.LongDesc));
            }
        }

        [TestMethod]
        public void AppraiseInfo_CallsTheHelper_WithTheExaminersAccountAndTheWorldCacheName()
        {
            // BuildProfile needs a live Player, so pin the consumer wiring by source (the helper's behaviour is tested above).
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string text = null;

            while (dir != null && text == null)
            {
                var candidate = Path.Combine(dir.FullName, "Source", "ACE.Server", "Network", "Structure", "AppraiseInfo.cs");
                if (File.Exists(candidate))
                    text = File.ReadAllText(candidate);
                dir = dir.Parent;
            }

            Assert.IsNotNull(text, "AppraiseInfo.cs not found walking up from the test directory");
            StringAssert.Contains(text, "MuleEffigyText.ApplyToAppraisal(PropertiesString, wo, examiner.Account.AccountId, MuleFormName);");
            // F6 (final review M6): the name comes from the no-load cache lookup, never a loading GetCachedWeenie on the examiner's thread
            StringAssert.Contains(text, "Player.ResolveMuleFormName(wcid, Player.MuleFormCacheLookup, null)");
            Assert.IsFalse(text.Contains("GetCachedWeenie(wcid)"), "the effigy form name must not load a weenie");
        }

        [TestMethod]
        public void EffigyFormName_UsesTheNoLoadCacheLookup_AndStatusFallbackTextOnAMiss()
        {
            // Player's static initializer needs seeding before the type is touched (see the helper's remarks)
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();

            var old = Player.MuleFormCacheLookup;

            try
            {
                Player.MuleFormCacheLookup = wcid => wcid == Form ? "Olthoi" : null;

                Assert.AreEqual("Olthoi", ACE.Server.Network.Structure.AppraiseInfo.MuleFormName(Form), "a cached donor");
                Assert.AreEqual("form 1003999", ACE.Server.Network.Structure.AppraiseInfo.MuleFormName(1003999), "an uncached donor reads as /mule status does");
            }
            finally
            {
                Player.MuleFormCacheLookup = old;
            }

            // the live lookup is the no-load one /mule status uses (Player.MuleFormCacheLookup's default)
            var src = File.ReadAllText(Path.Combine(FindSourceRoot(), "ACE.Server", "WorldObjects", "Player_FightingMule.cs"));
            StringAssert.Contains(src, "DatabaseManager.World.TryGetCachedWeenieNoLoad(wcid)?.GetName()");
        }

        private static string FindSourceRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Source", "ACE.Server", "WorldObjects", "Player_FightingMule.cs")))
                    return Path.Combine(dir.FullName, "Source");

                dir = dir.Parent;
            }

            Assert.Fail("Source root not found walking up from the test directory");
            return null;
        }
    }
}
