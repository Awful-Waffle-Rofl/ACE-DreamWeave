using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Physics;
using ACE.Server.Physics.Animation;
using ACE.Server.Physics.Common;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A Use (0x36) of the player's own guid must be answered. Player.HandleActionUseItem used to route it through
    /// CreateMoveToChain(self): under FastTick that parks the callback in Player.MoveToParams and starts a turn-to /
    /// move-to on the player's OWN physics object. MoveToManager completes a movement whose target is the mover
    /// itself with CleanUp() and no weenie callback (the retail shape: MoveToManager::MoveToObject @ 00529680 does the
    /// same), so OnMoveComplete - the only thing that runs the callback and the UseDone behind it - never fires and
    /// the client's busy count (hourglass cursor) is never released.
    ///
    /// A live Player cannot be driven through the use path in this harness (its constructor reads the auth database
    /// and the use path needs a landblock and a session), so the physics half is run for real here on a bare
    /// PhysicsObj whose weenie is a recording Creature, and the Player half is bound by UseOfSelfGateTests. These three
    /// characterize the existing MoveToManager behaviour and pass with or without the fix; only UseOfSelfGateTests
    /// depends on it.
    /// </summary>
    [TestClass]
    public class UseOfSelfMoveToTests
    {
        private sealed class RecordingCreature : Creature
        {
            public readonly List<WeenieError> Completions = new List<WeenieError>();

            public RecordingCreature(Weenie weenie, ObjectGuid guid) : base(weenie, guid) { }

            public override void OnMoveComplete(WeenieError status) => Completions.Add(status);
        }

        private static uint nextGuid = 0x7E100000;

        private static (RecordingCreature creature, PhysicsObj phys) Build()
        {
            TestGameTables.EnsureInitialized();

            var weenie = new Weenie
            {
                WeenieClassId = 991000 + nextGuid % 1000,
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int>(),
            };

            var creature = new RecordingCreature(weenie, new ObjectGuid(nextGuid++));

            // the bare physics object a Player has once it is in the world: its own id, its own weenie link
            var phys = new PhysicsObj { ID = creature.Guid.Full };
            phys.WeenieObj = new WeenieObject(creature);
            phys.MovementManager = MovementManager.Create(phys, phys.WeenieObj);

            // the interpreter state EnterDefaultState would build from the motion table (no dats here)
            var minterp = phys.MovementManager.MotionInterpreter;
            minterp.RawState = new RawMotionState();
            minterp.InterpretedState = new InterpretedMotionState();
            minterp.PendingMotions = new LinkedList<MotionNode>();

            return (creature, phys);
        }

        [TestMethod]
        public void Control_CancellingAnInFlightMoveCompletesTheWeenie()
        {
            // proves the recorder sees a completion when MoveToManager really reports one
            var (creature, phys) = Build();
            var mtm = phys.MovementManager.MoveToManager;
            mtm.MovementType = MovementType.MoveToObject;

            mtm.CancelMoveTo(WeenieError.ActionCancelled);

            CollectionAssert.AreEqual(new[] { WeenieError.ActionCancelled }, creature.Completions);
        }

        [TestMethod]
        public void TurnToObject_OfSelf_NeverCompletesTheWeenie()
        {
            var (creature, phys) = Build();

            phys.TurnToObject(phys, new MovementParameters());

            Assert.AreEqual(MovementType.Invalid, phys.MovementManager.MoveToManager.MovementType, "the turn is dropped, not started");
            Assert.AreEqual(0, creature.Completions.Count, "no OnMoveComplete: the Player callback chain (and its UseDone) never runs");
        }

        [TestMethod]
        public void MoveToObject_OfSelf_NeverCompletesTheWeenie()
        {
            var (creature, phys) = Build();

            phys.MoveToObject(phys, new MovementParameters());

            Assert.AreEqual(MovementType.Invalid, phys.MovementManager.MoveToManager.MovementType, "the move is dropped, not started");
            Assert.AreEqual(0, creature.Completions.Count, "no OnMoveComplete: the Player callback chain (and its UseDone) never runs");
        }
    }
    /// <summary>
    /// The Player half of the same defect: HandleActionUseItem must answer a Use of the player's own guid with one
    /// UseDone before anything is parked (see UseOfSelfMoveToTests for why parking it never answers).
    /// </summary>
    [TestClass]
    public class UseOfSelfGateTests
    {
        private const uint Me = 0x50000001;

        [TestMethod]
        public void OwnGuid_IsAnsweredWithExactlyOneUseDone_AndStops()
        {
            var sent = 0;

            Assert.IsTrue(UseOfSelf.TryAnswer(Me, Me, () => sent++));
            Assert.AreEqual(1, sent);
        }

        [TestMethod]
        public void AnyOtherGuid_IsLeftAlone()
        {
            var sent = 0;

            Assert.IsFalse(UseOfSelf.TryAnswer(0x7A000001, Me, () => sent++));
            Assert.IsFalse(UseOfSelf.TryAnswer(0, Me, () => sent++));
            Assert.AreEqual(0, sent, "no UseDone for a Use the normal path will answer itself");
        }

        [TestMethod]
        public void HandleActionUseItem_AnswersSelfBeforeFindObjectAndTheMoveToChain()
        {
            var body = MethodBody(StripComments(RepoFile("Source", "ACE.Server", "WorldObjects", "Player_Use.cs")),
                "public void HandleActionUseItem(uint itemGuid)");

            var gate = body.IndexOf("UseOfSelf.TryAnswer(itemGuid, Guid.Full, () => SendUseDoneEvent())", StringComparison.Ordinal);
            var pkLogout = body.IndexOf("if (PKLogout)", StringComparison.Ordinal);
            var find = body.IndexOf("FindObject(itemGuid", StringComparison.Ordinal);
            var chain = body.IndexOf("CreateMoveToChain(", StringComparison.Ordinal);

            Assert.IsTrue(gate >= 0, "HandleActionUseItem must call UseOfSelf.TryAnswer with the player's own guid and SendUseDoneEvent");
            Assert.IsTrue(pkLogout >= 0 && pkLogout < gate,
                "the self gate must stay BELOW the PKLogout check: a PK-logout player's Use must still get that check's one error UseDone " +
                "(YouHaveBeenInPKBattleTooRecently), not the gate's no-error one - exactly one UseDone either way, but the refusal text is the rule");
            Assert.IsTrue(gate < find && find < chain, "the self gate must run before the object lookup and the move-to chain");
            Assert.IsTrue(Regex.IsMatch(body.Substring(gate), @"^[^;]*\)\s*return;"), "a handled self-use must return");
        }

        private static string RepoFile(params string[] relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Source", "ACE.Server")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find Source/ACE.Server by walking up from {AppContext.BaseDirectory}");

            return File.ReadAllText(Path.Combine(dir.FullName, Path.Combine(relative))).Replace("\r\n", "\n");
        }

        private static string StripComments(string text)
        {
            return string.Join("\n", text.Split('\n').Select(line =>
            {
                var i = line.IndexOf("//", StringComparison.Ordinal);
                if (i < 0)
                    return line;

                return line.Substring(0, i).Contains('"') ? line : line.Substring(0, i);
            }));
        }

        private static string MethodBody(string text, string signature)
        {
            var start = text.IndexOf(signature, StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, $"'{signature}' was not found - update this test's anchor.");

            var open = text.IndexOf('{', start);
            var depth = 0;

            for (var i = open; i < text.Length; i++)
            {
                if (text[i] == '{') depth++;
                else if (text[i] == '}' && --depth == 0)
                    return text.Substring(open, i - open + 1);
            }

            Assert.Fail($"No closing brace for '{signature}'.");
            return null;
        }
    }
}
