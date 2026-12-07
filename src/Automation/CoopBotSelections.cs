#if !STS2_STABLE
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;
using Sts2Headless;
using Decision = Sts2Headless.Decision;
using DecisionKind = Sts2Headless.DecisionKind;

namespace AlphaDefectAdvisor;

internal sealed partial class CoopBotIntegration
{
    private Func<IEnumerable<object>, Player, string, IEnumerable<CardModel>> cardCandidates = null!;
    private Func<Player, bool> hasNativeSelector = null!;
    private MethodInfo legacySelect = null!;
    private Func<RestSiteSynchronizer, Player, Task> legacyCamp = null!;
    private Dictionary<ulong, ulong> campMendTargets = null!;
    [ThreadStatic] private static bool runningLegacyCamp;

    private void InstallSelections(Harmony harmony, Func<string, Type> typeFor)
    {
        var dispatcher = typeFor("BotCardChoiceDispatcher");
        cardCandidates = AccessTools.Method(dispatcher, "ExtractCards").CreateDelegate<Func<IEnumerable<object>, Player, string, IEnumerable<CardModel>>>();
        hasNativeSelector = AccessTools.Method(typeFor("BotSeatSelectorPatch"), "HasNativeSelection").CreateDelegate<Func<Player, bool>>();
        legacySelect = AccessTools.Method(dispatcher, "TrySelect");
        harmony.Patch(AccessTools.Method(dispatcher, "TrySelectAsync"),
            prefix: new HarmonyMethod(typeof(CoopBotIntegration), nameof(PreferCardSelection)));
        var camp = typeFor("BotRestSitePatch");
        var complete = AccessTools.Method(camp, "CompleteForBot");
        legacyCamp = complete.CreateDelegate<Func<RestSiteSynchronizer, Player, Task>>();
        campMendTargets = (Dictionary<ulong, ulong>)AccessTools.Field(camp, "PlannedPatients").GetValue(null)!;
        harmony.Patch(complete, prefix: new HarmonyMethod(typeof(CoopBotIntegration), nameof(PreferCamp)));
    }

    private static bool PreferCardSelection(MethodBase method, object[] args, ref Task<object?>? selection, ref bool __result)
    {
        var manager = RunManager.Instance;
        if (bridge is not { } integration || manager.NetService is not (NetHostGameService or NetClientGameService) ||
            manager.DebugOnlyGetState() is not { } run || !TryGetSelectionKind(method.Name, args, out var kind, out var pile, out var entry)) return true;
        var bot = args.OfType<Player>().FirstOrDefault() ?? args.OfType<IEnumerable<CardModel>>().FirstOrDefault()?.FirstOrDefault()?.Owner;
        if (bot == null || !integration.isBot(bot.NetId) || integration.hasNativeSelector(bot)) return true;

        var cards = integration.cardCandidates(args, bot, method.Name).ToArray();
        var prefs = args.OfType<CardSelectorPrefs>().Cast<CardSelectorPrefs?>().FirstOrDefault();
        bool canSkip = kind == CardSelectKind.ChooseACard && args.OfType<bool>().FirstOrDefault() &&
            manager.ActionExecutor.CurrentlyRunningAction is not UsePotionAction;
        int minimum = Math.Clamp(prefs?.MinSelect ?? (canSkip ? 0 : 1), 0, cards.Length);
        int maximum = Math.Clamp(prefs?.MaxSelect ?? 1, minimum, cards.Length);
        if (maximum == 0 || cards.Length <= minimum) return true;
        var source = args.OfType<AbstractModel>().LastOrDefault();
        var prompt = prefs?.Prompt;
        var context = new CardSelectContext {
            Kind = kind, Pile = pile, Entry = entry, Player = bot, Options = cards,
            MinSelect = minimum, MaxSelect = maximum, RawMin = prefs?.MinSelect ?? 0, RawMax = prefs?.MaxSelect ?? 1,
            InstanceCount = cards.Length, OptionPicked = new int[cards.Length], Prefs = prefs,
            CanSkip = minimum == 0, Cancelable = prefs?.Cancelable == true,
            RequireManualConfirmation = prefs?.RequireManualConfirmation == true,
            InCombat = CombatManager.Instance.IsInProgress,
            PromptTable = prompt?.LocTable ?? "", PromptKey = prompt?.LocEntryKey ?? "", SourceModel = source,
            Enchantment = source as EnchantmentModel, EnchantmentAmount = args.OfType<int>().FirstOrDefault(),
            ContextKind = args.OfType<PlayerChoiceContext>().FirstOrDefault() switch {
                GameActionPlayerChoiceContext => ChoiceContextKind.GameAction,
                HookPlayerChoiceContext => ChoiceContextKind.Hook,
                null => ChoiceContextKind.None,
                _ => ChoiceContextKind.Blocking
            }
        };
        if (kind == CardSelectKind.ChooseACard && context.PromptKey.Length == 0) {
            context.PromptTable = "gameplay_ui";
            context.PromptKey = "CHOOSE_CARD_HEADER";
        }
        selection = integration.ChooseCards(manager, run, bot, context, method, args);
        __result = true;
        return false;
    }

