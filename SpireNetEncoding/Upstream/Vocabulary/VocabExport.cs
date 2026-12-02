using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Enchantments;
using MegaCrit.Sts2.Core.Entities.FoolArrows;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Combat;

namespace SpireHost.Obs.Vocab;
public static class VocabExport
{
    public static readonly (string Name, Type Type)[] EnumCategories =
    {
        ("CardType", typeof(CardType)), ("CardRarity", typeof(CardRarity)), ("TargetType", typeof(TargetType)),
        ("CardKeyword", typeof(CardKeyword)), ("CardTag", typeof(CardTag)), ("CardCostColor", typeof(CardCostColor)),
        ("PileType", typeof(PileType)), ("UnplayableReason", typeof(UnplayableReason)), ("OrbEvokeType", typeof(OrbEvokeType)),
        ("CardMultiplayerConstraint", typeof(CardMultiplayerConstraint)), ("IntentType", typeof(IntentType)),
        ("PowerType", typeof(PowerType)), ("PowerStackType", typeof(PowerStackType)), ("PowerInstanceType", typeof(PowerInstanceType)),
        ("RelicRarity", typeof(RelicRarity)), ("RelicStatus", typeof(RelicStatus)), ("PotionRarity", typeof(PotionRarity)),
        ("PotionUsage", typeof(PotionUsage)), ("EnchantmentStatus", typeof(EnchantmentStatus)), ("HpDisplay", typeof(HpDisplay)),
        ("CombatSide", typeof(CombatSide)), ("PlayerTurnPhase", typeof(PlayerTurnPhase)), ("MapPointType", typeof(MapPointType)),
        ("MapPointState", typeof(MapPointState)), ("RoomType", typeof(RoomType)), ("RewardType", typeof(RewardType)),
        ("GameMode", typeof(GameMode)), ("AscensionLevel", typeof(AscensionLevel)), ("ArrowStatus", typeof(ArrowStatus)),
        ("CrystalSphereItemType", typeof(CrystalSphereItemType)), ("CrystalSphereToolType", typeof(CrystalSphereMinigame.CrystalSphereToolType)),
        ("StaticHoverTip", typeof(StaticHoverTip)),
    };

    public const string RelicOptionKey = "RELIC_OPTION";
    public const string ProceedOptionKey = "PROCEED";
    public const string DialogueSuffix = ".dialogue";

    private static readonly Regex DialogueKey = new Regex(@"^(\w+)\.dialogue\.\d+$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The vocab name of an event option (errata V-6): its TextKey when that is in the vocabulary; otherwise the structural
    /// key - "&lt;EVENT&gt;.dialogue" for dialogue buttons, RELIC_OPTION for an option offering a relic (EventOption.FromRelic,
    /// DollRoom's relic choices whose TextKey is the relic's title text, Models.Events/DollRoom.cs:137); else the TextKey (UNK).
    /// </summary>
    public static string EventOptionName(VocabSet v, string textKey, bool offersRelic)
    {
        VocabSet.Category c = v["event_option_key"];
        if (c.Index.ContainsKey(textKey))
        {
            return textKey;
        }
        Match m = DialogueKey.Match(textKey);
        if (m.Success && c.Index.ContainsKey(m.Groups[1].Value + DialogueSuffix))
        {
            return m.Groups[1].Value + DialogueSuffix;
        }
        return offersRelic ? RelicOptionKey : textKey;
    }
}
