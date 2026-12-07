#if !STS2_STABLE
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;
using Sts2Headless;
using Decision = Sts2Headless.Decision;
using DecisionKind = Sts2Headless.DecisionKind;

namespace AlphaDefectAdvisor;

internal sealed partial class CoopBotIntegration
{
    private enum ModelStatus { Waiting, Unavailable, Ready }
    private sealed record RoomScore(RunLocation Location, string Signature, Choice[] Choices, Task<Prediction> Task);
    private readonly Dictionary<(DecisionKind, ulong), RoomScore> roomScores = new();
    private readonly ConcurrentDictionary<MerchantInventory, (string Fingerprint, object? Answer)> shopAnswers = new();
    private Func<RunManager, RunState, string?> waitingForRoom = null!;
    private Func<MapPointType, int, bool> buildableMapPoint = null!;
    private FieldInfo nextBotAction = null!;
    private Func<RunState, IEnumerable<MerchantInventory>> shopInventories = null!;
    private Func<Player, bool> hasFreeShop = null!;
    private Func<RunState, bool> nativeShopBusy = null!;
    private Func<MerchantInventory, string> shopFingerprint = null!;
    private FieldInfo shopDone = null!;
    private FieldInfo shopPending = null!;
    private FieldInfo shopRoom = null!;
    private ConstructorInfo shopChoice = null!;
    private Func<CardModel, bool> protectFromRemoval = null!;

    private void InstallRunDecisions(Harmony harmony, Func<string, Type> typeFor)
    {
        var runtime = typeFor("BotRuntime");
        var shops = typeFor("BotShopDriver");
        var shopPlanner = typeFor("BotShopPlanner");
        waitingForRoom = AccessTools.Method(typeFor("RoomWork"), "Waiting").CreateDelegate<Func<RunManager, RunState, string?>>();
        buildableMapPoint = AccessTools.Method(typeFor("RoutePlanner"), "IsBuildable").CreateDelegate<Func<MapPointType, int, bool>>();
        nextBotAction = AccessTools.Field(runtime, "_nextActionAt");
        shopInventories = AccessTools.Method(shops, "Inventories").CreateDelegate<Func<RunState, IEnumerable<MerchantInventory>>>();
        hasFreeShop = AccessTools.Method(shops, "ParasolOwner").CreateDelegate<Func<Player, bool>>();
        nativeShopBusy = AccessTools.Method(shops, "NativeParasolPending").CreateDelegate<Func<RunState, bool>>();
        shopFingerprint = AccessTools.Method(shops, "Fingerprint").CreateDelegate<Func<MerchantInventory, string>>();
        shopDone = AccessTools.Field(shops, "done");
        shopPending = AccessTools.Field(shops, "pending");
        shopRoom = AccessTools.Field(shops, "room");
        shopChoice = AccessTools.Constructor(AccessTools.Inner(shopPlanner, "Choice"), [typeof(int), typeof(int), typeof(double), typeof(int)]);
        protectFromRemoval = AccessTools.Method(shopPlanner, "IsNeverRemoved").CreateDelegate<Func<CardModel, bool>>();
        PatchPrefix(runtime, "TryVoteOnMap", nameof(PreferMapVote));
        PatchPrefix(runtime, "TryPickTreasureRelic", nameof(PreferTreasureVote));
        PatchPrefix(shops, "Tick", nameof(PrepareShopDecision));
        PatchPrefix(shopPlanner, "Choose", nameof(UseShopDecision));

        if (HasTeamProtocol) {
            var events = typeFor("BotEventDriver");
            PatchPrefix(events, "TickEvents", nameof(PreferSharedEventVote));
            PatchPrefix(events, "TryPlan", nameof(PreferEventOption));
            PatchPrefix(events, "ChooseNonSharedOption", nameof(SyncBotEventOption));
            InstallSelections(harmony, typeFor);
        }

        void PatchPrefix(Type type, string method, string callback) =>
            harmony.Patch(AccessTools.Method(type, method), prefix: new HarmonyMethod(typeof(CoopBotIntegration), callback));
    }

