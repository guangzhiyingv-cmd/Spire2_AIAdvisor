using MegaCrit.Sts2.Core.CardSelection;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;
using SpireHost.Obs.Encoding;
using SpireHost.Obs.Schema;
using SpireHost.Obs.Vocab;
using S = Sts2Headless;
using K = Sts2Headless.ActionKind;
using D = SpireHost.Driver.DecisionKind;

namespace AlphaDefectAdvisor;

internal static class SpireNetObservation
{
    static int FlagsFor(string role) => 134216475;
    const int CatalogHash = unchecked((int)0x94be17d6);
    const int VocabHash = unchecked((int)0x82d83fd5);
    static readonly Dictionary<int, ObsEncoder> Encoders = new();
    static readonly ConditionalWeakTable<RunState, RunContext> Episodes = new();

    static ObsEncoder CreateEncoder(int flags)
    {
        var json = CanonicalJson.ParseFile(Path.Combine(RuntimeFiles.Mod, "spirenet", "vocab.json"));
        var vocab = VocabSet.FromJson(json);
        if (vocab.Hash != VocabHash) throw new InvalidDataException("SpireNet v2.2 vocabulary mismatch");
        return new ObsEncoder(vocab, new Templates()) {
            Options = EncoderOptions.FromResetFlags(flags, 0, -1), CatalogHash = CatalogHash
        };
    }

    // Called on the game thread. Put each original display choice into the action
    // payload so canonical sorting and merging cannot change which label it receives.
    public static byte[] Build(S.RunSession view, S.Decision decision)
    {
        var run = S.RunSession.State;
        var player = S.RunSession.TryAdvicePlayer(run) ?? throw new InvalidOperationException("Local player unavailable");
        return Build(view, decision, run, player);
    }

    internal static byte[] Build(S.RunSession view, S.Decision decision, RunState run, Player player,
        object? context = null)
    {
        var episode = Episodes.GetValue(run, static state => new RunContext(state));
        int seat = episode.SelectView(run.GetPlayerSlotIndex(player));
        int flags = FlagsFor(player.Character.Id.Entry);
        if (!Encoders.TryGetValue(flags, out var encoder)) Encoders[flags] = encoder = CreateEncoder(flags);
        encoder.Options.ViewMode = run.Players.Count > 1 ? 1 : 0;
        encoder.Options.ViewSeat = encoder.Options.ViewMode == 1 ? seat : -1;
        episode.Counters.Refresh(run);
        var screen = ActiveScreenContext.Instance.GetCurrentScreen();
        if (decision.Kind == S.DecisionKind.CardSelect && context == null) {
            var snapshot = Screens.SelectionOf(decision);
            if (snapshot == null || !ReferenceEquals(snapshot.Screen,screen) || view.Selecting == null ||
                !snapshot.Options.SequenceEqual(view.Selecting.Options,ReferenceEqualityComparer.Instance) ||
                !snapshot.Selected.SequenceEqual(view.SelectedIndices))
                throw new SelectionChanged("Selection changed before encoding");
        }
        var ordinals = new Dictionary<CardModel, int>(ReferenceEqualityComparer.Instance);
        var native = CreateDecision(episode, view, decision, screen, ordinals, player, context);
        native.ActingSeat = seat;
        native.Episode = episode;
        var seenSelections = new HashSet<int>();
        foreach (var offer in decision.Choices) {
            var action = MapAction(offer, native, player, ordinals);
            action.Seat = seat;
            // MEND encodes its target in Aux (model seat), not a combat creature.
            // The UI label must still use the original game seat in larger parties.
            if (offer.Kind == K.RestOption && offer.A is RestSiteOption { OptionId: "MEND" }) {
                foreach (int i in episode.MendTargets(seat)) {
                    var ally = episode.ModelPlayers[i];
                    var targeted = new LegalAction(action.Verb, seat, action.Source, aux: i);
                    targeted.Payload = offer with { B = ally,
                        Label = $"{offer.Label} → P{episode.GameSeat(i)+1} {ally.Character.Title.GetFormattedText()}" };
                    native.Add(targeted);
                }
                continue;
            }
            if (action.Verb == Verb.SelectCard && !seenSelections.Add(action.Source.Index)) continue;
            action.Payload = offer;
            native.Add(action);
        }
        native.Seal(allowAbandon: false);
        if (native.Actions.Count == 0) throw new InvalidDataException("No visible SpireNet actions");
        long unmappedBefore = encoder.Stats.UnmappedActionRefs;
        encoder.EncodeDecision(native, 0, 0, 0);
        if (encoder.Writer.Overflowed || encoder.Stats.UnmappedActionRefs != unmappedBefore ||
            encoder.Writer.Header[Hd.NActions] != native.Actions.Count)
            throw new InvalidDataException("Game choices exceed the SpireNet observation schema");
        // Host timing is diagnostic and changes on two readings of the same state.
        encoder.Writer.PatchHeader(Hd.HostUs, 0);
        decision.Choices.Clear();
        foreach (var action in native.Actions) decision.Choices.Add((S.Choice)action.Payload!);
        return encoder.Payload.ToArray();
    }

