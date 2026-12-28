using System;
using System.Collections.Generic;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// The pure half of the one-time first-level-up notice: the gate, the text, and the latch-then-send order.
    /// It fires when a character first leaves level 1, not on its first experience: that first grant is usually a
    /// few points from a skill use, too little to raise anything, so a "spend it now" prompt there only confused.
    /// Shaped on ThreadGuideFlow.ShouldShowNotice / SendNoticeIfDue.
    /// </summary>
    public static class FirstLevelUpNotice
    {
        public const string Main =
            "You have gained your first level! You now have experience to spend: open your character panel and use your unassigned experience to raise an Attribute or a Skill.";

        public const string StrengthOnly =
            "Your Strength is 10. Raise it first, so your armor and weapons do not overburden you.";

        public const string EnduranceOnly =
            "Your Endurance is 10. Raise it first, for more health and stamina, so you do not die quickly.";

        public const string Both =
            "Your Strength and Endurance are 10. Raise them first: Strength carries your gear without burden, and Endurance keeps you alive.";

        /// <summary>
        /// True iff the setting is on, the latch is unset, and this level-up took the character up from level 1.
        /// A character already past level 1 never sees it, whatever its latch says.
        /// </summary>
        public static bool ShouldShow(bool enabled, bool shown, int startingLevel, int newLevel)
            => enabled && !shown && startingLevel <= 1 && newLevel > startingLevel;

        /// <summary>The main line, then one extra line when the innate Strength and/or Endurance is exactly 10.</summary>
        public static IReadOnlyList<string> Lines(uint innateStr, uint innateEnd)
        {
            var str = innateStr == 10;
            var end = innateEnd == 10;

            if (str && end) return new[] { Main, Both };
            if (str) return new[] { Main, StrengthOnly };
            if (end) return new[] { Main, EnduranceOnly };
            return new[] { Main };
        }

        /// <summary>The popup body: the lines joined with a blank line between.</summary>
        public static string PopupText(IReadOnlyList<string> lines) => string.Join("\n\n", lines);

        /// <summary>
        /// Latch FIRST, then send, so a failing send can never cause a second notice. A throwing send is reported
        /// through onSendError and swallowed: the caller (CheckForLevelup) must keep going, and the latch is already
        /// set, so the only loss is this one notice. The seam the tests drive: everything the Player half reads is a parameter.
        /// </summary>
        public static bool SendIfDue(bool enabled, bool shown, int startingLevel, int newLevel, uint innateStr, uint innateEnd,
            Action latch, Action<string, IReadOnlyList<string>> send, Action<Exception> onSendError)
        {
            if (!ShouldShow(enabled, shown, startingLevel, newLevel))
                return false;

            latch?.Invoke();

            try
            {
                var lines = Lines(innateStr, innateEnd);
                send?.Invoke(PopupText(lines), lines);
            }
            catch (Exception ex)
            {
                onSendError?.Invoke(ex);
            }

            return true;
        }
    }

    partial class Player
    {
        /// <summary>Whether the one-time first-level-up notice has been shown. Absent means not yet.</summary>
        public bool FirstLevelUpNoticeShown
        {
            get => GetProperty(PropertyBool.FirstLevelUpNoticeShown) ?? false;
            set { if (!value) RemoveProperty(PropertyBool.FirstLevelUpNoticeShown); else SetProperty(PropertyBool.FirstLevelUpNoticeShown, value); }
        }

        /// <summary>
        /// Called from CheckForLevelup (the player's own thread) after a level-up. Fires only when the level-up started
        /// at level 1, so veterans never see it. The latch is set and saved before anything is sent.
        /// </summary>
        public void SendFirstLevelUpNoticeIfDue(int startingLevel, int newLevel)
        {
            FirstLevelUpNotice.SendIfDue(
                PropertyManager.GetBool("first_level_up_notice_enabled").Item,
                FirstLevelUpNoticeShown,
                startingLevel,
                newLevel,
                Strength.StartingValue,
                Endurance.StartingValue,
                latch: () =>
                {
                    FirstLevelUpNoticeShown = true;
                    SaveBiotaToDatabase();
                },
                send: (popup, lines) =>
                {
                    Session.Network.EnqueueSend(new GameEventPopupString(Session, popup));
                    foreach (var line in lines)
                        Session.Network.EnqueueSend(new GameMessageSystemChat(line, ChatMessageType.Advancement));
                },
                onSendError: ex => log.Error($"{Name}.SendFirstLevelUpNoticeIfDue send failed: {ex}"));
        }
    }
}
