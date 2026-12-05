using System.Reflection;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace AlphaDefectAdvisor;

// Compare the saved position itself. A timestamp can change on cloud sync or
// on a second save in the same room, and two rooms can share a timestamp.
internal readonly record struct SaveNode(long Start, int Act, int Count, int Col, int Row)
{
    public static (SaveNode? Node, string Status) Read(string path)
    {
        try {
            using var file = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(file);
            var root = doc.RootElement;
            var route = root.GetProperty("visited_map_coords");
            int count = route.GetArrayLength();
            if (count == 0) return (null, "empty route");
            var last = route[count - 1];
            var node = new SaveNode(root.GetProperty("start_time").GetInt64(),
                root.GetProperty("current_act_index").GetInt32(), count,
                last.GetProperty("col").GetInt32(), last.GetProperty("row").GetInt32());
            return (node, $"saved act={node.Act} node={count} pos=({node.Col},{node.Row})");
        } catch (Exception ex) {
            // Missing, partially replaced or inaccessible files are retried.
            return (null, ex.GetType().Name);
        }
    }
}

internal sealed class SaveProgress
{
    public SaveNode? Current { get; private set; }
    SaveNode? previousUnconfirmed;
    public bool Confirmed { get; private set; }
    public bool Warning { get; private set; }

    public bool Enter(SaveNode node)
    {
        if (Current == node) return false;
        bool forward = Current is { } old && old.Start == node.Start &&
            (node.Act > old.Act || node.Act == old.Act && node.Count > old.Count);
        previousUnconfirmed = forward && !Confirmed ? Current : null;
        if (!forward) Warning = false;
        Current = node;
        Confirmed = false;
        return true;
    }

    public void Check(SaveNode? saved, bool graceElapsed)
    {
        if (Current == null) return;
        if (saved == Current) {
            Confirmed = true;
            previousUnconfirmed = null;
            Warning = false;
        } else if (!Confirmed) {
            // A late write for the preceding room breaks the streak too.
            if (saved != null && saved == previousUnconfirmed) {
                previousUnconfirmed = null;
                Warning = false;
            }
            if (graceElapsed && previousUnconfirmed != null) Warning = true;
        }
    }
}

internal sealed class SaveMonitor
{
    // Both supported builds serialize this field as start_time. If it moves,
    // still check the map position and reset on RunState changes.
    static readonly FieldInfo? StartTime = typeof(RunManager).GetField("_startTime",
        BindingFlags.Instance | BindingFlags.NonPublic);
    internal static long RunStart() => StartTime?.GetValue(RunManager.Instance) is long value ? value : 0;
    RunState? run;
    long start;
    SaveProgress progress = new();
    Task<(SaveNode? Node, string Status)>? read;
    ulong entered, nextRead;
    bool reportedError;
    public string? Detail { get; private set; }
    string? path;
    string status="";

    public void Reset()
    {
        if (run == null) return;
        run = null;
        path=null; Detail=null;
        progress = new();
        read = null;
        reportedError = false;
    }

    public bool Update(RunState state, ulong now)
    {
        try {
            var manager = RunManager.Instance;
            var mode = manager.NetService?.Type;
            if (!manager.ShouldSave || manager.IsGameOver || mode is not (NetGameType.Singleplayer or NetGameType.Host)) {
                Reset();
                return false;
            }
            if (!ReferenceEquals(run, state)) {
                Reset();
                start = RunStart();
                run = state;
            }
            path??=CheckpointRepair.RunPath(mode==NetGameType.Host);
            Detail=CheckpointRepair.Warning(path);
            if(Detail!=null) return true;
            if(progress.Warning) Detail=Ui.T($"未确认进度，接管已停止。当前第 {state.CurrentActIndex+1} 幕，{status}。暂勿读档。检查日志中的 Failed to save run、磁盘空间、云同步和其他存档模组。",$"Save unconfirmed. Autopilot stopped. {status}. Avoid reloading. Check save errors, disk, sync and other mods.");
            var route = state.VisitedMapCoords;
            if (route.Count == 0) return progress.Warning;
            var last = route[route.Count - 1];
            var current = new SaveNode(start, state.CurrentActIndex, route.Count, last.col, last.row);
            if (progress.Enter(current)) {
                entered = now;
                nextRead = now + 250;
                read = null; // A previous room's background read cannot confirm this one.
            }
            if (progress.Confirmed || now < nextRead) return progress.Warning;
            var saves = SaveManager.Instance;
            if (saves.CurrentRunSaveTask is { IsCompleted: false } && now - entered < 5000)
                return progress.Warning;
            if (read == null) {
                var localPath=path;
                read = Task.Run(() => SaveNode.Read(localPath));
            } else if (read.IsCompleted) {
                var result = read.GetAwaiter().GetResult();
                read = null;
                var saved = result.Node;
                status=saved is {} node ? Ui.T($"磁盘记录为第 {node.Act+1} 幕第 {node.Count} 个节点，当前为第 {current.Count} 个节点",result.Status)
                    : Ui.T("读取结果 "+result.Status,result.Status);
                if (start == 0 && saved is { } pos) saved = pos with { Start = 0 };
                bool warned = progress.Warning;
                progress.Check(saved, now - entered >= 1500);
                if (progress.Warning != warned) {
                    GD.Print($"[AlphaDefectAdvisor] Save check warning={progress.Warning} act={current.Act} " +
                        $"node={current.Count} pos=({current.Col},{current.Row}), {result.Status}, " +
                        $"sameRun={saved?.Start == start}");
                }
                nextRead = now + (progress.Warning ? 2500UL : 750UL);
            }
        } catch (Exception ex) {
            // Monitoring must never interrupt play or model updates.
            if (!reportedError) GD.PushWarning("[AlphaDefectAdvisor] Save monitor: " + ex.GetType().Name);
            reportedError = true;
            nextRead = now + 5000;
        }
        return progress.Warning;
    }
}