    static Decision CreateDecision(RunContext episode, S.RunSession view, S.Decision decision, IScreenContext? screen,
        Dictionary<CardModel, int> ordinals, Player player, object? context)
    {
        var run = episode.Run;
        switch (decision.Kind) {
            case S.DecisionKind.Combat:
                return new(D.Combat, null, context: decision.CombatContext);
            case S.DecisionKind.Map:
                var map = new MapContext { Map = run.Map };
                map.Travelable.AddRange(decision.Choices.Where(c => c.Kind == K.MapMove).Select(c => (MapPoint)c.A!));
                return new(D.Map, null, context: map);
            case S.DecisionKind.CardSelect:
                var selection = context is CardSelectContext nativeSelection ? nativeSelection : Selection(episode, view, screen!, ordinals, player);
                if (context is CardSelectContext)
                    for (int i = 0; i < selection.Options.Count; i++) ordinals.Add(selection.Options[i], i);
                return new(D.CardSelect, null, subKind: (int)selection.Kind, context: selection);
            case S.DecisionKind.Event:
                var ev = RunManager.Instance.EventSynchronizer.GetEventForPlayer(player);
                var page = new EventContext();
                page.BeginPage(ev);
                if (ev.IsFinished) page.AddSynthesizedProceed();
                else for (int i = 0; i < ev.CurrentOptions.Count; i++) {
                    var option = ev.CurrentOptions[i];
                    var row = page.AddOption(option, i, option.WillKillPlayer?.Invoke(player) ?? false);
                    row.Legal = decision.Choices.Any(c => ReferenceEquals(c.A, option));
                }
                return new(D.Event, null, context: page);
            case S.DecisionKind.CardReward:
                if (context is CardRewardContext reward) return new(D.CardReward, null, context: reward);
                var cards = (NCardRewardSelectionScreen)screen!;
                return new(D.CardReward, null, context: new CardRewardContext {
                    Reward = (S.RewardsFlow.ActiveChoice as CardReward)!,
                    Options = cards._options, Alternatives = cards._extraOptions
                });
            case S.DecisionKind.Rewards:
                return new(D.Reward, null, context: new RewardContext { Set = S.RewardsFlow.Pending!.Set });
            case S.DecisionKind.Shop:
                if (context is ShopContext shop) return new(D.Shop, null, context: shop);
                return new(D.Shop, null, context: new ShopContext {
                    Inventory = ((NMerchantInventory)screen!).Inventory!, FakeMerchant = run.CurrentRoom is EventRoom
                });
            case S.DecisionKind.RestSite:
                if (context is RestContext rest) return new(D.Rest, null, context: rest);
                return new(D.Rest, null, context: new RestContext {
                    Options = RunManager.Instance.RestSiteSynchronizer.GetLocalOptions(),
                    Successes = decision.Choices.Any(c => c.Kind == K.Leave) ? 1 : 0
                });
            case S.DecisionKind.Treasure:
                var phase = decision.Choices.Any(c => c.Kind == K.OpenChest) ? TreasurePhase.Chest : TreasurePhase.Relic;
                if (context is TreasureContext treasure) return new(D.Treasure, null, subKind: (int)phase, context: treasure);
                return new(D.Treasure, null, subKind: (int)phase, context: new TreasureContext {
                    Room = (TreasureRoom)run.CurrentRoom!,
                    Relics = decision.Choices.Where(c => c.Kind == K.PickRelic).Select(c => (RelicModel)c.A!).ToArray()
                });
            case S.DecisionKind.Bundle:
                var bundles = (NChooseABundleSelectionScreen)screen!;
                return new(D.Bundle, null, context: new BundleContext {
                    Player = player, Bundles = bundles._bundles, CanSkip = bundles._canSkip
                });
            case S.DecisionKind.Minigame:
                var crystal = new CrystalContext { Minigame = decision.Sphere! };
                crystal.FillPublicView();
                return new(D.Crystal, null, context: crystal);
            default:
                throw new NotSupportedException("SpireNet screen: " + decision.Kind);
        }
    }

