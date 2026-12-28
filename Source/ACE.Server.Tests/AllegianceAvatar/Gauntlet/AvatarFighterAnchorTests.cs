using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Avatars.Gauntlet;
using ACE.Server.WorldObjects;

using static ACE.Server.Tests.Avatars.Gauntlet.GauntletFighterFixtures;
using Cand = ACE.Server.Avatars.Gauntlet.GauntletAvatarFighter.AnchoredCandidate;
using Step = ACE.Server.Avatars.Gauntlet.GauntletAvatarFighter.AnchorReturnStep;

namespace ACE.Server.Tests.Avatars.Gauntlet
{
    /// <summary>
    /// The fighter holds its anchor (owner ruling 2026-12-03: "anchor to the center, still moving to attack mobs up to 30m
    /// away"): it takes monsters within GauntletAvatarFighter.EngageRadius of the ANCHOR (not of itself), follows no player,
    /// and walks back to the anchor when idle. The pure pick and return rules, then the live pick (FindNextTarget) over real
    /// fighters and monsters. Dat-free; no PropertyManager key is read.
    /// </summary>
    [TestClass]
    public class AvatarFighterAnchorTests
    {
        [ClassInitialize]
        public static void Init(TestContext _) => EnsureInitialized();

        private const float R = GauntletAvatarFighter.EngageRadius;

        // ---- the pure pick ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void Pick_OnlyInsideTheEngageCircle_EdgeIncluded()
        {
            Assert.AreEqual(30.0f, R, "owner ruling 2026-12-03: 30 m");
            Assert.AreEqual(-1, GauntletAvatarFighter.PickAnchoredTarget(new[] { new Cand(0, 1.0, 30.01) }, R), "just outside the circle, however close to the fighter");
            Assert.AreEqual(0, GauntletAvatarFighter.PickAnchoredTarget(new[] { new Cand(0, 40.0, 30.0) }, R), "the edge is inside");
            Assert.AreEqual(-1, GauntletAvatarFighter.PickAnchoredTarget(new Cand[0], R));
            Assert.AreEqual(-1, GauntletAvatarFighter.PickAnchoredTarget(null, R));
        }

        [TestMethod]
        public void Pick_TheNearestToTheFighter_AmongThoseInside()
        {
            var candidates = new[]
            {
                new Cand(0, 2.0, 31.0),     // beside the fighter, outside the circle
                new Cand(1, 12.0, 20.0),
                new Cand(2, 9.0, 25.0),     // nearest of those inside
                new Cand(3, 9.0, 5.0),      // tie on distance: the earlier index keeps it
            };

            Assert.AreEqual(2, GauntletAvatarFighter.PickAnchoredTarget(candidates, R));
        }

        // ---- the pure return rule -----------------------------------------------------------------------------------------

        [TestMethod]
        public void Return_StartsOutsideTheBand_RunsUntilTheMoveEnds_AndArrivesInsideIt()
        {
            var band = GauntletAvatarFighter.AnchorReturnStartDistance;

            Assert.AreEqual(Step.None, GauntletAvatarFighter.DecideAnchorReturn(band, false, false, true), "at the anchor (the band edge is inside): stand");
            Assert.AreEqual(Step.Issue, GauntletAvatarFighter.DecideAnchorReturn(band + 0.1, false, false, true), "idle away from the anchor: walk back");
            Assert.AreEqual(Step.Issue, GauntletAvatarFighter.DecideAnchorReturn(25.0, false, true, false), "a new return is not throttled");

            Assert.AreEqual(Step.None, GauntletAvatarFighter.DecideAnchorReturn(20.0, true, true, true), "a return under way: nothing to issue");
            Assert.AreEqual(Step.Arrived, GauntletAvatarFighter.DecideAnchorReturn(1.0, true, false, false), "the move ended inside the band: arrived");
            Assert.AreEqual(Step.Issue, GauntletAvatarFighter.DecideAnchorReturn(20.0, true, false, true), "the move ended short: issue again");
            Assert.AreEqual(Step.None, GauntletAvatarFighter.DecideAnchorReturn(20.0, true, false, false), "...but not before the re-issue window");
        }

