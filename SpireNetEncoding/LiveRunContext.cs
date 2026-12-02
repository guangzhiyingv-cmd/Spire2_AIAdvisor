using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHost.Driver;

// This is the read-only part of SpireHost's run context consumed by ObsEncoder.
// No headless game patches, input injection or simulation are installed in the game.
public sealed class RunContext(RunState run)
{
    public RunManager RunManager => MegaCrit.Sts2.Core.Runs.RunManager.Instance;
    public RunState Run { get; } = run;
    public EpisodeCounters Counters { get; } = new();
    public DrawPileKnowledge DrawKnowledge { get; } = new();
    public bool IsPotionQueued(PotionModel potion) => potion.IsQueued;
    public bool IntentPerformed(Creature creature) =>
        NCombatRoom.Instance?.GetCreatureNode(creature)?.IntentContainer is { } intents &&
        (!intents.IsVisibleInTree() || intents.Modulate.A == 0);

    public DecisionKind SeatScreen(int seat) => RunManager.Instance.InputSynchronizer.GetScreenType(Run.Players[seat].NetId) switch
    {
        NetScreenType.Map => DecisionKind.Map,
        NetScreenType.CardSelection => DecisionKind.CardSelect,
        NetScreenType.Rewards => DecisionKind.Reward,
        NetScreenType.SharedRelicPicking => DecisionKind.Treasure,
        NetScreenType.Room => Run.CurrentRoom switch {
            CombatRoom when CombatManager.Instance.IsInProgress => DecisionKind.Combat,
            EventRoom => DecisionKind.Event, MerchantRoom => DecisionKind.Shop,
            RestSiteRoom => DecisionKind.Rest, TreasureRoom => DecisionKind.Treasure,
            _ => DecisionKind.None
        },
        _ => DecisionKind.None
    };

    public int SeatStatusBits(int seat)
    {
        var status = SeatScreen(seat) == DecisionKind.Map ? SeatStatus.Proceeded : SeatStatus.None;
        if (RunManager.Instance.MapSelectionSynchronizer.GetVote(Run.Players[seat]).HasValue) status |= SeatStatus.VotedMap;
        return (int)status;
    }
}

public sealed class EpisodeCounters
{
    public int CombatsWon, ElitesWon, BossesWon;
    public int LastWonRoomType = -1, LastWonTotalFloor = -1;
    private object? lastPoint;
    private int lastRoomCount = -1;
    private bool lastInProgress;

    public void Refresh(RunState run)
    {
        bool inProgress = CombatManager.Instance.IsInProgress;
        var pointNow = run.CurrentMapPointHistoryEntry;
        int rooms = pointNow?.Rooms.Count ?? 0;
        if (ReferenceEquals(pointNow, lastPoint) && rooms == lastRoomCount && inProgress == lastInProgress) return;
        lastPoint = pointNow;
        lastRoomCount = rooms;
        lastInProgress = inProgress;
        CombatsWon = ElitesWon = BossesWon = 0;
        LastWonRoomType = LastWonTotalFloor = -1;
        int floor = 0, previousFloor = -1;
        RoomType? previous = null;
        // Hold back the most recent battle until it is known to have finished.
        foreach (var act in run.MapPointHistory)
            foreach (var point in act)
            {
                floor++;
                foreach (var room in point.Rooms)
                    if (room.RoomType is RoomType.Monster or RoomType.Elite or RoomType.Boss)
                    {
                        if (previous.HasValue) Count(previous.Value, previousFloor);
                        previous = room.RoomType;
                        previousFloor = floor;
                    }
            }
        if (previous.HasValue && !inProgress) Count(previous.Value, previousFloor);
    }

    void Count(RoomType room, int floor)
    {
        CombatsWon++;
        if (room == RoomType.Elite) ElitesWon++;
        if (room == RoomType.Boss) BossesWon++;
        LastWonRoomType = (int)room;
        LastWonTotalFloor = floor;
    }
}
