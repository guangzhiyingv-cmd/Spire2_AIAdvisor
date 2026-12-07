#if !STS2_STABLE
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;
using SpireHost.Driver.Combat;
using Sts2Headless;

namespace AlphaDefectAdvisor;

internal sealed partial class CoopBotIntegration(string runtime)
{
    private const string SupportedVersion = "0.41.1";
    private const ulong DecisionBudgetMs = 350;
    private static CoopBotIntegration? bridge;
    private readonly RunSession view = new();
    private readonly Dictionary<string, SeatWorker> workers = new(StringComparer.Ordinal);
    private Func<ulong, bool> isBot = null!;
    private FieldInfo pendingCard = null!;
    private FieldInfo pendingPotion = null!;
    private PropertyInfo focusTarget = null!;
    private Scoring? scoring;
    private readonly HashSet<ulong> attemptedSeats = new();
    private (CombatState Combat, uint Action)? position;
    private ulong lastSeat;

    private sealed class SeatWorker(ClockedWorker worker, WorkerModel model, InferenceOptions options)
    {
        public readonly ClockedWorker Worker = worker;
        public readonly WorkerModel Model = model;
        public readonly InferenceOptions Options = options;
        public Task? Preparing;
        public bool Failed;
    }

    private sealed record Scoring(CombatState Combat, uint Action, Player Bot, byte[] Frame, Choice[] Choices,
        Task<Prediction> Task, ulong Deadline);

    public static void Install(SceneTree tree, string runtime)
    {
        var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "CoopBots");
        if (assembly == null) return;
        Type TypeFor(string name) => assembly.GetType($"CoopBots.{name}", throwOnError: true)!;
        if ((string?)AccessTools.Field(TypeFor("ModEntry"), "Version").GetValue(null) != SupportedVersion) {
            GD.Print($"[AlphaDefectAdvisor] SpireNet teammate integration supports Co-op Bots {SupportedVersion}.");
            return;
        }