    private static Choice Candidate(ActionKind kind, object? model = null) => new("", static () => Task.CompletedTask) { Kind = kind, A = model };

    private static Choice? BestChoice(IReadOnlyList<Choice> choices, Prediction prediction)
    {
        var scores = prediction.Scores;
        return scores.Length == choices.Count && scores.Length > 0 && scores.All(double.IsFinite)
            ? choices[Array.IndexOf(scores, scores.Max())] : null;
    }

    private Task<Prediction> StartInference(SeatWorker worker, byte[] frame, int milliseconds) =>
        Task.Run(() => worker.Worker.Infer(worker.Model.Character, frame, worker.Options)).WaitAsync(TimeSpan.FromMilliseconds(milliseconds));

    private async Task<Choice?> ScoreNow(RunState run, Player bot, Decision decision, object? context = null, int milliseconds = 1500)
    {
        if (!AdvisorSettings.EnableTeammateSpireNet || decision.Choices.Count == 0) return null;
        if (decision.Choices.Count == 1) return decision.Choices[0];
        try {
            if (ReadyWorker(bot.Character.Id.Entry) is not { } worker) return null;
            var location = run.RunLocation;
            byte[] frame = SpireNetObservation.Build(view, decision, run, bot, context);
            var prediction = await StartInference(worker, frame, milliseconds);
            return AdvisorSettings.EnableTeammateSpireNet && ReferenceEquals(run, RunManager.Instance.DebugOnlyGetState()) && run.RunLocation.Equals(location)
                ? BestChoice(decision.Choices, prediction) : null;
        } catch (TimeoutException) { return null; }
        catch (Exception error) {
            GD.PushWarning($"[AlphaDefectAdvisor] SpireNet {decision.Kind} deferred: {error.GetBaseException().Message}");
            return null;
        }
    }

    private ModelStatus PollRoom(RunState run, Player bot, Decision decision, out Choice? choice, object? context = null, string state = "")
    {
        choice = null;
        if (!AdvisorSettings.EnableTeammateSpireNet || decision.Choices.Count < 2) return ModelStatus.Unavailable;
        var key = (decision.Kind, bot.NetId);
        string signature = $"{state}|{bot.Gold}:{bot.Creature.CurrentHp}:{bot.Deck.Cards.Count}|" + string.Join(',', decision.Choices.Select(option =>
            $"{option.Kind}:{RuntimeHelpers.GetHashCode(option.A!)}:{RuntimeHelpers.GetHashCode(option.B!)}:{option.F0}"));
        if (roomScores.TryGetValue(key, out var previous) && previous.Location.Equals(run.RunLocation) && previous.Signature == signature) {
            if (!previous.Task.IsCompleted) return ModelStatus.Waiting;
            if (previous.Task.IsCompletedSuccessfully) choice = BestChoice(previous.Choices, previous.Task.Result);
            else _ = previous.Task.Exception;
            return choice == null ? ModelStatus.Unavailable : ModelStatus.Ready;
        }
        try {
            if (ReadyWorker(bot.Character.Id.Entry) is not { } worker) return ModelStatus.Unavailable;
            byte[] frame = SpireNetObservation.Build(view, decision, run, bot, context);
            roomScores[key] = new(run.RunLocation, signature, decision.Choices.ToArray(), StartInference(worker, frame, 1200));
            return ModelStatus.Waiting;
        } catch (Exception error) {
            GD.PushWarning($"[AlphaDefectAdvisor] SpireNet {decision.Kind} deferred: {error.GetBaseException().Message}");
            return ModelStatus.Unavailable;
        }
    }

    private static Decision EventDecision(Player player, EventModel model)
    {
        var decision = new Decision(DecisionKind.Event);
        foreach (var option in model.CurrentOptions.Where(option => !option.IsLocked && !option.WasChosen && !option.IsProceed &&
            option.WillKillPlayer?.Invoke(player) != true)) decision.Choices.Add(Candidate(ActionKind.EventOption, option));
        return decision;
    }