    // Identify this particular choice, even if the player owns Claws during a later
    // random transform. Never invoke the screen delegate to discover what it does.
    static Func<CardModel, CardModel?>? SafeTransformPreview(NDeckTransformSelectScreen screen, Player player)
    {
        var callback = screen._cardToTransformation;
        if (callback?.Target is not Claws claws || callback.Method.DeclaringType != typeof(Claws) ||
            callback.GetInvocationList().Length != 1 || !ReferenceEquals(claws.Owner, player))
            return null;

        return card => {
            // The native preview upgrades a detached Maul and clones compatible
            // enchantments. Skip external implementations with unknown side effects.
            var game = typeof(Claws).Assembly;
            if (card.GetType().Assembly != game ||
                (card.Enchantment is { } enchantment && enchantment.GetType().Assembly != game))
                return null;
            try {
                return CreateClawsPreview(claws, card);
            } catch (Exception error) {
                if (!warnedTransformPreview) {
                    warnedTransformPreview = true;
                    Godot.GD.PushWarning($"Skipping optional Claws preview for {card.Id}: {error.Message}");
                }
                return null;
            }
        };
    }

    static bool warnedTransformPreview;

    // Keep the private game API behind the optional preview's exception boundary.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static CardModel CreateClawsPreview(Claws claws, CardModel card) =>
        claws.CreateMaulFromOriginal(card, forPreview: true);

