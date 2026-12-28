using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.Knots
{
    /// <summary>The outcome of <see cref="KnotLowering.Decide"/>.</summary>
    public enum LowerVerdict
    {
        Ok,
        /// <summary>The requested level is below <see cref="KnotLowering.MinLevel"/>.</summary>
        BelowFloor,
        /// <summary>The Knot is already at or below the floor, so there is nothing to lower to.</summary>
        AlreadyAtFloor,
        /// <summary>The requested level is not strictly below the Knot's current level (raising is never allowed).</summary>
        NotLower,
        /// <summary>The Knot has a recorded run checkpoint (non-zero KnotPhase), or a live attempt that cannot be given up.</summary>
        RunInProgress,
        /// <summary>Allowed, and it gives up the held attempt on this Knot; the question must say so.</summary>
        OkGivesUpAttempt,
    }

    /// <summary>What the owner's thread does once the fight has had its turn (<see cref="KnotLowering.AfterFight"/>).</summary>
    internal enum AfterFightStep
    {
        OwnerLeaving,
        KnotGone,
        Refuse,
        Lower,
    }

    /// <summary>
    /// /knot lower &lt;level&gt;: players may DOWNGRADE a carried Knot's level, never raise it, and never below
    /// <see cref="MinLevel"/>. Irreversible, so it asks a Yes/No first and re-validates on Yes. During the hold of a
    /// pinnacle attempt (the owner died or walked out) it gives that attempt up first: the fight ends on its own thread,
    /// and only then is the Knot changed on the owner's (see <see cref="Answer"/>).
    /// </summary>
    public static class KnotLowering
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// The lowest level a Knot can be lowered to. Owner ruling (2026-10-26): players may run lower Knots without
        /// grinding low Fibers, but nothing below 200. A code constant on purpose, not a server setting.
        /// </summary>
        public const int MinLevel = 200;

        /// <summary>
        /// The pure rule. <paramref name="current"/> is the Knot's KnotLevel, <paramref name="phase"/> its KnotPhase
        /// <paramref name="liveAttempt"/>: a pinnacle attempt is open on this Knot (PinnacleFightManager.ResumableAttempt is not None).
        /// <paramref name="canGiveUp"/>: that attempt is held with nobody on the way back, and the Knot keeps an entry.
        /// (KnotEncounterEvents.OnPhaseReached records the furthest phase a run reached, so non-zero means a run has
        /// started on this Knot and its checkpoint was calibrated at the current level).
        /// </summary>
        public static LowerVerdict Decide(int current, int? phase, int requested, bool liveAttempt = false, bool canGiveUp = false)
        {
            if (current <= MinLevel)
                return LowerVerdict.AlreadyAtFloor;

            if (requested < MinLevel)
                return LowerVerdict.BelowFloor;

            if (requested >= current)
                return LowerVerdict.NotLower;

            // A live attempt keeps the level its fight copy was created with, so lowering mid-attempt would desync Knot and fight.
            if ((phase ?? 0) != 0)
                return LowerVerdict.RunInProgress;

            if (liveAttempt)
                return canGiveUp ? LowerVerdict.OkGivesUpAttempt : LowerVerdict.RunInProgress;

            return LowerVerdict.Ok;
        }

        /// <summary>
        /// Giving an attempt up reports it lost, which consumes a Knot with no entry left
        /// (KnotEncounterEvents.OnAttemptLost, the same test), so such a Knot keeps its held attempt.
        /// </summary>
        internal static bool KeepsAnEntry(int? structure) => (structure ?? 0) > 0;

        /// <summary>
        /// What a Yes does. <paramref name="warned"/>: the question answered said the attempt would be given up; a plain
        /// question never gives one up, it is asked again with the warning. Giving up runs in the fight-then-owner order:
        /// <paramref name="giveUpOnFightThread"/> ends the attempt and reports whether it did, and only that report hops to
        /// <paramref name="onOwnerThread"/>, where <paramref name="afterFight"/> judges the Knot again.
        /// </summary>
        internal static void Answer(LowerVerdict verdict, bool warned, Action<LowerVerdict> refuse, Action askAgain, Action lower,
            Action<Action<bool>> giveUpOnFightThread, Action<Action> onOwnerThread, Action<bool> afterFight)
        {
            if (verdict == LowerVerdict.Ok)
                lower();
            else if (verdict != LowerVerdict.OkGivesUpAttempt)
                refuse(verdict);
            else if (!warned)
                askAgain();
            else
                giveUpOnFightThread(gaveUp => onOwnerThread(() => afterFight(gaveUp)));
        }

        /// <summary>
        /// The owner's half after the fight's turn, whether or not it gave anything up: a give-up can fail because the hold
        /// ran out first, and then there is no attempt left and the Knot is simply lowered. <paramref name="judge"/> is only
        /// asked when the Knot is still there. A held attempt the fight would not give up is still in progress.
        /// </summary>
        internal static (AfterFightStep Step, LowerVerdict Refused) AfterFight(bool ownerLeaving, bool knotThere, Func<LowerVerdict> judge)
        {
            if (ownerLeaving)
                return (AfterFightStep.OwnerLeaving, LowerVerdict.Ok);

            if (!knotThere)
                return (AfterFightStep.KnotGone, LowerVerdict.Ok);

            var verdict = judge();

            if (verdict == LowerVerdict.Ok)
                return (AfterFightStep.Lower, verdict);

            return (AfterFightStep.Refuse, verdict == LowerVerdict.OkGivesUpAttempt ? LowerVerdict.RunInProgress : verdict);
        }

        /// <summary>
        /// <see cref="Decide"/> with the entry rule: a held attempt can be given up only when the Knot keeps an entry and
        /// the fight allows it (<paramref name="fightCanGiveUp"/>, asked only then).
        /// </summary>
        internal static LowerVerdict Judge(int current, int? phase, int requested, bool liveAttempt, int? structure, Func<bool> fightCanGiveUp)
            => Decide(current, phase, requested, liveAttempt, liveAttempt && KeepsAnEntry(structure) && fightCanGiveUp());

        /// <summary>The question for a verdict that allows lowering, and whether it says the attempt will be given up.</summary>
        internal static (string Prompt, bool GivesUpAttempt) Question(int from, int to, LowerVerdict verdict)
        {
            var givesUp = verdict == LowerVerdict.OkGivesUpAttempt;
            return (Prompt(from, to, givesUp), givesUp);
        }

        public static string Refusal(LowerVerdict verdict, int current) => verdict switch
        {
            LowerVerdict.AlreadyAtFloor when current <= 0 => "That Knot has no level, so it cannot be lowered.",
            LowerVerdict.AlreadyAtFloor => $"That Knot is already at Level {current}; Knots cannot be lowered below Level {MinLevel}.",
            LowerVerdict.BelowFloor => $"Knots cannot be lowered below Level {MinLevel}.",
            LowerVerdict.NotLower => $"That Knot is Level {current}. You can only lower it, to a level below {current}.",
            LowerVerdict.RunInProgress => "That Knot has a run in progress and cannot be lowered.",
            _ => null,
        };

        public static string Prompt(int from, int to, bool givesUpAttempt = false)
            => $"Lower this Knot from Level {from} to Level {to}? This cannot be undone."
                + (givesUpAttempt ? " Your attempt in progress will be given up." : "");

        /// <summary>The Knot's display name at <paramref name="level"/>: the bound form when it is bound to a pinnacle.</summary>
        internal static string NameFor(string pinnacleKey, int level)
            => string.IsNullOrEmpty(pinnacleKey)
                ? KnotItems.KnotName(level)
                : KnotItems.BoundKnotName(KnotClearRecords.KnotName(pinnacleKey), level);

        /// <summary>Every Knot the player carries (main pack and side packs).</summary>
        internal static List<WorldObject> CarriedKnots(Container pack)
        {
            var found = new List<WorldObject>();

            foreach (var item in pack.Inventory.Values)
            {
                if (KnotItems.IsKnot(item))
                    found.Add(item);

                if (item.WeenieType == WeenieType.Container && item is Container side)
                    found.AddRange(CarriedKnots(side));
            }

            return found;
        }

        /// <summary>
        /// Resolves the Knot to lower: the player's currently selected (appraised) item when it is a Knot in their own
        /// inventory, else the one Knot they carry. Null (with a message sent) when neither resolves.
        /// </summary>
        private static WorldObject ResolveKnot(Player player)
        {
            if (player.CurrentAppraisalTarget.HasValue)
            {
                var selected = player.FindObject(player.CurrentAppraisalTarget.Value, Player.SearchLocations.MyInventory);

                if (selected != null && KnotItems.IsKnot(selected))
                    return selected;
            }

            var carried = CarriedKnots(player);

            if (carried.Count == 1)
                return carried[0];

            if (carried.Count == 0)
                Say(player, "You are not carrying a Knot.");
            else
                Say(player, $"Select the Knot you want to lower first. You carry Knots of Level {string.Join(", ", carried.Select(k => k.GetProperty(PropertyInt.KnotLevel) ?? 0).OrderBy(l => l))}.");

            return null;
        }

        private static void Say(Player player, string message)
            => player.Session?.Network.EnqueueSend(new GameMessageSystemChat(message, ChatMessageType.Broadcast));

        private static bool HasLiveAttempt(Player player, WorldObject knot)
            => ACE.Server.Pinnacles.PinnacleFightManager.ResumableAttempt(player.Guid.Full, knot.Guid.Full) != KnotResume.None;

        /// <summary><see cref="Judge(int, int?, int, bool, int?, Func{bool})"/> over the Knot and its attempt as they are now.</summary>
        private static LowerVerdict Judge(Player player, WorldObject knot, int requested)
            => Judge(knot.GetProperty(PropertyInt.KnotLevel) ?? 0, knot.GetProperty(PropertyInt.KnotPhase), requested,
                HasLiveAttempt(player, knot), knot.GetProperty(PropertyInt.Structure),
                () => ACE.Server.Pinnacles.PinnacleFightManager.CanGiveUpHeld(player.Guid.Full, knot.Guid.Full, player.Location?.Instance ?? 0));

        /// <summary>Entry point for /knot lower: resolve the Knot, validate, then ask.</summary>
        public static void Begin(Player player, int requested)
        {
            var knot = ResolveKnot(player);

            if (knot == null)
                return;

            var verdict = Judge(player, knot, requested);

            if (verdict != LowerVerdict.Ok && verdict != LowerVerdict.OkGivesUpAttempt)
            {
                Say(player, Refusal(verdict, knot.GetProperty(PropertyInt.KnotLevel) ?? 0));
                return;
            }

            Ask(player, knot, requested, verdict);
        }

        private static void Ask(Player player, WorldObject knot, int requested, LowerVerdict verdict)
        {
            var question = Question(knot.GetProperty(PropertyInt.KnotLevel) ?? 0, requested, verdict);

            if (!player.ConfirmationManager.EnqueueSend(new Confirmation_KnotLower(player.Guid, knot.Guid.Full, requested, question.GivesUpAttempt), question.Prompt))
                player.SendWeenieError(WeenieError.ConfirmationInProgress);
        }

        /// <summary>The Yes half: re-validate against the Knot as it is now, then <see cref="Answer"/>.</summary>
        internal static void Confirm(Player player, uint knotGuid, int requested, bool warned)
        {
            var knot = player.FindObject(knotGuid, Player.SearchLocations.MyInventory);

            if (knot == null || !KnotItems.IsKnot(knot))
            {
                Say(player, "That Knot is no longer in your pack.");
                return;
            }

            var current = knot.GetProperty(PropertyInt.KnotLevel) ?? 0;
            var ownerGuid = player.Guid.Full;

            var verdict = Judge(player, knot, requested);

            Answer(verdict, warned,
                refuse: refused => Say(player, Refusal(refused, current)),
                askAgain: () => Ask(player, knot, requested, verdict),
                lower: () => Apply(player, knot, requested),
                giveUpOnFightThread: done => ACE.Server.Pinnacles.PinnacleFightManager.GiveUpHeld(ownerGuid, knotGuid, gaveUp =>
                {
                    // logged here, on the fight's thread: the owner-thread half never runs if the owner is gone by then
                    if (gaveUp)
                        log.Info($"[KNOTS] {player.Name} (0x{ownerGuid:X8}) gave up the held attempt on Knot 0x{knotGuid:X8} to lower it to Level {requested}");

                    done(gaveUp);
                }),
                onOwnerThread: step =>
                {
                    if (!ReferenceEquals(PlayerManager.GetOnlinePlayer(ownerGuid), player))
                    {
                        log.Info($"[KNOTS] {player.Name} (0x{ownerGuid:X8}) logged out during /knot lower; Knot 0x{knotGuid:X8} was not lowered to Level {requested}");
                        return;
                    }

                    player.EnqueueAction(new ActionEventDelegate(step));
                },
                afterFight: gaveUp => LowerAfterFight(player, knotGuid, requested, gaveUp));
        }

        /// <summary>
        /// Owner thread, after the fight's turn: the Knot may have left the pack meanwhile, so it is found and judged again
        /// (<see cref="AfterFight"/>). Every way out that leaves it unlowered is logged; none consumes it.
        /// </summary>
        private static void LowerAfterFight(Player player, uint knotGuid, int requested, bool gaveUp)
        {
            var found = player.FindObject(knotGuid, Player.SearchLocations.MyInventory);
            var knot = found != null && KnotItems.IsKnot(found) ? found : null;

            var (step, refused) = AfterFight(player.Session == null || player.IsLoggingOut, knot != null, () => Judge(player, knot, requested));

            switch (step)
            {
                case AfterFightStep.OwnerLeaving:
                    log.Info($"[KNOTS] {player.Name} is logging out; Knot 0x{knotGuid:X8} was not lowered");
                    break;

                case AfterFightStep.KnotGone:
                    log.Info($"[KNOTS] Knot 0x{knotGuid:X8} left {player.Name}'s pack; it was not lowered");
                    Say(player, gaveUp
                        ? "Your attempt was given up. That Knot is no longer in your pack, so it was not lowered."
                        : "That Knot is no longer in your pack.");
                    break;

                case AfterFightStep.Refuse:
                    log.Info($"[KNOTS] Knot 0x{knotGuid:X8} of {player.Name} was not lowered (gave up: {gaveUp}): {refused}");
                    Say(player, Refusal(refused, knot.GetProperty(PropertyInt.KnotLevel) ?? 0));
                    break;

                case AfterFightStep.Lower:
                    Apply(player, knot, requested);
                    break;
            }
        }

        private static void Apply(Player player, WorldObject knot, int requested)
        {
            var current = knot.GetProperty(PropertyInt.KnotLevel) ?? 0;

            player.UpdateProperty(knot, PropertyInt.KnotLevel, requested);
            player.UpdateProperty(knot, PropertyString.Name, NameFor(knot.GetProperty(PropertyString.PinnacleKey), requested));
            player.EnqueueBroadcast(new GameMessageUpdateObject(knot));
            ACE.Server.Pinnacles.PinnacleFightManager.DiscardUnstarted(player.Guid.Full, knot.Guid.Full, "Knot lowered");

            log.Info($"[KNOTS] {player.Name} (0x{player.Guid.Full:X8}) lowered Knot 0x{knot.Guid.Full:X8} from Level {current} to Level {requested}");
            Say(player, $"The Knot settles to Level {requested}.");
        }
    }

    /// <summary>
    /// The /knot lower question. Carries the Knot and the target level so Yes can re-validate, and whether the question said
    /// the held attempt would be given up.
    /// </summary>
    public class Confirmation_KnotLower : Confirmation
    {
        public readonly uint KnotGuid;
        public readonly int Level;
        public readonly bool GivesUpAttempt;

        public Confirmation_KnotLower(ObjectGuid playerGuid, uint knotGuid, int level, bool givesUpAttempt)
            : base(playerGuid, ConfirmationType.Yes_No)
        {
            KnotGuid = knotGuid;
            Level = level;
            GivesUpAttempt = givesUpAttempt;
        }

        public override void ProcessConfirmation(bool response, bool timeout = false)
        {
            if (!response || timeout)
                return;

            var player = Player;
            if (player == null)
                return;

            var knotGuid = KnotGuid;
            var level = Level;
            var warned = GivesUpAttempt;

            // Hop onto the player's own queue before touching the Knot, as Confirmation_KnotUse does.
            player.EnqueueAction(new ActionEventDelegate(() => KnotLowering.Confirm(player, knotGuid, level, warned)));
        }
    }
}
