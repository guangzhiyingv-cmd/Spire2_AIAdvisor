using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game;

namespace Sts2Headless;

// The encoder consumes these read-only views in place of the training host.
public sealed partial class RunSession
{
    public static RunState State => RunManager.Instance.DebugOnlyGetState()!;
    public static Player? TrySoloPlayer(RunState? state)
    {
        var manager = RunManager.Instance;
        if (state?.Players is not { Count: 1 } players || manager.NetService?.Type != NetGameType.Singleplayer ||
            !ReferenceEquals(state, manager.DebugOnlyGetState())) return null;
        return LocalContext.IsMe(players[0]) ? players[0] : null;
    }
    internal static bool WorkshopMultiplayer { get; set; }

    public static Player? TryAdvicePlayer(RunState? state)
    {
        var manager = RunManager.Instance;
        if (WorkshopMultiplayer && manager.NetService?.Type is NetGameType.Host or NetGameType.Client)
            return state != null && ReferenceEquals(state, manager.DebugOnlyGetState()) && LocalContext.NetId is ulong id
                ? state.GetPlayer(id) : null;
        return TrySoloPlayer(state);
    }

    public bool CombatOnly => false;
    public bool IsVictory => false;
    public int Steps { get; set; }
    public PendingCardChoice? Selecting { get; set; }
    public IReadOnlyList<int> SelectedIndices { get; set; } = [];
}
public static class UiFlows { public static int CombatsWon { get; set; } }
public sealed record ReportedRewards(RewardsSet Set, IReadOnlyList<Reward> Available);
public static class RewardsFlow
{
    public static ReportedRewards? Pending { get; set; }
    public static RewardsSet? ActiveSet { get; set; }
    public static Reward? ActiveChoice { get; set; }
    public static IReadOnlySet<Reward>? ActiveAttempted => null;
    public static IEnumerable<Reward> Unclaimed(RewardsSet set, IReadOnlySet<Reward>? attempted, Reward? except) =>
        set.Rewards.Where(r => !r.SuccessfullySelected && r != except);
}