    private static bool PreferEventOption(Player player, EventModel model, ref int index, ref string explanation, ref bool __result)
    {
        if (bridge is not { } integration || !integration.isBot(player.NetId) || model.IsShared || model.CurrentOptions.Count > 16) return true;
        var manager = RunManager.Instance;
        if (manager.NetService.Type == NetGameType.Client) { __result = false; return false; }
        if (manager.NetService.Type != NetGameType.Host || manager.DebugOnlyGetState() is not { } run) return true;

        var options = model.CurrentOptions;
        var decision = EventDecision(player, model);
        var status = integration.PollRoom(run, player, decision, out var choice);
        if (status == ModelStatus.Waiting) { __result = false; return false; }
        if (choice?.A is not EventOption selected) return true;
        index = options.ToList().FindIndex(option => ReferenceEquals(option, selected));
        if (index < 0) return true;
        explanation = "SpireNet";
        __result = true;
        GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {player.NetId} event: {model.Id.Entry} / {selected.TextKey}.");
        return false;
    }

    private static bool PreferSharedEventVote(EventSynchronizer synchronizer, RunState state)
    {
        if (bridge is not { } integration || synchronizer.Events.Count == 0 || !synchronizer.IsShared) return true;
        if (RunManager.Instance.NetService is not NetHostGameService host) return true;
        if (!AdvisorSettings.EnableTeammateSpireNet ||
            state.Players.Any(player => !integration.isBot(player.NetId) && !synchronizer.GetPlayerVote(player).HasValue)) return true;
        var bot = state.Players.FirstOrDefault(player => integration.isBot(player.NetId) && !synchronizer.GetPlayerVote(player).HasValue);
        if (bot == null) return true;
        var model = synchronizer.GetEventForPlayer(bot);
        if (model.IsFinished || model.CurrentOptions.Count > 16 || model.CurrentOptions.Any(option => option.WasChosen)) return true;
        uint page = synchronizer._pageIndex;
        var decision = EventDecision(bot, model);
        var status = integration.PollRoom(state, bot, decision, out var choice, state: page.ToString());
        if (status == ModelStatus.Waiting) return false;
        if (choice?.A is not EventOption selected) return true;
        int index = model.CurrentOptions.ToList().FindIndex(option => ReferenceEquals(option, selected));
        if (index < 0) return true;
        BroadcastAsBot(host, bot, new VotedForSharedEventOptionMessage {
            optionIndex = (uint)index, pageIndex = page, location = RunManager.Instance.RunLocationTargetedBuffer.CurrentLocation
        });
        synchronizer.PlayerVotedForSharedOptionIndex(bot, (uint)index, page);
        GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {bot.NetId} shared event vote: {model.Id.Entry} / {selected.TextKey}.");
        return false;
    }

    private static void SyncBotEventOption(EventSynchronizer synchronizer, Player player, int index)
    {
        var manager = RunManager.Instance;
        if (bridge?.isBot(player.NetId) != true || manager.NetService is not NetHostGameService host || index is < 0 or > 15 ||
            synchronizer.GetEventForPlayer(player).CurrentOptions.Count > 16) return;
        BroadcastAsBot(host, player, new OptionIndexChosenMessage { type = OptionIndexType.Event, optionIndex = (uint)index,
            location = manager.RunLocationTargetedBuffer.CurrentLocation });
    }