    static CardSelectContext Selection(RunContext episode, S.RunSession view, object screen,
        Dictionary<CardModel, int> ordinals, Player player)
    {
        var pick = view.Selecting ?? throw new InvalidDataException("Missing card selector");
        var info = pick.Info;
        var prefs = Screens.Field<CardSelectorPrefs>(screen, "_prefs");
        var kind = (info?.Method, screen) switch {
            (_, NSimpleCardSelectScreen) => CardSelectKind.SimpleGrid,
            ("FromHandForUpgrade", _) => CardSelectKind.HandUpgrade,
            ("FromHand", _) when info?.PromptKey == "TO_DISCARD" => CardSelectKind.HandDiscard,
            ("FromHand", _) => CardSelectKind.Hand,
            ("FromDeckForUpgrade", _) => CardSelectKind.DeckUpgrade,
            ("FromDeckForTransform", _) => CardSelectKind.DeckTransform,
            ("FromDeckForEnchantment", _) => CardSelectKind.DeckEnchant,
            ("FromCombatPile", _) => CardSelectKind.CombatPile,
            ("FromChooseACardScreen", _) => CardSelectKind.ChooseACard,
            _ when info?.PromptKey == "TO_REMOVE" => CardSelectKind.DeckRemoval,
            _ => CardSelectKind.DeckGeneric
        };
        PileType? pile = kind switch {
            CardSelectKind.CombatPile => ((NCombatPileCardSelectScreen)screen)._pile.Type,
            CardSelectKind.DeckUpgrade or CardSelectKind.DeckTransform or CardSelectKind.DeckEnchant
                or CardSelectKind.DeckRemoval or CardSelectKind.DeckGeneric => PileType.Deck,
            CardSelectKind.HandUpgrade or CardSelectKind.Hand or CardSelectKind.HandDiscard => PileType.Hand,
            _ => null
        };
        var selection = new CardSelectContext {
            Kind = kind, Player = player, Options = pick.Options, Pile = pile,
            MinSelect = pick.Min, MaxSelect = pick.Max, Cancelable = pick.Cancelable, CanSkip = pick.Min == 0 && !pick.Cancelable,
            RequireManualConfirmation = prefs.RequireManualConfirmation, Prefs = prefs,
            SourceModel = info?.Source, Enchantment = info?.Enchantment,
            PromptTable = info?.PromptTable ?? "", PromptKey = info?.PromptKey ?? "",
            InCombat = CombatManager.Instance.IsInProgress,
            EnchantmentAmount = screen is NDeckEnchantSelectScreen es ? es._enchantmentAmount : 0,
            DetachedTransformPreview = screen is NDeckTransformSelectScreen transform
                ? SafeTransformPreview(transform, player) : null
        };
        if (selection.PromptKey.Length == 0 && kind is CardSelectKind.ChooseACard or CardSelectKind.HandUpgrade) {
            selection.PromptTable = "gameplay_ui";
            selection.PromptKey = kind == CardSelectKind.ChooseACard ? "CHOOSE_CARD_HEADER" : "CHOOSE_CARD_UPGRADE_HEADER";
        }
        var encoder = Encoders[FlagsFor(player.Character.Id.Entry)];
        bool merge = pile is PileType.Deck or PileType.Draw or PileType.Discard or PileType.Exhaust;
        if (merge && pick.Options.Count != 0) {
            var classes = new List<CardModel>();
            var counts = new List<int>();
            encoder.CanonicalClasses(episode, pick.Options, pile!.Value, Math.Max(0, encoder.Options.ViewSeat), prefs.UnpoweredPreviews, classes, counts);
            selection.Options = classes;
            selection.OptionCounts = counts;
        }
        selection.OptionPicked = new int[selection.Options.Count];
        for (int i = 0; i < pick.Options.Count; i++) {
            int row = merge ? encoder.SelectionOrdinal(i) : i;
            if ((uint)row >= selection.Options.Count || !ordinals.TryAdd(pick.Options[i],row))
                throw new SelectionChanged($"Invalid or repeated selection row {row} for {pick.Options[i]}");
        }
        foreach (int i in view.SelectedIndices) {
            if ((uint)i >= pick.Options.Count || !ordinals.TryGetValue(pick.Options[i],out int row))
                throw new SelectionChanged($"Selected index {i} missing from {pick.Options.Count} cards");
            var card = pick.Options[i];
            selection.Picked.Add(card);
            selection.OptionPicked[row]++;
        }
        return selection;
    }

    static int Index<T>(IReadOnlyList<T> items, object? value) where T : class?
    {
        for (int i = 0; i < items.Count; i++)
            if (ReferenceEquals(items[i], value)) return i;
        throw new InvalidDataException("Visible choice missing from its game collection: " + value?.GetType().Name);
    }

