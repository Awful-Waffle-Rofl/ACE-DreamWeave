using System;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// A Use (GameAction 0x36) of the player's own guid. A player is not a useable object (the player weenie carries
    /// ItemUseable No), and the retail client never sends one: ItemHolder::UseObject @ 00588a80 returns at
    /// `param_1 == GetPlayerID()`. A client that does send one (dreamweave-web's double-click on its own body did) must
    /// still be answered: the client raised its busy count (the hourglass cursor) with the send and only a UseDone
    /// lowers it.
    ///
    /// Routing it through CreateMoveToChain(self) answered nothing under FastTick. CreateTurnToChain2 / CreateMoveToChain2
    /// park the callback in Player.MoveToParams and set IsPlayerMovingTo2, then start a movement toward the player's own
    /// physics object; MoveToManager finishes a movement whose target is the mover with CleanUp() and no weenie callback
    /// (MoveToManager::MoveToObject @ 00529680 does the same), so Player.OnMoveComplete never runs, the callback never
    /// fires, and the Player_Tick stranded-callback sweep skips it because IsPlayerMovingTo2 stays true. The count stayed
    /// raised until some later Use superseded the parked callback (CheckMoveToParams).
    /// </summary>
    internal static class UseOfSelf
    {
        /// <summary>
        /// True when <paramref name="itemGuid"/> is the player's own guid; the Use is then answered with one UseDone
        /// (no error: the retail client says nothing for it either) and the caller must stop.
        /// </summary>
        public static bool TryAnswer(uint itemGuid, uint playerGuid, Action sendUseDone)
        {
            if (itemGuid != playerGuid)
                return false;

            sendUseDone();
            return true;
        }
    }
}