    private static bool PreferMapVote(RunManager manager, RunState state, ref bool __result)
    {
        if (bridge is not { } integration || !AdvisorSettings.EnableTeammateSpireNet || manager.NetService.Type != NetGameType.Host ||
            integration.waitingForRoom(manager, state) != null ||
            NMapScreen.Instance is not { IsOpen: true, IsTravelEnabled: true, IsTraveling: false } map) return true;
        var sync = manager.MapSelectionSynchronizer;
        int generation = sync.MapGenerationCount;
        if (state.Players.Any(player => !integration.isBot(player.NetId) && sync.GetVote(player)?.mapGenerationCount != generation)) return true;
        var bot = state.Players.FirstOrDefault(player => integration.isBot(player.NetId) && sync.GetVote(player) == null);
        if (bot == null) return true;
        var decision = Screens.Map(map);
        decision.Choices.RemoveAll(option => option.A is MapPoint point && !integration.buildableMapPoint(point.PointType, state.CurrentActIndex));
        var status = integration.PollRoom(state, bot, decision, out var choice, state: generation.ToString());
        if (status == ModelStatus.Waiting) { __result = true; return false; }
        if (choice?.A is not MapPoint selected || !decision.Choices.Any(option => ReferenceEquals(option.A, selected))) return true;
        var vote = new MapVote { mapGenerationCount = generation, coord = selected.coord };
        integration.EnqueueRoomAction(manager, new VoteForMapCoordAction(bot, state.MapLocation, vote));
        GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {bot.NetId} map vote: {selected.PointType} {selected.coord}.");
        __result = true;
        return false;
    }

    private static bool PreferTreasureVote(RunManager manager, RunState state, ref bool __result)
    {
        if (bridge is not { } integration || !AdvisorSettings.EnableTeammateSpireNet || manager.NetService.Type != NetGameType.Host ||
            state.CurrentRoom is not TreasureRoom room || manager.TreasureRoomRelicSynchronizer.CurrentRelics is not { } relics) return true;
        var sync = manager.TreasureRoomRelicSynchronizer;
        if (state.Players.Any(player => !integration.isBot(player.NetId) && !sync.GetPlayerVote(player).voteReceived)) return true;
        var bot = state.Players.FirstOrDefault(player => integration.isBot(player.NetId) && !sync.GetPlayerVote(player).voteReceived);
        if (bot == null) return true;
        var votes = state.Players.Select(player => sync.GetPlayerVote(player)).ToArray();
        var context = new TreasureContext { Room = room, Relics = relics };
        context.SeatVotes.AddRange(votes.Select(vote => vote.index ?? -1));
        var decision = new Decision(DecisionKind.Treasure);
        for (int i = 0; i < relics.Count; i++)
            if (!votes.Any(vote => vote.voteReceived && vote.index == i)) decision.Choices.Add(Candidate(ActionKind.PickRelic, relics[i]));
        decision.Choices.Add(Candidate(ActionKind.SkipRelic));
        var status = integration.PollRoom(state, bot, decision, out var choice, context, sync._currentRound.ToString());
        if (status == ModelStatus.Waiting) { __result = true; return false; }
        if (choice == null) return true;
        int? index = choice.Kind == ActionKind.SkipRelic ? null : relics.ToList().FindIndex(relic => ReferenceEquals(relic, choice.A));
        if (index < 0) return true;
        integration.EnqueueRoomAction(manager, new PickRelicAction(bot, index, sync._currentRound));
        GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {bot.NetId} treasure: {(choice.A as RelicModel)?.Id.Entry ?? "skip"}.");
        __result = true;
        return false;
    }

    private void EnqueueRoomAction(RunManager manager, GameAction action)
    {
        manager.ActionQueueSynchronizer.EnqueueAction(action, action.OwnerId);
        nextBotAction.SetValue(null, DateTime.UtcNow.AddMilliseconds(220));
    }

    private static bool PrepareShopDecision(RunManager instance, RunState state, ref bool __result)
    {
        if (bridge is not { } integration || !AdvisorSettings.EnableTeammateSpireNet || instance.NetService.Type != NetGameType.Host ||
            state.CurrentRoom is not MerchantRoom || integration.shopPending.GetValue(null) != null || integration.nativeShopBusy(state) ||
            instance.ActionExecutor.CurrentlyRunningAction != null || !instance.ActionQueueSet.IsEmpty) return true;

        var done = ReferenceEquals(integration.shopRoom.GetValue(null), state.CurrentRoom)
            ? (HashSet<ulong>)integration.shopDone.GetValue(null)! : null;
        bool waiting = false;
        foreach (var inventory in integration.shopInventories(state).Where(inventory => integration.isBot(inventory.Player.NetId) &&
            inventory.Player.Creature.IsAlive && done?.Contains(inventory.Player.NetId) != true && !integration.hasFreeShop(inventory.Player))) {
            var status = integration.ScoreShopOffer(instance, state, inventory);
            if (status == ModelStatus.Ready) { __result = true; return false; }
            waiting |= status == ModelStatus.Waiting;
        }
        if (waiting) { __result = true; return false; }
        return true;
    }

