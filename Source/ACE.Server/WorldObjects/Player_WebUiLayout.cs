using ACE.Entity.Enum.Properties;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WebUiLayout;

namespace ACE.Server.WorldObjects
{
    partial class Player
    {
        /// <summary>
        /// Answers a UiLayoutRequest with the stored web UI layout (PropertyString.WebUiLayout 9045), or a None update when
        /// nothing valid is stored. Runs on the player's action queue. Docs/WebClient/ui-layout-v1.md.
        /// </summary>
        public void SendWebUiLayout()
        {
            Session?.Network.EnqueueSend(new GameMessageUiLayoutUpdate(UiLayoutWire.EncodeUpdate(GetProperty(PropertyString.WebUiLayout))));
        }

        /// <summary>Stores an already validated layout record. Runs on the player's action queue.</summary>
        public void SaveWebUiLayout(string json)
        {
            SetProperty(PropertyString.WebUiLayout, json);
        }
    }
}