        // ---- the live pick (the consumer) -----------------------------------------------------------------------------------

        private static GauntletAvatarFighter Anchored(float fighterX, float anchorX = 50.0f)
        {
            var fighter = Fighter(x: fighterX);
            fighter.Anchor = At(anchorX, InstanceA);
            return fighter;
        }

        private static void See(GauntletAvatarFighter fighter, params WorldObject[] objects) =>
            fighter.PhysicsObj.ObjMaint.AddVisibleTargets(objects.Select(o => o.PhysicsObj).ToList());

        [TestMethod]
        public void FindNextTarget_AtTheAnchor_TakesAMonsterInsideThirtyMetres_NotOneOutside()
        {
            var fighter = Anchored(50.0f);
            var outside = Monster(x: 85.0f);    // 35 m from the anchor
            See(fighter, outside);

            Assert.IsFalse(fighter.FindNextTarget(), "a monster 35 m from the anchor is not a target");
            Assert.IsNull(fighter.AttackTarget);

            var inside = Monster(x: 78.0f);     // 28 m from the anchor
            See(fighter, inside);

            Assert.IsTrue(fighter.FindNextTarget());
            Assert.AreSame(inside, fighter.AttackTarget, "a monster 28 m from the anchor is taken, the one past 30 m never is");
        }

        [TestMethod]
        public void FindNextTarget_MeasuresFromTheAnchor_NotFromTheFighter()
        {
            // the fighter has been drawn out to 25 m east of its anchor (x 50)
            var fighter = Anchored(75.0f);
            var besideButOutside = Monster(x: 82.0f);   // 7 m from the fighter, 32 m from the anchor
            var farButInside = Monster(x: 30.0f);       // 45 m from the fighter, 20 m from the anchor
            See(fighter, besideButOutside, farButInside);

            Assert.IsTrue(fighter.FindNextTarget());
            Assert.AreSame(farButInside, fighter.AttackTarget, "the circle is the anchor's: the monster beside the fighter but past 30 m of the anchor is left alone");
        }

        [TestMethod]
        public void FindNextTarget_AmongSeveralInside_TakesTheNearestToTheFighter()
        {
            var fighter = Anchored(50.0f);
            var near = Monster(x: 56.0f);
            var farther = Monster(x: 70.0f);
            See(fighter, farther, near);

            Assert.IsTrue(fighter.FindNextTarget());
            Assert.AreSame(near, fighter.AttackTarget);
        }

        [TestMethod]
        public void FindNextTarget_NeverTakesAPlayersPet()
        {
            var fighter = Anchored(50.0f);
            var pet = PlayerPet(x: 52.0f);
            See(fighter, pet);

            Assert.IsFalse(fighter.FindNextTarget(), "a player's pet is never admitted, even inside the circle (control: the admission is CombatPet's own)");
        }

        // ---- no player follow -------------------------------------------------------------------------------------------------