    private static bool TryGetSelectionKind(string method, object[] args, out CardSelectKind kind, out PileType? pile, out CardSelectEntry entry)
    {
        string? prompt = args.OfType<CardSelectorPrefs>().FirstOrDefault().Prompt?.LocEntryKey;
        (kind, pile, entry) = method switch {
            nameof(CardSelectCmd.FromChooseACardScreen) => (CardSelectKind.ChooseACard, (PileType?)null, CardSelectEntry.ChooseACardScreen),
            nameof(CardSelectCmd.FromSimpleGrid) => (CardSelectKind.SimpleGrid, null, CardSelectEntry.SimpleGrid),
            nameof(CardSelectCmd.FromSimpleGridForRewards) => (CardSelectKind.SimpleGrid, null, CardSelectEntry.SimpleGridForRewards),
            nameof(CardSelectCmd.FromHandForDiscard) => (CardSelectKind.HandDiscard, PileType.Hand, CardSelectEntry.HandForDiscard),
            nameof(CardSelectCmd.FromHandForUpgrade) => (CardSelectKind.HandUpgrade, PileType.Hand, CardSelectEntry.HandForUpgrade),
            nameof(CardSelectCmd.FromHand) => (prompt == "TO_DISCARD" ? CardSelectKind.HandDiscard : CardSelectKind.Hand, PileType.Hand, CardSelectEntry.Hand),
            nameof(CardSelectCmd.FromCombatPile) => (CardSelectKind.CombatPile, args.OfType<CardPile>().FirstOrDefault()?.Type, CardSelectEntry.CombatPile),
            nameof(CardSelectCmd.FromDeckForUpgrade) => (CardSelectKind.DeckUpgrade, PileType.Deck, CardSelectEntry.DeckForUpgrade),
            nameof(CardSelectCmd.FromDeckForRemoval) => (CardSelectKind.DeckRemoval, PileType.Deck, CardSelectEntry.DeckForRemoval),
            nameof(CardSelectCmd.FromDeckForTransformation) => (CardSelectKind.DeckTransform, PileType.Deck, CardSelectEntry.DeckForTransformation),
            nameof(CardSelectCmd.FromDeckForEnchantment) => (CardSelectKind.DeckEnchant, PileType.Deck, CardSelectEntry.DeckForEnchantment),
            nameof(CardSelectCmd.FromDeckGeneric) => (prompt == "TO_REMOVE" ? CardSelectKind.DeckRemoval : CardSelectKind.DeckGeneric, PileType.Deck, CardSelectEntry.DeckGeneric),
            _ => (default(CardSelectKind), null, default(CardSelectEntry))
        };
        return entry != default;
    }

    private async Task<object?> ChooseCards(RunManager manager, RunState run, Player bot, CardSelectContext context, MethodBase method, object[] args)
    {
        var synchronizer = manager.PlayerChoiceSynchronizer;
        uint id = synchronizer.ReserveChoiceId(bot);
        List<int> picked;
        if (manager.NetService is NetHostGameService host) {
            picked = await ScoreCardSelection(run, bot, context) ?? ScoreCardsWithFallback(context, method, args);
            if (host.IsConnected && ReferenceEquals(run, manager.DebugOnlyGetState()))
                BroadcastBotChoice(host, bot, id, PlayerChoiceResult.FromIndexes(picked));
        } else {
            picked = (await WaitForBotChoice(synchronizer, bot, id)).AsIndexes();
        }
        if (picked.Count < context.MinSelect || picked.Count > context.MaxSelect || picked.Distinct().Count() != picked.Count ||
            picked.Any(i => (uint)i >= context.Options.Count)) throw new InvalidDataException("Invalid synchronized teammate card selection");
        var cards = picked.Select(i => context.Options[i]).ToArray();
        return ((MethodInfo)method).ReturnType == typeof(Task<CardModel>) ? cards.FirstOrDefault() : cards;
    }

