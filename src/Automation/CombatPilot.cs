using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;
using NotReady = SpireHost.Driver.NotReady;
using SpireHost.Driver.Combat;
using Sts2Headless;
using Decision = Sts2Headless.Decision;

namespace AlphaDefectAdvisor;

// All methods run on Godot's main thread. Inference results are only offered
// here after the controller has matched them to a newly observed position.
internal sealed class CombatPilot
{
    public bool Active { get; private set; }
    public ulong Actions { get; private set; }
    public bool Tracking => owner != null;
    Player? owner;
    object? encounter;
    ActionQueueSet? queue;
    Func<GameAction, bool>? awaiting;
    GameAction? submitted;
    ulong requestedAt;
    (object Prompt, ActionKind Kind, object? Card, int Selected)? lastClick;
    Screens.SelectionState? lastSelection;
    ulong lastSelectionClick;

    static bool InSoloCombat(Player? player) => player != null && player.Creature.IsAlive &&
        player.Creature.CombatState != null && CombatManager.Instance.IsInProgress && !CombatManager.Instance.IsOverOrEnding &&
        ReferenceEquals(player, RunSession.TrySoloPlayer(RunSession.State));

    static bool CombatScreen() => ActiveScreenContext.Instance.GetCurrentScreen() is
        NCombatRoom or NCardGridSelectionScreen or NChooseACardSelectionScreen;

    public bool Toggle(Player player)
    {
        if (Active) { Stop(); return true; }
        if (!InSoloCombat(player) || !CombatScreen() || ((SceneTree)Engine.GetMainLoop()).Paused) return false;
        if (!ReferenceEquals(encounter, player.Creature.CombatState) || !ReferenceEquals(owner, player)) {
            Reset();
            owner = player;
            encounter = player.Creature.CombatState;
            queue = RunManager.Instance.ActionQueueSet;
            queue.ActionEnqueued += OnEnqueued;
        }
        Active = true;
        return true;
    }

    public void Update(Player? player)
    {
        if (owner == null) return;
        if (!ReferenceEquals(owner, player) || !InSoloCombat(player) || !ReferenceEquals(encounter, player!.Creature.CombatState)) {
            Reset();
        } else if (Active && (!CombatScreen() || ((SceneTree)Engine.GetMainLoop()).Paused)) {
            Stop();
        }
    }

    // A quick off/on toggle must not submit an action twice while the game queues it.
    public void Stop() => Active = false;
    public void Reset()
    {
        Stop();
        if (queue != null) queue.ActionEnqueued -= OnEnqueued;
        queue = null;
        owner = null;
        encounter = null;
        submitted = null;
        awaiting = null;
        lastClick = null;
        lastSelection = null;
    }

    void OnEnqueued(GameAction action)
    {
        if (owner?.NetId == action.OwnerId && awaiting?.Invoke(action) == true) {
            submitted = action;
            awaiting = null;
        }
    }