    // Ready means a discard was submitted. A purchase/leave answer stays with
    // the original shop driver so it can open and acknowledge the transaction.
    private ModelStatus ScoreShopOffer(RunManager manager, RunState run, MerchantInventory inventory)
    {
        var player = inventory.Player;
        string fingerprint = shopFingerprint(inventory);
        var decision = Screens.Shop(player, inventory);
        var context = new ShopContext { Inventory = inventory };
        var status = PollRoom(run, player, decision, out var choice, context, fingerprint);
        if (status != ModelStatus.Ready) return status;
        if (choice?.Kind == ActionKind.DiscardPotion && choice.A is PotionModel potionToDiscard &&
            ReferenceEquals(potionToDiscard.Owner, player) && player.CanUseOrRemovePotions && !manager.IsPotionUseLocked &&
            player.GetPotionSlotIndex(potionToDiscard) is >= 0 and var slot) {
            EnqueueRoomAction(manager, new DiscardPotionGameAction(player, (uint)slot, false));
            GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {player.NetId} shop discard: {potionToDiscard.Id.Entry}.");
            return ModelStatus.Ready;
        }
        if (choice?.Kind == ActionKind.Leave) shopAnswers[inventory] = (fingerprint, null);
        else if (choice?.Kind == ActionKind.Buy) {
            var entries = inventory.AllEntries;
            int index = entries.FindIndex(entry => ReferenceEquals(choice.A, entry switch {
                MerchantCardEntry card => card.CreationResult?.Card, MerchantRelicEntry relic => relic.Model,
                MerchantPotionEntry potion => potion.Model, _ => entry
            }));
            if (index < 0 || !entries[index].IsStocked || !entries[index].EnoughGold) return ModelStatus.Unavailable;
            int removal = -1;
            if (entries[index] is MerchantCardRemovalEntry) {
                var cards = player.Deck.Cards.Where(card => card.IsRemovable && !protectFromRemoval(card)).ToArray();
                var removalDecision = new Decision(DecisionKind.CardSelect);
                foreach (var card in cards) removalDecision.Choices.Add(Candidate(ActionKind.SelectCard, card));
                var selection = new CardSelectContext { Kind = CardSelectKind.DeckRemoval, Pile = PileType.Deck, Player = player,
                    MinSelect = 1, MaxSelect = 1, RawMin = 1, RawMax = 1, Options = cards, OptionPicked = new int[cards.Length],
                    InstanceCount = cards.Length, Entry = CardSelectEntry.DeckForRemoval, PromptTable = "card_selection", PromptKey = "TO_REMOVE" };
                var removalStatus = PollRoom(run, player, removalDecision, out var target, selection, fingerprint);
                if (removalStatus == ModelStatus.Waiting) return removalStatus;
                var cardChoice = target?.A ?? (cards.Length == 1 ? cards[0] : null);
                removal = player.Deck.Cards.ToList().FindIndex(card => ReferenceEquals(cardChoice, card));
                if (removal < 0) return ModelStatus.Unavailable;
            }
            shopAnswers[inventory] = (fingerprint, shopChoice.Invoke([index, removal, 0.0, entries[index].Cost]));
        }
        return ModelStatus.Unavailable;
    }

    private static bool UseShopDecision(MerchantInventory inventory, ref object? __result)
    {
        if (bridge is not { } integration || !AdvisorSettings.EnableTeammateSpireNet ||
            !integration.shopAnswers.TryGetValue(inventory, out var answer) || answer.Fingerprint != integration.shopFingerprint(inventory)) return true;
        __result = answer.Answer;
        GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {inventory.Player.NetId} shop: {(__result == null ? "leave" : "buy")}.");
        return false;
    }
}
#endif
