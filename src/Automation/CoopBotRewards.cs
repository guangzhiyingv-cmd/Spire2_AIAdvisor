#if !STS2_STABLE
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;
using Sts2Headless;
using Decision = Sts2Headless.Decision;
using DecisionKind = Sts2Headless.DecisionKind;

namespace AlphaDefectAdvisor;

internal sealed partial class CoopBotIntegration
{
    private const string RewardProtocolMod = "AlphaDefectAdvisor-3.0.2-coop.1";
    private Func<ulong, CardReward?> activeReward = null!;
    private Func<Player, CardReward, Task<PlayerChoiceResult>> legacyReward = null!;
    [ThreadStatic] private static bool nativeRewardWait;

    private void InstallRewardChoices(Harmony harmony, Func<string, Type> typeFor)
    {
        // The game's normal handshake requires every peer to carry this protocol.
        if (ModManager.GetGameplayRelevantModNameList()?.Contains(RewardProtocolMod) != true) return;
        var driver = typeFor("BotRewardDriver");
        activeReward = AccessTools.Method(driver, "ActiveReward").CreateDelegate<Func<ulong, CardReward?>>();
        legacyReward = AccessTools.Method(driver, "RewardChoiceAsync").CreateDelegate<Func<Player, CardReward, Task<PlayerChoiceResult>>>();
        var select = AccessTools.Method(typeof(CardReward), "OnSelect")
            .GetCustomAttributes(typeof(AsyncStateMachineAttribute), false).Cast<AsyncStateMachineAttribute>().Single();
        harmony.Patch(AccessTools.Method(typeFor("BotRemoteChoicePatch"), "Prefix"),
            prefix: new HarmonyMethod(typeof(CoopBotIntegration), nameof(SkipLegacyRewardWait)));
        harmony.Patch(AccessTools.Method(select.StateMachineType, "MoveNext"),
            transpiler: new HarmonyMethod(typeof(CoopBotIntegration), nameof(RouteCardRewardWait)));
        GD.Print("[AlphaDefectAdvisor] Host-authoritative SpireNet reward choices ready.");
    }

    private static IEnumerable<CodeInstruction> RouteCardRewardWait(IEnumerable<CodeInstruction> instructions)
    {
        var body = instructions.ToList();
        var original = AccessTools.Method(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice));
        var call = body.Single(instruction => instruction.Calls(original));
        call.opcode = OpCodes.Call;
        call.operand = AccessTools.Method(typeof(CoopBotIntegration), nameof(WaitForRewardChoice));
        return body;
    }

    private static bool SkipLegacyRewardWait(ref bool __result)
    {
        if (!nativeRewardWait) return true;
        __result = true;
        return false;
    }

    private static Task<PlayerChoiceResult> WaitForRewardChoice(PlayerChoiceSynchronizer synchronizer, Player player, uint choiceId)
    {
        var integration = bridge;
        if (integration == null || !integration.isBot(player.NetId) || integration.activeReward(player.NetId) is not { } reward)
            return synchronizer.WaitForRemoteChoice(player, choiceId);

        var manager = RunManager.Instance;
        if (manager.NetService is NetHostGameService host && manager.DebugOnlyGetState() is { } run)
            return integration.AnswerReward(host, run, reward, choiceId);
        if (manager.NetService is not NetClientGameService) return integration.legacyReward(player, reward);

        // Delegate this invocation to the original wait so the game handles the
        // case where the host's reliably delivered answer arrives first.
        nativeRewardWait = true;
        try { return synchronizer.WaitForRemoteChoice(player, choiceId); }
        finally { nativeRewardWait = false; }
    }

    private async Task<PlayerChoiceResult> AnswerReward(NetHostGameService host, RunState run, CardReward reward, uint choiceId)
    {
        var player = reward.Player;
        var result = await ScoreReward(run, reward);
        if (result == null) {
            try { result = await legacyReward(player, reward); }
            catch (Exception error) {
                GD.PushWarning("[AlphaDefectAdvisor] Co-op Bots reward fallback failed: " + error.GetBaseException().Message);
                result = PlayerChoiceResult.FromIndex(reward.CanSkip || reward._cards.Count == 0 ? null : 0);
            }
        }
        if (!host.IsConnected || !ReferenceEquals(run, RunManager.Instance.DebugOnlyGetState())) return result;

        var message = new PlayerChoiceMessage { choiceId = choiceId, result = result.ToNetData() };
        foreach (var peer in host.ConnectedPeers.Where(peer => peer.readyForBroadcasting).ToArray())
            host.SendMessageToClientInternal(message, peer.peerId, message.Mode.ToChannelId(), player.NetId);
        return result;
    }

    private async Task<PlayerChoiceResult?> ScoreReward(RunState run, CardReward reward)
    {
        if (!AdvisorSettings.EnableTeammateSpireNet) return null;
        var player = reward.Player;
        try {
            var worker = ReadyWorker(player.Character.Id.Entry);
            if (worker == null || reward._cards.Count == 0) return null;

            var options = reward._cards.ToArray();
            var alternatives = CardRewardAlternative.Generate(reward).ToArray();
            var context = new CardRewardContext { Reward = reward, Options = options, Alternatives = alternatives };
            var decision = new Decision(DecisionKind.CardReward);
            foreach (var option in options)
                decision.Choices.Add(new("", static () => Task.CompletedTask) { Kind = ActionKind.PickCardReward, A = option.Card });
            foreach (var alternative in alternatives)
                decision.Choices.Add(new("", static () => Task.CompletedTask) { Kind = ActionKind.CardRewardAlt, Key = Vocab.Alt(alternative.OptionId) });

            if (decision.Choices.Count < 2) return null;
            var frame = SpireNetObservation.Build(view, decision, run, player, context);
            var prediction = await Task.Run(() => worker.Worker.Infer(worker.Model.Character, frame, worker.Options))
                .WaitAsync(TimeSpan.FromMilliseconds(1500));
            if (!AdvisorSettings.EnableTeammateSpireNet || !ReferenceEquals(run, RunManager.Instance.DebugOnlyGetState()) ||
                !ReferenceEquals(activeReward(player.NetId), reward) ||
                !reward._cards.Select(option => option.Card).SequenceEqual(options.Select(option => option.Card), ReferenceEqualityComparer.Instance) ||
                prediction.Scores.Length != decision.Choices.Count || prediction.Scores.Any(score => !double.IsFinite(score))) return null;

            var selected = decision.Choices[Array.IndexOf(prediction.Scores, prediction.Scores.Max())];
            int index = selected.Kind == ActionKind.PickCardReward
                ? Array.FindIndex(options, option => ReferenceEquals(option.Card, selected.A))
                : Array.FindIndex(alternatives, alternative => Vocab.Alt(alternative.OptionId) == selected.Key) + options.Length;
            if (index < 0 || selected.Kind == ActionKind.CardRewardAlt && index < options.Length) return null;
            var label = selected.Kind == ActionKind.PickCardReward ? options[index].Card.Id.Entry : alternatives[index - options.Length].OptionId;
            GD.Print($"[AlphaDefectAdvisor] SpireNet teammate {player.NetId} card reward: {label}.");
            return PlayerChoiceResult.FromIndex(index);
        } catch (TimeoutException) {
            return null;
        } catch (Exception error) {
            GD.PushWarning("[AlphaDefectAdvisor] Teammate reward deferred to Co-op Bots: " + error.GetBaseException().Message);
            return null;
        }
    }
}
#endif
