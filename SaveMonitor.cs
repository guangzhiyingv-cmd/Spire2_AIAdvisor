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
    RunState? run;
    long start;
    SaveProgress progress = new();
    Task<(SaveNode? Node, string Status)>? read;
    ulong entered, nextRead;
    bool reportedError;

    public void Reset()
    {
        if (run == null) return;
        run = null;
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
                start = StartTime?.GetValue(manager) is long value ? value : 0;
                run = state;
            }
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
                string name = mode == NetGameType.Host ? "current_run_mp.save" : "current_run.save";
                string path = ProjectSettings.GlobalizePath(saves.GetProfileScopedPath("saves/" + name).Replace('\\', '/'));
                read = Task.Run(() => SaveNode.Read(path));
            } else if (read.IsCompleted) {
                var result = read.GetAwaiter().GetResult();
                read = null;
                var saved = result.Node;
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
