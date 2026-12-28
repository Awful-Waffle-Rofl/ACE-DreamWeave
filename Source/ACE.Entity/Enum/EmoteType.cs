namespace ACE.Entity.Enum
{
    /// <summary>
    /// exported from the decompiled client.  actual usage of these is 100% speculative.
    /// </summary>
    public enum EmoteType
    {
        Invalid                       = 0,
        InvalidVendor                 = 0,
        Act                           = 1,
        AwardXP                       = 2,
        Give                          = 3,
        MoveHome                      = 4,
        Motion                        = 5,
        Move                          = 6,
        PhysScript                    = 7,
        Say                           = 8,
        Sound                         = 9,
        Tell                          = 10,
        Turn                          = 11,
        TurnToTarget                  = 12,
        TextDirect                    = 13,
        CastSpell                     = 14,
        Activate                      = 15,
        WorldBroadcast                = 16,
        LocalBroadcast                = 17,
        DirectBroadcast               = 18,
        CastSpellInstant              = 19,
        UpdateQuest                   = 20,
        InqQuest                      = 21,
        StampQuest                    = 22,
        StartEvent                    = 23,
        StopEvent                     = 24,
        BLog                          = 25,
        AdminSpam                     = 26,
        TeachSpell                    = 27,
        AwardSkillXP                  = 28,
        AwardSkillPoints              = 29,
        InqQuestSolves                = 30,
        EraseQuest                    = 31,
        DecrementQuest                = 32,
        IncrementQuest                = 33,
        AddCharacterTitle             = 34,
        InqBoolStat                   = 35,
        InqIntStat                    = 36,
        InqFloatStat                  = 37,
        InqStringStat                 = 38,
        InqAttributeStat              = 39,
        InqRawAttributeStat           = 40,
        InqSecondaryAttributeStat     = 41,
        InqRawSecondaryAttributeStat  = 42,
        InqSkillStat                  = 43,
        InqRawSkillStat               = 44,
        InqSkillTrained               = 45,
        InqSkillSpecialized           = 46,
        AwardTrainingCredits          = 47,
        InflictVitaePenalty           = 48,
        AwardLevelProportionalXP      = 49,
        AwardLevelProportionalSkillXP = 50,
        InqEvent                      = 51,
        ForceMotion                   = 52,
        SetIntStat                    = 53,
        IncrementIntStat              = 54,
        DecrementIntStat              = 55,
        CreateTreasure                = 56,
        ResetHomePosition             = 57,
        InqFellowQuest                = 58,
        InqFellowNum                  = 59,
        UpdateFellowQuest             = 60,
        StampFellowQuest              = 61,
        AwardNoShareXP                = 62,
        SetSanctuaryPosition          = 63,
        TellFellow                    = 64,
        FellowBroadcast               = 65,
        LockFellow                    = 66,
        Goto                          = 67,
        PopUp                         = 68,
        SetBoolStat                   = 69,
        SetQuestCompletions           = 70,
        InqNumCharacterTitles         = 71,
        Generate                      = 72,
        PetCastSpellOnOwner           = 73,
        TakeItems                     = 74,
        InqYesNo                      = 75,
        InqOwnsItems                  = 76,
        DeleteSelf                    = 77,
        KillSelf                      = 78,
        UpdateMyQuest                 = 79,
        InqMyQuest                    = 80,
        StampMyQuest                  = 81,
        InqMyQuestSolves              = 82,
        EraseMyQuest                  = 83,
        DecrementMyQuest              = 84,
        IncrementMyQuest              = 85,
        SetMyQuestCompletions         = 86,
        MoveToPos                     = 87,
        LocalSignal                   = 88,
        InqPackSpace                  = 89,
        RemoveVitaePenalty            = 90,
        SetEyeTexture                 = 91,
        SetEyePalette                 = 92,
        SetNoseTexture                = 93,
        SetNosePalette                = 94,
        SetMouthTexture               = 95,
        SetMouthPalette               = 96,
        SetHeadObject                 = 97,
        SetHeadPalette                = 98,
        TeleportTarget                = 99,
        TeleportSelf                  = 100,
        StartBarber                   = 101,
        InqQuestBitsOn                = 102,
        InqQuestBitsOff               = 103,
        InqMyQuestBitsOn              = 104,
        InqMyQuestBitsOff             = 105,
        SetQuestBitsOn                = 106,
        SetQuestBitsOff               = 107,
        SetMyQuestBitsOn              = 108,
        SetMyQuestBitsOff             = 109,
        UntrainSkill                  = 110,
        SetAltRacialSkills            = 111,
        SpendLuminance                = 112,
        AwardLuminance                = 113,
        InqInt64Stat                  = 114,
        SetInt64Stat                  = 115,
        OpenMe                        = 116,
        CloseMe                       = 117,
        SetFloatStat                  = 118,
        AddContract                   = 119,
        RemoveContract                = 120,
        InqContractsFull              = 121,

        // Unknown Id Emotes & Custom Emotes
        Enlightenment                 = 9001,
        MuleConversion                = 9002,

        /// <summary>
        /// Non-retail. Message = an allowlisted claim key (RewardClaimAllowlist). Atomically records a
        /// once-per-account, once-per-IP claim and branches TestSuccess (granted, or ungated) or
        /// TestFailure (already claimed), both looked up by Quest == Message.
        /// </summary>
        ClaimRewardOnce               = 9003,

        /// <summary>
        /// Non-retail. Message = a PvP daily giver's name (PvpDailyCatalog.Vidorian / Ferah / LerRhan). Sends the target player their
        /// standing on that giver's PvP dailies as [Arena] chat lines (Player.SendPvpDailyStatus). Not branching; runs no emote set.
        /// </summary>
        PvpDailyStatus                = 9004,

        /// <summary>
        /// Non-retail. Gives the target player one Fiber (Knots, wcid 1007000) stamped at the player's CURRENT level
        /// (DriftTierRewards.GiveFiber). Never lost to burden: pack with the burden check, then without it, then at the player's feet
        /// with a Tell; only the PvP template gate refuses it, as it refuses EmoteType.Give. A reward chain still gates on InqPackSpace
        /// so the Fiber lands in the pack. No fields are read. Not branching.
        /// </summary>
        GiveFiber                     = 9005,

        /// <summary>
        /// Non-retail. Message = "&lt;tierId&gt;:arm" (a Content/drift-tiers/&lt;tierId&gt;.json id). Fired by the tier's turn-in NPC, normally from
        /// a Refuse set: when the tier is enabled and idle and the player holds every tome, takes one of each, Tells the accepted text and
        /// arms the tier (DriftTierTurnIn); otherwise Tells the busy or missing-tomes text and touches nothing. Not branching; runs no emote set.
        /// </summary>
        DriftTier                     = 9006,

        /// <summary>
        /// Non-retail. Awards quest XP that is a full level up to an anchor level, then keeps growing in raw XP while covering a shrinking
        /// fraction of a level. Min = anchor level; Percent = growth per level above the anchor; Max64 = optional cap (0 or null = uncapped).
        /// At level L &lt;= anchor pays the XP from L to L+1; above it, round(XP(anchor to anchor+1) * Percent^(L - anchor)), then min with Max64.
        /// Paid through EarnXP as quest XP, shared like AwardLevelProportionalXP. Not branching.
        /// </summary>
        AwardDecayingLevelXP          = 9007,

        /// <summary>
        /// Non-retail. Used by Deed-Counter Watari Jun (1000310): claims every quest stamp reward crate and Drift Pack the target player's
        /// ACCOUNT has reached (the account high-water mark) and not yet claimed, once per account per rung, through the reward_claim ledger
        /// (QuestStampRewardClaims). Reads no fields. Fails closed (records nothing) when any of its switches is off. Not branching; runs no emote set.
        /// </summary>
        ClaimQuestStampRewards        = 9008
    }
}