    public void Apply(Player me, Decision decision, int index)
    {
        if (!Active) return;
        Update(me);
        if (!Active || (uint)index >= decision.Choices.Count) return;
        if (awaiting != null) {
            if (Time.GetTicksMsec() - requestedAt > 10000) Stop();
            return;
        }
        try {
            var choice = decision.Choices[index];
            var screen = ActiveScreenContext.Instance.GetCurrentScreen();
            if (decision.Kind == DecisionKind.CardSelect) {
                Select(screen, decision, choice);
                return;
            }
            if (decision.Kind != DecisionKind.Combat || screen is not NCombatRoom ||
                NPlayerHand.Instance is not { IsInCardSelection: false, InCardPlay: false } hand ||
                hand.PeekButton.IsPeeking) return;
            lastClick = null;
            if (submitted is { State: not (GameActionState.Finished or GameActionState.Canceled) }) return;
            var cm = CombatManager.Instance;
            var run = RunManager.Instance;
            if (CombatReadiness.Engine(cm, run, out _) != NotReady.Ready ||
                CombatReadiness.Seat(cm, run, me, true) != NotReady.Ready) return;
            submitted = null;
            var target = choice.B as Creature;
            if (target != null && (!ReferenceEquals(target.CombatState, encounter) || !target.IsAlive ||
                (target.IsEnemy && !target.IsHittable))) return;
            switch (choice.Kind) {
                case ActionKind.PlayCard when choice.A is CardModel card && ReferenceEquals(card.Owner, me) &&
                    me.PlayerCombatState!.Hand.Cards.Contains(card) && card.CanPlayTargeting(target):
                    var cardIndex = NetCombatCard.FromModel(card).CombatCardIndex;
                    var creatureId = target?.CombatId;
                    Expect(a => a is PlayCardAction play && play.NetCombatCard.CombatCardIndex == cardIndex && play.TargetId == creatureId);
                    if (!card.TryManualPlay(target)) awaiting = null;
                    break;
                case ActionKind.UsePotion or ActionKind.DiscardPotion when choice.A is PotionModel potion &&
                    ReferenceEquals(potion.Owner, me) && !potion.IsQueued && !potion.HasBeenRemovedFromState &&
                    me.CanUseOrRemovePotions && !run.IsPotionUseLocked:
                    var slot = me.GetPotionSlotIndex(potion);
                    if (slot < 0 || !ReferenceEquals(me.GetPotionAtSlotIndex(slot), potion)) return;
                    if (choice.Kind == ActionKind.DiscardPotion) {
                        Expect(a => a is DiscardPotionGameAction discard && discard._potionSlotIndex == slot);
                        run.ActionQueueSynchronizer.RequestEnqueue(new DiscardPotionGameAction(me, (uint)slot, true));
                    } else if (potion.Usage is PotionUsage.AnyTime or PotionUsage.CombatOnly &&
                        potion.PassesCustomUsabilityCheck && potion.IsValidTarget(target)) {
                        var targetId = target?.CombatId;
                        Expect(a => a is UsePotionAction use && use.PotionIndex == slot && use.TargetId == targetId);
                        potion.EnqueueManualUse(target);
                    }
                    break;
                case ActionKind.EndTurn:
                    int turn = me.PlayerCombatState!.TurnNumber;
                    Expect(a => a is EndPlayerTurnAction end && end._turnNumber == turn);
                    run.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, turn));
                    break;
            }
        } catch (SelectionChanged) { throw; }
        catch (Exception ex) {
            Stop();
            throw new InvalidOperationException("Combat control stopped",ex);
        }
    }

    void Expect(Func<GameAction, bool> matches)
    {
        Actions++;
        awaiting = matches;
        requestedAt = Time.GetTicksMsec();
    }

    public void Select(IScreenContext? screen, Decision decision, Choice choice)
    {
        object? prompt;
        Node controls;
        if (screen is NCombatRoom && NPlayerHand.Instance is { IsInCardSelection: true } hand) {
            if (hand.PeekButton.IsPeeking || hand._selectionCompletionSource?.Task.IsCompleted != false) return;
            prompt = hand._selectionCompletionSource;
            controls = hand;
        } else if (screen is NChooseACardSelectionScreen choose) {
            if (choose._screenComplete || choose._peekButton.IsPeeking ||
                Time.GetTicksMsec() - choose._openedTicks <= 350) return;
            prompt = controls = choose;
        } else if (screen is NCardGridSelectionScreen grid) {
            if (grid._peekButton.IsPeeking || grid._completionSource.Task.IsCompleted) return;
            prompt = controls = grid;
        } else return;
        Screens.CheckSelection(decision,screen,choice);
        var click = (prompt!, choice.Kind, choice.A, decision.Selected);
        var state = Screens.SelectionOf(decision)!;
        if (lastClick == click && state.Matches(lastSelection)) {
            if (Time.GetTicksMsec()-lastSelectionClick > 3500)
                throw new SelectionChanged($"No response to {choice.Kind} for {choice.A}. Duplicate click suppressed.");
            return;
        }
        if (choice.Kind == ActionKind.SelectCard && choice.A is CardModel card) {
            var holders = controls.FindChildren("*", "", true, false).OfType<NCardHolder>()
                .Where(h => ReferenceEquals(h.CardModel, card) && h.IsVisibleInTree() && h.Hitbox.IsEnabled).Take(2).ToArray();
            if (holders.Length != 1) throw new SelectionChanged($"Expected one active holder for {card}, found {holders.Length}");
            var holder = holders[0];
            Actions++;
            lastClick = click;
            lastSelection = state;
            lastSelectionClick = Time.GetTicksMsec();
            holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
        } else if (choice.Kind is ActionKind.ConfirmSelection or ActionKind.Leave) {
            var button = controls is NChooseACardSelectionScreen one ? one._skipButton : choice.A as NClickableControl;
            if (button is not { IsEnabled: true } || !controls.IsAncestorOf(button) || !button.IsVisibleInTree())
                throw new SelectionChanged("Selection button changed");
            Actions++;
            lastClick = click;
            lastSelection = state;
            lastSelectionClick = Time.GetTicksMsec();
            button.ForceClick();
        }
    }
}
