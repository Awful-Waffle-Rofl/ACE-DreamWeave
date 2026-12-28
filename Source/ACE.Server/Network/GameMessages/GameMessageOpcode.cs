namespace ACE.Server.Network.GameMessages
{
    public enum GameMessageOpcode
    {
        None                            = 0x0000,
        InventoryRemoveObject           = 0x0024,
        SetStackSize                    = 0x0197,
        PlayerKilled                    = 0x019E,
        EmoteText                       = 0x01E0,
        SoulEmote                       = 0x01E2,
        HearSpeech                      = 0x02BB,
        HearRangedSpeech                = 0x02BC,
        PrivateUpdatePropertyInt        = 0x02CD,
        PublicUpdatePropertyInt         = 0x02CE,
        PrivateUpdatePropertyInt64      = 0x02CF,
        PublicUpdatePropertyInt64       = 0x02D0,
        PrivateUpdatePropertyBool       = 0x02D1,
        PublicUpdatePropertyBool        = 0x02D2,
        PrivateUpdatePropertyFloat      = 0x02D3,
        PublicUpdatePropertyFloat       = 0x02D4,
        PrivateUpdatePropertyString     = 0x02D5,
        PublicUpdatePropertyString      = 0x02D6,
        PrivateUpdatePropertyDataID     = 0x02D7,
        PublicUpdatePropertyDataID      = 0x02D8,
        PrivateUpdatePropertyInstanceID = 0x02D9,
        PublicUpdateInstanceId          = 0x02DA,
        PrivateUpdatePosition           = 0x02DB,
        PublicUpdatePosition            = 0x02DC,
        PrivateUpdateSkill              = 0x02DD,
        PublicUpdateSkill               = 0x02DE,
        PrivateUpdateSkillLevel         = 0x02DF,
        PublicUpdateSkillLevel          = 0x02E0,
        PrivateUpdateAttribute          = 0x02E3,
        PublicUpdateAttribute           = 0x02E4,
        PrivateUpdateVital              = 0x02E7,
        PublicUpdateVital               = 0x02E8,
        PrivateUpdateAttribute2ndLevel  = 0x02E9,
        AdminEnvirons                   = 0xEA60,
        PositionAndMovement             = 0xF619,
        ObjDescEvent                    = 0xF625,
        CharacterCreateResponse         = 0xF643,
        CharacterRestoreResponse        = 0xF643, // This is a duplicate...
        CharacterLogOff                 = 0xF653,
        CharacterDelete                 = 0xF655,
        CharacterCreate                 = 0xF656,
        CharacterEnterWorld             = 0xF657,
        CharacterList                   = 0xF658,
        CharacterError                  = 0xF659,
        ForceObjectDescSend             = 0xF6EA,
        ObjectCreate                    = 0xF745,
        PlayerCreate                    = 0xF746,
        ObjectDelete                    = 0xF747,
        UpdatePosition                  = 0xF748,
        ParentEvent                     = 0xF749,
        PickupEvent                     = 0xF74A,
        SetState                        = 0xF74B,
        MovementEvent                   = 0xF74C,
        Motion                          = 0xF74C,
        VectorUpdate                    = 0xF74E,
        Sound                           = 0xF750,
        PlayerTeleport                  = 0xF751,
        AutonomousPosition              = 0xF753,
        PlayScriptId                    = 0xF754,
        PlayEffect                      = 0xF755,
        GameEvent                       = 0xF7B0,
        GameAction                      = 0xF7B1,
        AccountBanned                   = 0xF7C1,
        CharacterEnterWorldRequest      = 0xF7C8,
        GetServerVersion                = 0xF7CC,
        FriendsOld                      = 0xF7CD,
        CharacterRestore                = 0xF7D9,
        AccountBoot                     = 0xF7DC,
        UpdateObject                    = 0xF7DB,
        TurbineChat                     = 0xF7DE,
        CharacterEnterWorldServerReady  = 0xF7DF,
        ServerMessage                   = 0xF7E0,
        ServerName                      = 0xF7E1,
        DDD_DataMessage                 = 0xF7E2,
        DDD_RequestDataMessage          = 0xF7E3,
        DDD_ErrorMessage                = 0xF7E4,
        DDD_Interrogation               = 0xF7E5,
        DDD_InterrogationResponse       = 0xF7E6,
        DDD_BeginDDD                    = 0xF7E7,
        DDD_BeginPullDDD                = 0xF7E8,
        DDD_IterationData               = 0xF7E9,
        DDD_EndDDD                      = 0xF7EA,

        // DreamWeave web client extensions (Docs/WebClient/character-summaries-v1.md). 0x4457 is "DW"; the retail
        // client never sends or expects these, so the unmodified retail client is unaffected.
        DreamWeaveCharacterSummariesRequest  = 0x44570001,
        DreamWeaveCharacterSummariesResponse = 0x44570002,

        // DreamWeave quest-status feed (Docs/WebClient/quest-status-v1.md). The update is sent only to sessions
        // that subscribed, which only the web client does.
        QuestStatusSubscribe                 = 0x44570003,
        QuestStatusUpdate                    = 0x44570004,

        // DreamWeave autoplay zone feed (Docs/WebClient/autoplay-zone-v1.md): tells the web client when the player is
        // inside a Thread, where automation is banned. The update is sent only to sessions that subscribed.
        AutoPlayZoneSubscribe                = 0x44570005,
        AutoPlayZoneUpdate                   = 0x44570006,

        // DreamWeave command list (Docs/WebClient/command-list-v1.md): the slash/@ commands the session may use, for the
        // web client's autocomplete. The response is sent only in reply to a request, which only the web client makes.
        DreamWeaveCommandListRequest         = 0x44570007,
        DreamWeaveCommandListResponse        = 0x44570008,

        // DreamWeave world pins (Docs/WebClient/pins-v1.md): up to 5 pins per player and the quest pins, pushed to subscribed sessions.
        PinSubscribe                         = 0x44570009,
        PinUpdate                            = 0x4457000A,
        PinRequest                           = 0x4457000B,

        // DreamWeave quest tracker (Docs/WebClient/quest-tracker-v1.md): the primary quest, its steps and its pin, pushed to subscribed sessions.
        QuestTrackerSubscribe                = 0x4457000C,
        QuestTrackerUpdate                   = 0x4457000D,
        QuestTrackerRequest                  = 0x4457000E,

        // DreamWeave web UI layout (Docs/WebClient/ui-layout-v1.md): per-character window snap intent; the retail client never sends these.
        UiLayoutRequest                      = 0x4457000F,
        UiLayoutUpdate                       = 0x44570010,
        UiLayoutSave                         = 0x44570011,

        // DreamWeave debuff feed (Docs/WebClient/debuff-feed-v1.md): the debuffs on every creature a subscribed session can see; the retail client never subscribes.
        DebuffSubscribe                      = 0x44570012,
        DebuffUpdate                         = 0x44570013,

        // DreamWeave Nav-to route feed (Docs/WebClient/nav-route-v1.md): the server-planned route to a Quests & Pins indicator; the retail client never sends the request.
        NavRequest                           = 0x44570014,
        NavRoute                             = 0x44570015,

        // DreamWeave Rynth policy feed (Docs/WebClient/rynth-policy-v1.md): whether the web client's "Connect Rynth" link is allowed; the retail client never subscribes.
        RynthPolicySubscribe                 = 0x44570016,
        RynthPolicyUpdate                    = 0x44570017,

        // DreamWeave health feed (Docs/WebClient/health-feed-v1.md): the health percent of every hurt monster and pet a subscribed session can see; the retail client never subscribes.
        HealthSubscribe                      = 0x44570018,
        HealthUpdate                         = 0x44570019,
    }
}