        [TestMethod]
        public void NoPlayerIsFollowed_EvenWithALeader()
        {
            var fighter = Anchored(50.0f);
            var member = AvatarFighterVoiceTests.Named(0x50000E01, "Member");
            fighter.Describe = p => new GauntletAvatarFighter.LeaderCandidate(p.Guid.Full, 275, true, true);
            fighter.Participants = () => new[] { member };
            fighter.RefreshLeader(1.0);
            Assert.AreSame(member, fighter.Leader, "fixture: a leader exists");

            var followLeader = typeof(CombatPet).GetProperty("FollowLeader", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.IsNull(followLeader.GetValue(fighter), "CombatPet's idle follow and summon assist get no player");
        }

        [TestMethod]
        public void Idle_AtTheAnchor_IssuesNoReturn()
        {
            var fighter = Anchored(52.0f);  // 2 m from the anchor: inside the band

            fighter.TickFollowOwner();

            Assert.IsFalse(fighter.ReturningToAnchor, "standing at the anchor: no walk");
            Assert.IsFalse(fighter.IsMoving);
        }

        [TestMethod]
        public void Idle_AwayFromTheAnchor_WalksBackToIt_AndStopsThere()
        {
            var fighter = Anchored(70.0f);  // 20 m from the anchor, nothing to fight
            var issued = new System.Collections.Generic.List<ACE.Entity.Position>();
            fighter.IssueAnchorMoveSeam = (to, now) => { issued.Add(to); fighter.IsMoving = true; return true; };

            fighter.TickFollowOwner();

            Assert.AreEqual(1, issued.Count, "idle 20 m out: it walks back");
            Assert.AreSame(fighter.Anchor, issued[0], "to its anchor, not to a player");
            Assert.IsTrue(fighter.ReturningToAnchor);

            // the walk ends (MoveToManager ran out of actions) with the fighter at the anchor
            fighter.IsMoving = false;
            fighter.Location = At(51.0f, InstanceA);
            fighter.TickFollowOwner();

            Assert.IsFalse(fighter.ReturningToAnchor, "arrived: it stands at the anchor");
            Assert.AreEqual(1, issued.Count, "and issues nothing more");
        }

        [TestMethod]
        public void Idle_WithoutAnAnchor_StandsStill()
        {
            var fighter = Fighter(x: 70.0f);
            var issued = 0;
            fighter.IssueAnchorMoveSeam = (to, now) => { issued++; return true; };

            fighter.TickFollowOwner();

            Assert.AreEqual(0, issued, "an unplaced fighter (no anchor) has nowhere to walk to and no player to follow");
            Assert.IsFalse(fighter.ReturningToAnchor);
        }

        // ---- the drop rule (hysteresis) ---------------------------------------------------------------------------------------

        [TestMethod]
        public void Drop_HeldTargetKeptTo35Metres_DroppedPast()
        {
            const float leash = GauntletAvatarFighter.DefaultLeashRadius;

            Assert.AreEqual(5.0f, GauntletAvatarFighter.DropMargin);
            Assert.IsFalse(GauntletAvatarFighter.ShouldDropTarget(5.0, 32.0, leash, R, GauntletAvatarFighter.DropMargin), "32 m: picked at 30, kept to 35");
            Assert.IsFalse(GauntletAvatarFighter.ShouldDropTarget(5.0, 35.0, leash, R, GauntletAvatarFighter.DropMargin), "the edge is inside");
            Assert.IsTrue(GauntletAvatarFighter.ShouldDropTarget(5.0, 36.0, leash, R, GauntletAvatarFighter.DropMargin), "36 m: dropped");
            Assert.IsTrue(GauntletAvatarFighter.ShouldDropTarget(60.1, 5.0, leash, R, GauntletAvatarFighter.DropMargin), "the fighter past the leash");
        }

        // ---- HandleFindTarget (the consumer) ------------------------------------------------------------------------------

        private static GauntletAvatarFighter Holding(GauntletAvatarFighter fighter, Creature target)
        {
            See(fighter, target);
            fighter.AttackTarget = target;
            return fighter;
        }

        [TestMethod]
        public void HandleFindTarget_KeepsAHeldTargetAt32Metres()
        {
            var monster = Monster(x: 82.0f);    // 32 m from the anchor
            var fighter = Holding(Anchored(70.0f), monster);

            fighter.HandleFindTarget();

            Assert.AreSame(monster, fighter.AttackTarget, "held inside the drop margin");
        }

        [TestMethod]
        public void HandleFindTarget_DropsAHeldTargetAt36Metres()
        {
            var monster = Monster(x: 86.0f);    // 36 m from the anchor
            var fighter = Holding(Anchored(70.0f), monster);

            fighter.HandleFindTarget();

            Assert.IsNull(fighter.AttackTarget, "a held target 36 m from the anchor is dropped");
        }

        [TestMethod]
        public void HandleFindTarget_PastTheLeash_DropsItsTarget_AndPicksNone()
        {
            var monster = Monster(x: 60.0f);    // 10 m from the anchor, inside the circle
            var fighter = Holding(Anchored(115.0f), monster);   // the fighter 65 m from the anchor

            fighter.HandleFindTarget();

            Assert.IsNull(fighter.AttackTarget, "past the 60 m leash the target is dropped");
            Assert.IsFalse(fighter.FindNextTarget(), "and nothing is picked until it is back inside the leash");
        }

        [TestMethod]
        public void HandleFindTarget_ATargetTakenWhileWalkingHome_EndsTheWalk()
        {
            var fighter = Anchored(70.0f);      // 20 m out
            var issued = 0;
            fighter.IssueAnchorMoveSeam = (to, now) => { issued++; fighter.IsMoving = true; return true; };
            fighter.TickFollowOwner();
            Assert.IsTrue(fighter.ReturningToAnchor, "fixture: walking home");

            var monster = Monster(x: 72.0f);    // 22 m from the anchor, beside the fighter
            See(fighter, monster);
            fighter.HandleFindTarget();

            Assert.AreSame(monster, fighter.AttackTarget, "it takes the monster in the circle");
            Assert.IsFalse(fighter.ReturningToAnchor, "and the walk home ends, so the attack branch turns toward the target");
        }

        [TestMethod]
        public void PastTheLeash_WalkingHome_AMonsterInTheCircle_DoesNotFreezeTheWalk()
        {
            var fighter = Anchored(115.0f);     // 65 m out
            var monster = Monster(x: 60.0f);    // inside the circle
            See(fighter, monster);
            var issued = 0;
            fighter.IssueAnchorMoveSeam = (to, now) => { issued++; fighter.IsMoving = true; return true; };

            // Monster_Tick's order: the target pick, then the idle step when there is no target
            for (var tick = 0; tick < 5; tick++)
            {
                fighter.HandleFindTarget();

                if (fighter.AttackTarget == null)
                    fighter.TickFollowOwner();
            }

            Assert.IsNull(fighter.AttackTarget, "no target while past the leash");
            Assert.IsTrue(fighter.ReturningToAnchor, "the walk home keeps going");
            Assert.IsTrue(fighter.IsMoving, "its MoveTo was never cancelled");
            Assert.AreEqual(1, issued, "issued once, not re-issued every tick");
        }

        // ---- a blocked walk home ------------------------------------------------------------------------------------------

        [TestMethod]
        public void AWalkHomeThatMakesNoProgress_TeleportsToTheAnchor_WithOneWarning()
        {
            var fighter = Anchored(80.0f);      // 30 m out
            var now = 100.0;
            var issued = 0;
            var teleports = 0;
            var warnings = 0;
            fighter.NowSeam = () => now;
            fighter.IssueAnchorMoveSeam = (to, t) => { issued++; return true; };  // every MoveTo ends short at once
            fighter.TeleportToAnchorSeam = to => { teleports++; fighter.Location = At(to.PositionX, to.Instance); return true; };
            fighter.StuckLogSeam = _ => warnings++;

            for (; now < 109.5; now += 0.5)
                fighter.TickFollowOwner();

            Assert.IsTrue(issued > 1, "fixture: the walk was re-issued while it got nowhere");
            Assert.AreEqual(0, teleports, "no teleport before AnchorStuckSeconds");
            Assert.IsTrue(fighter.ReturningToAnchor);

            for (; now < 111.0; now += 0.5)
                fighter.TickFollowOwner();

            Assert.AreEqual(1, teleports, "teleported to the anchor once the walk made no progress for 10 s");
            Assert.AreEqual(1, warnings, "with one warning");
            Assert.IsFalse(fighter.ReturningToAnchor, "the walk is over");
            Assert.AreEqual(50.0f, fighter.Location.PositionX, "at the anchor");

            // blocked again within the warning interval: teleported again, not warned again
            fighter.Location = At(80.0f, InstanceA);

            for (; now < 125.0; now += 0.5)
                fighter.TickFollowOwner();

            Assert.AreEqual(2, teleports);
            Assert.AreEqual(1, warnings, "the warning is rate-limited");
        }
    }
}
