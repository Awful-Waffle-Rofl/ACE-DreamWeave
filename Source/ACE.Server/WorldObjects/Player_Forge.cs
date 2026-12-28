using ACE.Entity.Enum;
using ACE.Server.Entity;

namespace ACE.Server.WorldObjects
{
    partial class Player
    {
        /// <summary>
        /// /forge &lt;material&gt; [count|all] (Command/Handlers/ForgeCommands.cs): forges Hammers from full salvage bags in
        /// the pack, anywhere, through the same confirm-and-loop the Salvage Forge NPC's give path uses.
        /// <paramref name="count"/> null means as many as possible.
        /// </summary>
        public void HandleActionForge(MaterialType material, int? count)
        {
            SalvageForgeBatch.RequestBatch(this, material, count, targetBagGuid: null);
        }
    }
}
