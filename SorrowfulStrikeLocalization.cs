using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;

namespace AlphaDefectAdvisor;

[HarmonyPatch(typeof(LocManager), "SetLanguageInternal")]
internal static class SorrowfulStrikeLocalization
{
    private const string Key = "SORROWFUL_STRIKE.description";
    private const string English = "Deal {Damage:diff()} damage.\nAdd {Cards:diff()} [gold]Sadness[/gold] into your [gold]Hand[/gold].";

    internal static void Install()
    {
        new Harmony("local.alphadefect.advisor.sorrowful-strike-localization")
            .CreateClassProcessor(typeof(SorrowfulStrikeLocalization)).Patch();
        if (LocManager.Instance is { Language: "zhs" or "zht" } locale)
            Apply(locale.Language, locale.GetTable("cards"));
    }

    // Install the text before any card descriptions are derived from the new table.
    [HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static void Prefix(string language, Dictionary<string, LocTable> tables)
    {
        if (language is "zhs" or "zht" && tables.TryGetValue("cards", out var cards))
            Apply(language, cards);
    }

    private static void Apply(string language, LocTable cards)
    {
        if (cards.IsLocalKey(Key) && cards.GetRawText(Key) != English) return;
        cards.MergeWith(new Dictionary<string, string> {
            [Key] = language == "zhs"
                ? "造成{Damage:diff()}点伤害。\n将{Cards:diff()}张[gold]悲伤[/gold]加入你的[gold]手牌[/gold]。"
                : "造成 {Damage:diff()} 點傷害。\n將 {Cards:diff()} 張[gold]悲傷[/gold]加入你的[gold]手牌[/gold]。"
        });
    }
}
