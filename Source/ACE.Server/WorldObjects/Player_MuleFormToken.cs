using ACE.Database;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pvp.Rules;

namespace ACE.Server.WorldObjects
{
    partial class Player
    {
        /// <summary>
        /// Mule form tokens: an attuned token in this player's pack records one kill when THIS player,
        /// or THIS player's combat pet, lands the killing blow on a creature of the wcid it is attuned
        /// to, or on a look-alike of it (same weenie name and CreatureType). Called from Creature.OnDeath: directly, beside <see cref="ApplyKillFillVesselCreatureDeath"/>,
        /// for the player's own killing blow (a finishing DoT tick the player owns included); and queued
        /// onto this player's own action queue for a pet's killing blow (a DoT the pet cast included),
        /// because this player may be ticked by another landblock group than the victim. OnDeath's onDeathEntered
        /// guard and its if / else-if make it fire at most once per death, so there is no second guard here.
        ///
        /// ONLY THE KILLING BLOW IS CREDITED. The dispatch site resolves its player from
        /// DamageHistory.LastDamager - the last entry in the victim's damage log - so a
        /// fellowship-mate who did most of the damage and a bystander get nothing. A pet's killing blow
        /// credits the pet's owner (owner ruling 2026-11-28); the kill-fill vessel still does not.
        ///
        /// The match is the attuned WeenieClassId first, then <see cref="MuleFormToken.IsLookAlike"/>
        /// (same weenie name AND CreatureType: day and night versions of one monster), so a Tusker Guard
        /// and a Tusker are still different attunements. Monster victims only: players (PvP), pets and self-kills are filtered
        /// here, the same exclusions the neighbouring death dispatches own.
        ///
        /// EVERY WRITE GOES THROUGH <see cref="UpdateProperty(WorldObject, PropertyInt, int?, bool)"/>
        /// AND ITS STRING SIBLING, never SetProperty. UpdateProperty sets the property AND enqueues the
        /// client update; SetProperty alone writes the biota and sends nothing, so the fill bar would
        /// stay frozen and the description stale while the server was working perfectly. Nothing is
        /// saved to the shard here - the count rides the ordinary periodic player save, because forcing
        /// a save per kill buys a few seconds of durability for real write amplification.
        ///
        /// This method is not unit-tested and cannot be: UpdateProperty reaches SendNetwork, which
        /// dereferences Session with no null check, and constructing a Player at all pulls in the world
        /// database. It is kept as thin as it can be for exactly that reason, with every decision it
        /// makes owned by the pure statics in <see cref="MuleFormToken"/>; the behaviour is covered by
        /// the live rows in Docs/VERIFY-QUEUE.md.
        /// </summary>
        public void ApplyMuleFormTokenCreatureDeath(Creature victim)
        {
            if (victim == null || victim == this || PvpClassifier.IsPvp(this, victim) || victim is Pet)
                return;

            var token = MuleFormToken.FindFillableToken(this, victim.WeenieClassId, DatabaseManager.World.GetCachedWeenie);

            if (token == null)
                return;

            var maxStructure = MuleFormToken.GetMaxStructure(token);
            var structure = MuleFormToken.NextStructure(MuleFormToken.GetStructure(token), maxStructure);

            var donorName = MuleFormToken.GetDonorName(token, DatabaseManager.World.GetCachedWeenie, victim.Name);

            UpdateProperty(token, PropertyInt.Structure, structure);
            UpdateProperty(token, PropertyString.LongDesc, MuleFormToken.ComposeLongDesc(donorName, structure, maxStructure));

            if (structure < maxStructure)
                return;

            // Reaching capacity is a one-way transition - FindFillableToken skips a full token from
            // here on - so the rename and the message each land exactly once for this token.
            var baseName = MuleFormToken.GetBaseName(token);

            UpdateProperty(token, PropertyString.Name, MuleFormToken.ComposeName(baseName, donorName, complete: true));

            Session?.Network.EnqueueSend(new GameMessageSystemChat(MuleFormToken.ComposeFullMessage(baseName), ChatMessageType.Broadcast));
        }
    }
}
