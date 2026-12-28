using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ACE.Server.WebChargen
{
    /// <summary>
    /// The DreamWeave web client character-creation catalog, schema v1 (GET /v1/webclient/chargen).
    /// Two layers: <see cref="Rules"/>, computed live from the server's own dat CharGen (names and counts
    /// only - no art, palettes, RGB or other dat bytes), and <see cref="Presets"/>, authored by the owner in
    /// Content/json/webclient/chargen-presets.json and validated against the rules at server start.
    /// Property names serialize as snake_case (<see cref="ChargenJson.Options"/>), like the rest of the market API: the
    /// preset file, this route, the market proxy and the creator share ONE schema (plan invariant 5).
    /// </summary>
    public sealed class ChargenCatalog
    {
        public const int SchemaVersion = 1;

        public int V { get; set; } = SchemaVersion;
        public ChargenRules Rules { get; set; }
        public List<ChargenPreset> Presets { get; set; } = new List<ChargenPreset>();
    }

    public sealed class ChargenRules
    {
        /// <summary>Lowest value one attribute may take (PlayerFactory.MinAttributeValue).</summary>
        public int AttributeMin { get; set; }

        /// <summary>Highest value one attribute may take (PlayerFactory.MaxAttributeValue).</summary>
        public int AttributeMax { get; set; }

        /// <summary>The length of the SkillAdvancementClass array a CharacterCreate must carry (55).</summary>
        public int SkillSlots { get; set; }

        public List<ChargenHeritage> Heritages { get; set; } = new List<ChargenHeritage>();

        /// <summary>One row per index of the skill index space, 0 to SkillSlots-1, in index order.</summary>
        public List<ChargenSkill> Skills { get; set; } = new List<ChargenSkill>();

        public List<ChargenStartArea> StartAreas { get; set; } = new List<ChargenStartArea>();
    }

    public sealed class ChargenHeritage
    {
        public int Id { get; set; }
        public string Name { get; set; }

        /// <summary>False for the Olthoi heritages while olthoi_play_disabled is on.</summary>
        public bool Enabled { get; set; }

        /// <summary>The sum all six attributes may reach.</summary>
        public int AttributeCredits { get; set; }

        public int SkillCredits { get; set; }

        /// <summary>The retail start areas this heritage's own creator offers first, and then as alternates.</summary>
        public List<int> PrimaryStartAreas { get; set; } = new List<int>();
        public List<int> SecondaryStartAreas { get; set; } = new List<int>();

        /// <summary>The retail templates; <c>index</c> is what a CharacterCreate sends as TemplateOption.</summary>
        public List<ChargenTemplate> Templates { get; set; } = new List<ChargenTemplate>();

        public List<ChargenGender> Genders { get; set; } = new List<ChargenGender>();

        /// <summary>Resolved credit cost per chargen skill: this heritage's override if the dat has one, else the SkillTable's.</summary>
        public List<ChargenSkillCost> SkillCosts { get; set; } = new List<ChargenSkillCost>();
    }

    public sealed class ChargenTemplate
    {
        public int Index { get; set; }
        public string Name { get; set; }
    }

    public sealed class ChargenGender
    {
        /// <summary>The dat key a CharacterCreate sends as Gender: 1 is Male, 2 is Female.</summary>
        public int Id { get; set; }
        public string Name { get; set; }
        public ChargenAppearanceCounts Counts { get; set; } = new ChargenAppearanceCounts();

        /// <summary>Clothing colours as the VALUES a CharacterCreate carries; see <see cref="ChargenClothingColorIds"/>.</summary>
        public ChargenClothingColorIds ClothingColorIds { get; set; } = new ChargenClothingColorIds();
    }

    /// <summary>
    /// The palette TEMPLATE ids a clothing colour choice may take, per garment style. A CharacterCreate's
    /// HeadgearColor / ShirtColor / PantsColor / FootwearColor is one of these ids, NOT an index into a list:
    /// PlayerFactory hands the value to GetClothingObject, which uses it as the item's palette template (a key of
    /// the item's ClothingTable.ClothingSubPalEffects). Each outer list is indexed by the garment's style index
    /// (its count is <see cref="ChargenAppearanceCounts"/>); the inner list is that garment's colours in retail's
    /// spot order: the keys of the garment's ClothingSubPalEffects, in the dat's order, that are also in the sex's
    /// ClothingColorsList (CharGenState::StoreColorInformation). The client's colour spot is an index into the
    /// inner list and it sends the id at that index. These small ids are the one deliberate exception to the
    /// catalog's names-and-counts rule: a creator with no dat cannot send a valid colour without them. All four
    /// lists are empty for heritages whose clothing the server ignores (Gearknight, Olthoi, OlthoiAcid).
    /// </summary>
    public sealed class ChargenClothingColorIds
    {
        public List<List<int>> Headgear { get; set; } = new List<List<int>>();
        public List<List<int>> Shirts { get; set; } = new List<List<int>>();
        public List<List<int>> Pants { get; set; } = new List<List<int>>();
        public List<List<int>> Footwear { get; set; } = new List<List<int>>();
    }

    /// <summary>List sizes only; every CharacterCreate appearance index must be below its count. The four clothing counts are 0 for heritages whose clothing the server ignores.</summary>
    public sealed class ChargenAppearanceCounts
    {
        public int HairStyles { get; set; }
        public int HairColors { get; set; }
        public int EyeColors { get; set; }

        /// <summary>Eye strips ("eyes" in the retail creator).</summary>
        public int Eyes { get; set; }
        public int Noses { get; set; }
        public int Mouths { get; set; }

        /// <summary>Palettes in the skin palette set; the skin shade is a 0..1 fraction of this range.</summary>
        public int SkinShades { get; set; }

        public int Headgear { get; set; }
        public int Shirts { get; set; }
        public int Pants { get; set; }
        public int Footwear { get; set; }
    }

    public sealed class ChargenSkill
    {
        public int Id { get; set; }
        public string Name { get; set; }

        /// <summary>True when the retail creator offers the skill and a preset may train it.</summary>
        public bool Trainable { get; set; }

        /// <summary>True when a preset may also specialize it (needs Trainable).</summary>
        public bool Specializable { get; set; }
    }

    public sealed class ChargenSkillCost
    {
        public int Skill { get; set; }

        /// <summary>Credits to train the skill.</summary>
        public int Trained { get; set; }

        /// <summary>Further credits to upgrade a trained skill to specialized (so a specialized skill costs Trained + Specialize).</summary>
        public int Specialize { get; set; }
    }

    public sealed class ChargenStartArea
    {
        public int Index { get; set; }
        public string Name { get; set; }
    }

    /// <summary>
    /// One owner-authored preset, as it is written in the presets file and served. The authoring contract
    /// is documented at the top of Content/json/webclient/chargen-presets.json.
    /// </summary>
    public sealed class ChargenPreset
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }

        /// <summary>A key the web app resolves to owner art; never a path or dat id.</summary>
        public string ArtKey { get; set; }

        public int Order { get; set; }

        /// <summary>Heritage ids the preset may be used with.</summary>
        public List<int> Heritages { get; set; } = new List<int>();

        /// <summary>Gender ids (1 Male, 2 Female) the preset may be used with.</summary>
        public List<int> Genders { get; set; } = new List<int>();

        /// <summary>The retail template index the creator sends as TemplateOption.</summary>
        public int TemplateOption { get; set; }

        public ChargenPresetAttributes Attributes { get; set; } = new ChargenPresetAttributes();
        public ChargenPresetSkills Skills { get; set; } = new ChargenPresetSkills();
        public ChargenPresetEditable Editable { get; set; } = new ChargenPresetEditable();

        /// <summary>A start area index (a JSON number) or the string "choose". Serialized by runtime type.</summary>
        public object StartArea { get; set; }
    }

    public sealed class ChargenPresetAttributes
    {
        public int Strength { get; set; }
        public int Endurance { get; set; }
        public int Coordination { get; set; }
        public int Quickness { get; set; }
        public int Focus { get; set; }
        public int Self { get; set; }

        [JsonIgnore]
        public int Total => Strength + Endurance + Coordination + Quickness + Focus + Self;
    }

    public sealed class ChargenPresetSkills
    {
        public List<int> Specialized { get; set; } = new List<int>();
        public List<int> Trained { get; set; } = new List<int>();
    }

    public sealed class ChargenPresetEditable
    {
        public const string SkillsNone = "none";
        public const string SkillsAddTrained = "add_trained";
        public const string SkillsFull = "full";

        public bool Attributes { get; set; }

        /// <summary>"none", "add_trained" or "full".</summary>
        public string Skills { get; set; }

        public bool Appearance { get; set; }
    }

    internal static class ChargenJson
    {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };
    }
}