    static LegalAction MapAction(S.Choice c, Decision d, Player me, Dictionary<CardModel, int> ordinals)
    {
        var target = c.B is Creature t
            ? GameRef.OfCreature(t, Index(me.Creature.CombatState!.Creatures, t)) : GameRef.None;
        switch (c.Kind) {
            case K.PlayCard:
                return new(Verb.PlayCard, 0, GameRef.OfCard((CardModel)c.A!, Index(me.PlayerCombatState!.Hand.Cards, c.A)), target);
            case K.EndTurn:
                return new(Verb.EndTurn, 0);
            case K.UsePotion:
            case K.DiscardPotion:
                return new(c.Kind == K.UsePotion ? Verb.UsePotion : Verb.DiscardPotion, 0,
                    GameRef.OfPotionSlot(me, Index(me.PotionSlots, c.A)), target);
            case K.MapMove:
                return new(Verb.Travel, 0, GameRef.OfMapPoint((MapPoint)c.A!));
            case K.SelectCard:
                if (c.A is not CardModel card || !ordinals.TryGetValue(card,out int ordinal))
                    throw new SelectionChanged($"Choice missing from current card list: {c.A}");
                return new(Verb.SelectCard, 0, GameRef.OfCard(((CardSelectContext)d.Context!).Options[ordinal], ordinal));
            case K.ConfirmSelection:
                return new(((CardSelectContext)d.Context!).Picked.Count > 0 ? Verb.ConfirmSelection : Verb.Skip, 0);
            case K.EventOption:
                var ev = (EventContext)d.Context!;
                if (ev.Finished) return new(Verb.Proceed, 0);
                return new(Verb.ChooseOption, 0, GameRef.OfEventOption((EventOption)c.A!, Index(ev.Event.CurrentOptions, c.A)));
            case K.RestOption:
                return new(Verb.ChooseOption, 0, GameRef.OfRestOption((RestSiteOption)c.A!, Index(((RestContext)d.Context!).Options, c.A)));
            case K.PickCardReward:
                var cardReward = (CardRewardContext)d.Context!;
                int cardIndex = cardReward.Options.ToList().FindIndex(x => ReferenceEquals(x.Card, c.A));
                if (cardIndex < 0) throw new InvalidDataException("Card offer changed");
                return new(Verb.PickOfferCard, 0, GameRef.OfCard((CardModel)c.A!, cardIndex));
            case K.CardRewardAlt:
                var alts = ((CardRewardContext)d.Context!).Alternatives;
                var alt = alts.First(a => S.Vocab.Alt(a.OptionId) == c.Key);
                return new(Verb.ChooseOption, 0, GameRef.OfCardRewardAlt(alt, Index(alts, alt)));
            case K.TakeReward:
                return new(Verb.ChooseOption, 0, GameRef.OfReward((Reward)c.A!, Index(((RewardContext)d.Context!).Set.Rewards, c.A)));
            case K.Buy:
                var entries = ((ShopContext)d.Context!).Inventory.AllEntries;
                int shopIndex = entries.FindIndex(e => ReferenceEquals(e switch {
                    MerchantCardEntry ce => (object?)ce.CreationResult?.Card, MerchantRelicEntry re => re.Model,
                    MerchantPotionEntry pe => pe.Model, _ => e
                }, c.A));
                if (shopIndex < 0) throw new InvalidDataException("Shop offer changed");
                return new(Verb.ChooseOption, 0, GameRef.OfShopEntry(entries[shopIndex], shopIndex));
            case K.PickRelic:
                return new(Verb.ChooseOption, 0, GameRef.OfTreasureRelic((RelicModel)c.A!, Index(((TreasureContext)d.Context!).Relics, c.A)));
            case K.SkipRelic:
                return new(((TreasureContext)d.Context!).Relics.Count > 0 ? Verb.Skip : Verb.Proceed, 0);
            case K.OpenChest:
                return new(Verb.OpenChest, 0);
            case K.PickBundle:
                int bundle = (int)c.F0;
                return new(Verb.ChooseOption, 0, GameRef.OfBundle(((BundleContext)d.Context!).Bundles[bundle], bundle));
            case K.MinigameCell:
                var crystal = (CrystalContext)d.Context!;
                int x = (int)c.F0, y = (int)c.F1;
                var tool = c.F2 == 0 ? CrystalSphereMinigame.CrystalSphereToolType.Small : CrystalSphereMinigame.CrystalSphereToolType.Big;
                return new(Verb.CrystalClick, 0, GameRef.OfCrystalCell(crystal.Minigame.cells[x, y], y * crystal.Width + x), aux: (int)tool);
            case K.Leave:
                return new(d.Kind switch { D.CardSelect => Verb.Cancel, D.Bundle => Verb.Skip, _ => Verb.Proceed }, 0);
            default:
                throw new NotSupportedException("SpireNet action: " + c.Kind);
        }
    }
}