    private async Task<List<int>?> ScoreCardSelection(RunState run, Player bot, CardSelectContext context)
    {
        if (!AdvisorSettings.EnableTeammateSpireNet) return null;
        ulong deadline = Time.GetTicksMsec() + 2500;
        while (context.Picked.Count < context.MaxSelect) {
            ulong now = Time.GetTicksMsec();
            if (now >= deadline) return null;
            var decision = new Decision(DecisionKind.CardSelect) { Selected = context.Picked.Count };
            for (int i = 0; i < context.Options.Count; i++)
                if (context.OptionPicked[i] == 0) decision.Choices.Add(Candidate(ActionKind.SelectCard, context.Options[i]) with { F0 = i });
            if (context.Picked.Count >= context.MinSelect) decision.Choices.Add(Candidate(ActionKind.ConfirmSelection));
            var choice = await ScoreNow(run, bot, decision, context, (int)(deadline - now));
            if (choice == null) return null;
            if (choice.Kind == ActionKind.ConfirmSelection) break;
            int index = (int)choice.F0;
            context.Picked.Add(context.Options[index]);
            context.PickedOrdinals.Add(index);
            context.OptionPicked[index]++;
        }
        GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {bot.NetId} card selection {context.Kind}: {string.Join(", ", context.Picked.Select(card => card.Id.Entry))}.");
        return context.PickedOrdinals.ToList();
    }

    private List<int> ScoreCardsWithFallback(CardSelectContext context, MethodBase method, object[] args)
    {
        try {
            object?[] call = [method, args, null];
            legacySelect.Invoke(null, call);
            IEnumerable<CardModel> cards = call[2] switch { CardModel card => [card], IEnumerable<CardModel> result => result, _ => [] };
            var resultIndexes = cards.Select(card => context.Options.ToList().FindIndex(option => ReferenceEquals(card, option)))
                .Where(i => i >= 0).Distinct().Take(context.MaxSelect).ToList();
            if (resultIndexes.Count >= context.MinSelect) return resultIndexes;
        } catch (Exception error) { GD.PushWarning($"[AlphaDefectAdvisor] Co-op Bots card fallback failed: {error.GetBaseException().Message}"); }
        return Enumerable.Range(0, context.MinSelect).ToList();
    }

    private static bool PreferCamp(RestSiteSynchronizer synchronizer, Player player, ref Task __result)
    {
        var manager = RunManager.Instance;
        if (runningLegacyCamp || bridge is not { } integration || !integration.isBot(player.NetId) ||
            manager.NetService is not (NetHostGameService or NetClientGameService) || manager.DebugOnlyGetState() is not { } run) return true;
        __result = integration.ChooseCamp(manager, synchronizer, run, player);
        return false;
    }

    private async Task ChooseCamp(RunManager manager, RestSiteSynchronizer synchronizer, RunState run, Player bot)
    {
        var choices = manager.PlayerChoiceSynchronizer;
        for (int attempt = 0; attempt < 4; attempt++) {
            var options = synchronizer.GetOptionsForPlayer(bot).ToArray();
            if (options.Length == 0) return;
            uint id = choices.ReserveChoiceId(bot);
            List<int> selected;
            if (manager.NetService is NetHostGameService host) {
                var decision = new Decision(DecisionKind.RestSite);
                foreach (var option in options.Where(option => option.IsEnabled))
                    if (option is not MendRestSiteOption || run.Players.Any(player => player != bot && player.Creature.IsAlive))
                        decision.Choices.Add(Candidate(ActionKind.RestOption, option));
                var context = new RestContext { Options = options, Successes = attempt };
                var pick = await ScoreNow(run, bot, decision, context);
                int optionIndex = pick?.A is RestSiteOption optionChosen ? Array.IndexOf(options, optionChosen) : -1;
                selected = optionIndex < 0 ? [] : [optionIndex];
                if (pick?.B is Player target) selected.Add(run.GetPlayerSlotIndex(target));
                if (host.IsConnected && ReferenceEquals(run, manager.DebugOnlyGetState()))
                    BroadcastBotChoice(host, bot, id, PlayerChoiceResult.FromIndexes(selected));
            } else {
                selected = (await WaitForBotChoice(choices, bot, id)).AsIndexes();
            }
            if (selected.Count == 0) { await RunLegacyCamp(synchronizer, bot); return; }
            if ((uint)selected[0] >= options.Length || !ReferenceEquals(options[selected[0]], synchronizer.GetOptionsForPlayer(bot).ElementAtOrDefault(selected[0])))
                throw new InvalidDataException("Teammate rest options changed before a synchronized decision");

            if (selected.Count == 2 && (uint)selected[1] < run.Players.Count)
                campMendTargets[bot.NetId] = run.Players[selected[1]].NetId;
            GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {bot.NetId} camp: {options[selected[0]].OptionId}.");
            try {
                if (await synchronizer.ChooseOption(bot, selected[0])) continue;
            } finally { campMendTargets.Remove(bot.NetId); }
            await RunLegacyCamp(synchronizer, bot);
            return;
        }
    }

    private Task RunLegacyCamp(RestSiteSynchronizer synchronizer, Player bot)
    {
        runningLegacyCamp = true;
        try { return legacyCamp(synchronizer, bot); }
        finally { runningLegacyCamp = false; }
    }
}
#endif