        var autoplay = TypeFor("AutoPilot");
        var choiceSync = TypeFor("BotChoicePlanSync");
        var resume = AccessTools.Method(TypeFor("BotTurnStartChoiceSync"), "Resume",
            [typeof(CombatState), typeof(GameAction).MakeByRefType(), typeof(Action).MakeByRefType()]);
        var harmony = new Harmony("local.alphadefect.coopbots");
        var callbacks = typeof(CoopBotIntegration);
        var integration = new CoopBotIntegration(runtime) {
            isBot = AccessTools.Method(TypeFor("BotRegistry"), "IsBot").CreateDelegate<Func<ulong, bool>>(),
            pendingCard = AccessTools.Field(choiceSync, "pending") ?? throw new MissingFieldException("CoopBots pending card"),
            pendingPotion = AccessTools.Field(choiceSync, "pendingPotion") ?? throw new MissingFieldException("CoopBots pending potion"),
            focusTarget = AccessTools.Property(TypeFor("BotCooperation"), "FocusTarget") ?? throw new MissingMemberException("CoopBots focus target")
        };
        try {
            harmony.Patch(resume, postfix: new HarmonyMethod(callbacks, nameof(OfferModelAction)));
            harmony.Patch(AccessTools.Method(autoplay, "CanToggle"), prefix: new HarmonyMethod(callbacks, nameof(DisableHumanToggle)));
            harmony.Patch(AccessTools.Method(autoplay, "Set"), prefix: new HarmonyMethod(callbacks, nameof(KeepHumanControl)));
            harmony.Patch(AccessTools.Method(typeof(RunManager), nameof(RunManager.CleanUp)),
                postfix: new HarmonyMethod(callbacks, nameof(RetireWorkers)));
            integration.InstallRewardChoices(harmony, TypeFor);
            AccessTools.Method(autoplay, "Clear").Invoke(null, null);
            bridge = integration;
            tree.Root.TreeExiting += integration.Reset;
            GD.Print("[AlphaDefectAdvisor] Co-op Bots SpireNet integration ready.");
        } catch {
            harmony.UnpatchAll(harmony.Id);
            throw;
        }
    }

    private static bool DisableHumanToggle(ref bool __result)
    {
        __result = false;
        return false;
    }

    private static bool KeepHumanControl(bool handedOver) => !handedOver;

    private static void RetireWorkers() => bridge?.Reset();

    private static void OfferModelAction(CombatState state, ref GameAction? action, ref bool __result)
    {
        // The original method owns any turn-start choice already in flight. This
        // hook runs after CoopBots' host, pause, pacing and play-phase checks.
        if (__result || bridge == null || !AdvisorSettings.EnableTeammateSpireNet) return;
        try { __result = bridge.TryOffer(state, out action); }
        catch (Exception error) {
            action = null;
            GD.PushWarning("[AlphaDefectAdvisor] Teammate decision deferred to Co-op Bots: " + error.GetBaseException().Message);
        }
    }

    private bool TryOffer(CombatState combat, out GameAction? action)
    {
        action = null;
        var manager = RunManager.Instance;
        if (manager.NetService.Type != NetGameType.Host || LocalContext.NetId != manager.NetService.NetId ||
            manager.DebugOnlyGetState() is not { } run || focusTarget.GetValue(null) != null ||
            pendingCard.GetValue(null) != null || pendingPotion.GetValue(null) != null ||
            CombatReadiness.Engine(CombatManager.Instance, manager, out var active) != NotReady.Ready ||
            !ReferenceEquals(active, combat)) return false;

        bool Eligible(Player player) => player.NetId != manager.NetService.NetId && isBot(player.NetId) &&
            CombatReadiness.Seat(CombatManager.Instance, manager, player, false) == NotReady.Ready;

        uint actionId = manager.ActionQueueSet.NextActionId;
        if (position != (combat, actionId)) {
            position = (combat, actionId);
            attemptedSeats.Clear();
        }
        ulong now = Time.GetTicksMsec();
        if (scoring is { } request) {
            bool current = request.Action == actionId && ReferenceEquals(request.Combat, combat) && Eligible(request.Bot);
            if (!request.Task.IsCompleted) return current && now < request.Deadline;
            scoring = null;
            var worker = workers[request.Bot.Character.Id.Entry];
            if (request.Task.IsFaulted || request.Task.IsCanceled) {
                worker.Failed = true;
                GD.PushWarning("[AlphaDefectAdvisor] Teammate model unavailable: " + request.Task.Exception?.GetBaseException().Message);
                return false;
            }
            if (!current || now >= request.Deadline) return false;

            if (Screens.Combat(request.Bot, spireNet: true, localSeat: false) is not { } currentDecision) return false;
            byte[] frame = SpireNetObservation.Build(view, currentDecision, run, request.Bot);
            var scores = request.Task.Result.Scores;
            if (scores.Length != request.Choices.Length || scores.Any(score => !double.IsFinite(score)) ||
                !frame.AsSpan().SequenceEqual(request.Frame)) return false;
            int best = Array.IndexOf(scores, scores.Max());
            var before = request.Choices[best];
            var after = currentDecision.Choices[best];
            if (before.Kind != after.Kind || !ReferenceEquals(before.A, after.A) || !ReferenceEquals(before.B, after.B) ||
                !TryCombatAction(after, request.Bot, out action)) return false;

            GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {request.Bot.NetId}: {after.Kind} {((AbstractModel)after.A!).Id.Entry}.");
            return true;
        }

        foreach (var bot in combat.Players.Where(Eligible).OrderBy(player => player.NetId <= lastSeat).ThenBy(player => player.NetId)) {
            if (attemptedSeats.Contains(bot.NetId) || RelicCounterWait.Any(combat.Players)) continue;
            var worker = ReadyWorker(bot.Character.Id.Entry);
            if (worker == null) continue;
            attemptedSeats.Add(bot.NetId);
            lastSeat = bot.NetId;
            if (Screens.Combat(bot, spireNet: true, localSeat: false) is not { } decision ||
                !decision.Choices.Any(SupportsCombatAction)) continue;
            byte[] frame = SpireNetObservation.Build(view, decision, run, bot);
            scoring = new(combat, actionId, bot, frame, decision.Choices.ToArray(),
                Task.Run(() => worker.Worker.Infer(worker.Model.Character, frame, worker.Options)), Time.GetTicksMsec() + DecisionBudgetMs);
            return true;
        }
        return false;
    }

    private SeatWorker? ReadyWorker(string character)
    {
        if (!workers.TryGetValue(character, out var worker)) {
            var options = new InferenceOptions(Math.Clamp(AdvisorSettings.Threads, 1, 2), "spirenet", "");
            worker = new(new ClockedWorker(runtime), new(character, options.Family, options.Model), options);
            workers.Add(character, worker);
        }
        if (worker.Failed) return null;
        if (worker.Worker.ReadyFor(worker.Model)) return worker;
        if (worker.Preparing == null) {
            worker.Preparing = Task.Run(() => worker.Worker.Prepare(worker.Model, worker.Options.Threads));
        } else if (worker.Preparing.IsCompleted) {
            worker.Failed = true;
            GD.PushWarning("[AlphaDefectAdvisor] Teammate model preparation failed: " + worker.Preparing.Exception?.GetBaseException().Message);
        }
        return null;
    }

    private static bool TryCombatAction(Choice choice, Player bot, out GameAction? action)
    {
        action = null;
        if (!SupportsCombatAction(choice)) return false;
        var target = choice.B as Creature;
        if (target != null && (!ReferenceEquals(target.CombatState, bot.Creature.CombatState) || !target.IsAlive ||
            target.IsEnemy && !target.IsHittable)) return false;
        if (choice.A is CardModel card && ReferenceEquals(card.Owner, bot) &&
            bot.PlayerCombatState!.Hand.Cards.Contains(card) && card.CanPlayTargeting(target)) {
            action = new PlayCardAction(card, target);
        } else if (choice.A is PotionModel potion && ReferenceEquals(potion.Owner, bot) &&
            !potion.IsQueued && !potion.HasBeenRemovedFromState && bot.CanUseOrRemovePotions &&
            !RunManager.Instance.IsPotionUseLocked && bot.GetPotionSlotIndex(potion) is >= 0 and var slot) {
            if (choice.Kind == ActionKind.DiscardPotion)
                action = new DiscardPotionGameAction(bot, (uint)slot, true);
            else if (potion.Usage is PotionUsage.AnyTime or PotionUsage.CombatOnly &&
                potion.PassesCustomUsabilityCheck && potion.IsValidTarget(target))
                action = new UsePotionAction(potion, target, true);
        }
        return action != null;
    }

    // Effects that open a selection still use CoopBots' synchronized choice plans.
    private static bool SupportsCombatAction(Choice choice) => choice.Kind switch {
        ActionKind.PlayCard => choice.A is StrikeIronclad or StrikeSilent or StrikeRegent or StrikeDefect or StrikeNecrobinder or StrikeFool or
            DefendIronclad or DefendSilent or DefendRegent or DefendDefect or DefendNecrobinder or DefendFool or
            Bash or Neutralize or Zap or Dualcast or FallingStar or Venerate or Bodyguard or Unleash or FoolishShot or
            Afterimage or Anger or Backflip or BallLightning or Barrage or BladeDance or BodySlam or ColdSnap or DaggerSpray or
            Defragment or DodgeAndRoll or FlameBarrier or Footwork or Glacier or Hemokinesis or Inflame or
            IronWave or LegSweep or PiercingWail or PoisonedStab or PommelStrike or Rampage or ShrugItOff or Skewer or SuckerPunch or
            SweepingBeam or Thunderclap or TwinStrike or Uppercut or Whirlwind,
        ActionKind.UsePotion => choice.A is BlockPotion or BloodPotion or DexterityPotion or EnergyPotion or FirePotion or FlexPotion or
            FocusPotion or PoisonPotion or PotionOfCapacity or RegenPotion or SpeedPotion or StarPotion or StrengthPotion or
            VulnerablePotion or WeakPotion,
        ActionKind.DiscardPotion => choice.A is PotionModel,
        _ => false
    };

    private void Reset()
    {
        foreach (var worker in workers.Values) worker.Worker.Retire();
        workers.Clear();
        scoring = null;
        attemptedSeats.Clear();
        position = null;
        lastSeat = 0;
    }
}
#endif
