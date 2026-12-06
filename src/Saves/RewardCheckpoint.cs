using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using FileAccess = System.IO.FileAccess;

namespace AlphaDefectAdvisor;

// CombatManager saves a finished room BEFORE generating rewards. On Continue the
// game generates them again. Serializing the live reward UI would advance RNG
// twice and could preserve money already taken from another button.
internal sealed class RewardCheckpoint
{
    object? room;
    Task<string>? write;
    long retryAt;

    internal string? WaitFor(RunState run,CombatRoom combat)
    {
        if (!RunManager.Instance.ShouldSave) return null;
        if (!ReferenceEquals(room,combat)) { room=combat; write=null; retryAt=0; }
        string waiting=Ui.T("正在固定领金币前的战后存档…","Saving the pre-gold checkpoint…");
        if (SaveManager.Instance.CurrentRunSaveTask is {IsCompleted:false}) return waiting;
        if (write==null) {
            if (System.Environment.TickCount64<retryAt)
                return Ui.T("战后存档尚未核验，已暂停自动领奖，稍后自动重试。","Checkpoint unverified. Automatic rewards paused. Retrying shortly.");
            long start=SaveMonitor.RunStart();
            int act=run.CurrentActIndex;
            var route=run.VisitedMapCoords.Select(p=>((int)p.col,(int)p.row)).ToArray();
            string encounter=combat.Encounter.Id.ToString();
            string path=CheckpointRepair.RunPath();
            string[] roots=[RuntimeFiles.Cache,RuntimeFiles.Local];
            write=Task.Run(()=>Pin(path,roots,start,act,route,encounter));
        }
        if (!write.IsCompleted) return waiting;
        if (write.IsCompletedSuccessfully) return null;
        if (write.Exception is {} error) RecentErrors.Record("领奖前存档","已暂停自动领奖并安排重试。若持续失败，请检查磁盘和存档同步，保留原存档和备份。",error);
        write=null;
        retryAt=System.Environment.TickCount64+3000;
        return Ui.T("战后存档尚未核验，已暂停自动领奖，稍后自动重试。","Checkpoint unverified. Automatic rewards paused. Retrying shortly.");
    }

    internal static string Pin(string path,string[] roots,long start,int act,(int col,int row)[] route,string encounter)
    {
        string slot=CheckpointFiles.SlotKey(path)[..16];
        // Serialize rotation and cross-cache cleanup, including a second game process.
        using var gate=new System.Threading.Mutex(false,"AlphaDefectAdvisor.PreGold."+slot);
        try { if(!gate.WaitOne(TimeSpan.FromSeconds(5)))throw new IOException("Pre-gold checkpoint busy"); }
        catch(AbandonedMutexException) { }
        try { return PinLocked(path,roots,slot,start,act,route,encounter); }
        finally { gate.ReleaseMutex(); }
    }

    static string PinLocked(string path,string[] roots,string slot,long start,int act,(int col,int row)[] route,string encounter)
    {
        using var source=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var memory=new MemoryStream();
        source.CopyTo(memory);
        byte[] bytes=memory.ToArray();
        using var doc=JsonDocument.Parse(bytes);
        var run=doc.RootElement;
        if (start<=0 || run.GetProperty("start_time").GetInt64()!=start ||
            run.GetProperty("current_act_index").GetInt32()!=act ||
            run.GetProperty("players").GetArrayLength()!=1 ||
            !run.GetProperty("visited_map_coords").EnumerateArray().Select(p=>
                (p.GetProperty("col").GetInt32(),p.GetProperty("row").GetInt32())).SequenceEqual(route) ||
            !run.TryGetProperty("pre_finished_room",out var finished) || finished.ValueKind!=JsonValueKind.Object ||
            !finished.GetProperty("is_pre_finished").GetBoolean() ||
            finished.GetProperty("encounter_id").GetString()!=encounter)
            throw new InvalidDataException("Expected this run's finished combat checkpoint");
        var comparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        var files=roots.Where(Path.IsPathFullyQualified)
            .Select(root=>Path.GetFullPath(Path.Combine(root,"recovery","pre-gold",slot,"advisor-latest.save")))
            .Distinct(comparer).ToArray();
        Exception? last=null;
        foreach (string file in files) {
            try {
                Store(file,bytes);
                // On Windows also fence a second path that resolves to this same file.
                using var held=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                // Only retire our own rolling files, and only after verified success.
                // Never enumerate historical snapshots, emergency copies or player saves.
                foreach(string other in files) {
                    if(!comparer.Equals(other,file)) TryRemove(other);
                    TryRemove(other+".previous");
                    TryRemove(other+".tmp");
                }
                return file;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { last=ex; }
        }
        throw new IOException("Cannot persist pre-gold checkpoint",last);
    }

    static void TryRemove(string path)
    {
        try { File.Delete(path); }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
    }

    static void Store(string file,byte[] bytes)
    {
        bool Matches(string path)=>File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        bool replace=File.Exists(file);
        if(replace && Matches(file))return;
        string temp=file+".tmp",previous=file+".previous";
        TryRemove(temp); // Interrupted staging, never the last verified copy.
        try {
            CheckpointFiles.WriteNew(temp,bytes);
            if(!Matches(temp))throw new IOException("Pre-gold staging mismatch");
            if(replace)File.Replace(temp,file,previous);
            else File.Move(temp,file);
            try {
                if(!Matches(file))throw new IOException("Pre-gold checkpoint readback mismatch");
            } catch {
                if(replace)File.Move(previous,file,true);
                throw;
            }
        } finally { TryRemove(temp); }
    }
}
