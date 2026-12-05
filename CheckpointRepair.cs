using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Sts2Headless;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Saves;
using Outcome = AlphaDefectAdvisor.PendingCheckpoint.Outcome;
using Result = AlphaDefectAdvisor.PendingCheckpoint.Result;

namespace AlphaDefectAdvisor;

internal static class CheckpointRepair
{
    sealed class Slot(string path)
    {
        internal readonly string Path = path;
        internal readonly PendingCheckpoint Journal = new(path,[RuntimeFiles.Cache,RuntimeFiles.Local],Log);
        internal long Generation;
        internal bool Writing;
        internal volatile bool Retry;
        internal volatile Outcome Status;
        internal long Next;
    }
    sealed record Attempt(Slot Slot,long Generation,PendingCheckpoint.Ticket? Ticket);
    static readonly ConcurrentDictionary<string,Slot> Slots = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    [ThreadStatic] static int loading;
    static bool nativeReads;
    static long nextPoll;
    static long restoredUntil;
    static int polling;
    sealed record FullRun(Slot Slot,long Start);
    static volatile FullRun? fullRun;

    internal static void TrackFullRun(bool enabled)
    {
        fullRun=null;
        if(!enabled) return;
        try {
            var run=RunSession.State;
            long start=SaveMonitor.RunStart();
            if(run==null || start<=0 || !MegaCrit.Sts2.Core.Runs.RunManager.Instance.ShouldSave ||
                RunSession.TrySoloPlayer(run)==null) return;
            var slot=Slots.GetOrAdd(Path.GetFullPath(RunPath()),path=>new Slot(path));
            var active=new FullRun(slot,start);
            int act=run.CurrentActIndex;
            var route=run.VisitedMapCoords.Select(p=>((int)p.col,(int)p.row)).ToArray();
            fullRun=active;
            // Do not replace a newer submission if a game save starts before this task.
            long generation=Interlocked.Read(ref slot.Generation);
            _=Task.Run(()=>{
                try {
                    lock(slot) {
                        if(!ReferenceEquals(fullRun,active) || slot.Writing || slot.Generation!=generation ||
                            slot.Retry || slot.Status==Outcome.Conflict) return;
                        if(slot.Journal.SeedPilot(start,act,route)) Log("Full-run checkpoint verified");
                        else Log("Waiting for the next native save to start full-run protection");
                    }
                } catch(Exception ex) { Log("Full-run seed deferred: "+ex.Message); }
            });
        } catch(Exception ex) { Log("Cannot initialize full-run protection: "+ex.Message); }
    }
    static void Log(string text) => GD.Print("[Advisor save] "+text);
    internal static string? RecoveryNotice => System.Environment.TickCount64 < Interlocked.Read(ref restoredUntil)
        ? Ui.T("已自动恢复并核验本地主存档。","Local checkpoint automatically restored and verified.") : null;

    internal static string RunPath(bool multiplayer=false)
    {
        string name=multiplayer ? "current_run_mp.save" : "current_run.save";
        return ProjectSettings.GlobalizePath(SaveManager.Instance.GetProfileScopedPath("saves/"+name).Replace((char)92,'/'));
    }

    static Slot? For(GodotFileIo io,string name)
    {
        if(Path.GetFileName(name) is not ("current_run.save" or "current_run_mp.save")) return null;
        string path=Path.GetFullPath(ProjectSettings.GlobalizePath(io.GetFullPath(name).Replace('\\','/')));
        return Slots.GetOrAdd(path,p=>new Slot(p));
    }

    internal static string? Warning(string path)
    {
        if(!Slots.TryGetValue(Path.GetFullPath(path),out var s)) return null;
        return s.Status switch {
            Outcome.Protected when nativeReads => Ui.T(
                "主存档暂时无法更新，已核验本地副本。模组会自动重试，原生继续可在原档未变时读取副本。请暂停推进，暂勿快速 SL。",
                "Local checkpoint protected. Retrying automatically. Native Continue can use the copy while the original is unchanged. Pause and avoid quick reload."),
            Outcome.Conflict => Ui.T(
                "原档已变化或无法确认归属。为保留现有进度，已停止自动覆盖和接管。暂勿读档或退出，请查看日志 [Advisor save]。",
                "Save conflict. Automatic replacement and autopilot stopped. Avoid reloading or quitting. See [Advisor save]."),
            Outcome.Waiting or Outcome.Protected => Ui.T(
                "尚未确认存档。正在检查自动恢复条件。请暂停，暂勿读档或退出。检查磁盘空间、存档目录修改权限和文件占用。",
                "Save not confirmed. Checking recovery. Pause and avoid reloading or quitting. Check space, permissions and file locks."),
            _ => null
        };
    }

    internal static void Install(Harmony h)
    {
        var type=typeof(GodotFileIo);
        HarmonyMethod Hook(string name)=>new(typeof(CheckpointRepair),name);
        try {
            var signature=new[]{typeof(string),typeof(byte[])};
            h.Patch(AccessTools.Method(type,"DeleteFile",[typeof(string)]),prefix:Hook(nameof(Deleting)));
            h.Patch(AccessTools.Method(type,"WriteFileAsync",signature),prefix:Hook(nameof(Begin)),postfix:Hook(nameof(After)));
            h.Patch(AccessTools.Method(type,"WriteFile",signature),prefix:Hook(nameof(Begin)),finalizer:Hook(nameof(AfterSync)));
        } catch(Exception ex) { GD.PushWarning("[Advisor save] Cannot install local verification: "+ex);return; }
        try {
            // Only native continue checks and run deserialization may see the
            // substitute. Cloud sync, deletes and backup rotation see real files.
            var manager=AccessTools.TypeByName("MegaCrit.Sts2.Core.Saves.Managers.RunSaveManager");
            foreach(string name in new[]{"get_HasRunSave","get_HasMultiplayerRunSave","LoadRunSave","LoadMultiplayerRunSave"})
                h.Patch(AccessTools.Method(manager,name),prefix:Hook(nameof(EnterLoad)),finalizer:Hook(nameof(LeaveLoad)));
            h.Patch(AccessTools.Method(type,"FileExists",[typeof(string)]),prefix:Hook(nameof(Exists)));
            h.Patch(AccessTools.Method(type,"ReadFile",[typeof(string)]),prefix:Hook(nameof(Read)));
            nativeReads=true;
            Log("Native continue recovery installed");
        } catch(Exception ex) { GD.PushWarning("[Advisor save] Native fallback unavailable: "+ex); }
    }

    static void EnterLoad(out int __state) { __state=loading++; }
    static void LeaveLoad(int __state) => loading=__state;

    static void Update(Slot s,Result result)
    {
        if(result.State!=s.Status && result.Reason!=null) Log(result.State+" "+s.Path+" "+result.Reason);
        if(result.State==Outcome.Restored)
            Interlocked.Exchange(ref restoredUntil,System.Environment.TickCount64+6000);
        s.Status=result.State;
        s.Retry=result.State is Outcome.Protected or Outcome.Waiting;
    }

    static byte[]? Fallback(GodotFileIo io,string name,bool reading=false)
    {
        if(!nativeReads || loading==0) return null;
        try {
            if(For(io,name) is not {} s) return null;
            lock(s) {
                var result=s.Journal.Recover(readingDuringWrite:s.Writing,retrying:s.Retry);
                if(!s.Writing && result.State!=Outcome.None) Update(s,result);
                if(reading && !s.Writing && result.State==Outcome.None && !s.Retry)
                    s.Journal.RememberReadablePrimary();
                return result.State==Outcome.Protected ? result.Bytes : null;
            }
        } catch(Exception ex) { Log("Continue check failed: "+ex.Message);return null; }
    }
    static bool Exists(GodotFileIo __instance,string __0,ref bool __result)
    {
        if(Fallback(__instance,__0)==null) return true;
        __result=true;
        return false;
    }
    static bool Read(GodotFileIo __instance,string __0,ref string __result)
    {
        if(Fallback(__instance,__0,true) is not {} bytes) return true;
        __result=Encoding.UTF8.GetString(bytes);
        Log("Native Continue used verified recovery checkpoint");
        return false;
    }

    // The retry loop is independent of the model, the HUD and the active room.
    internal static void Tick()
    {
        long now=System.Environment.TickCount64;
        if(now<nextPoll) return;
        nextPoll=now+1000;
        if((fullRun==null && !Slots.Values.Any(s=>s.Retry)) || Interlocked.Exchange(ref polling,1)!=0) return;
        _=Task.Run(()=>{
            try {
                foreach(var s in Slots.Values) {
                    if((!s.Retry && fullRun?.Slot!=s) || now<s.Next) continue;
                    lock(s) {
                        if(s.Writing || s.Status==Outcome.Conflict) continue;
                        if(!s.Retry) {
                            if(fullRun?.Slot!=s || s.Journal.PilotLength is not long size) continue;
                            var info=new FileInfo(s.Path);
                            if(info.Exists && info.Length==size && s.Journal.PilotWriteTime==info.LastWriteTimeUtc.Ticks) continue;
                            if(!info.Exists) {
                                Update(s,new(Outcome.Conflict,null,"Save disappeared during full-run control"));
                                continue;
                            }
                        }
                        s.Next=now+2500;
                        bool watching=!s.Retry;
                        var result=s.Journal.Recover(retrying:s.Retry);
                        if(watching && result.State==Outcome.None && !s.Journal.HasPilotCopy)
                            result=new(Outcome.Conflict,null,"Full-run checkpoint changed outside the game");
                        if(result.State==Outcome.None) {
                            s.Retry=false;
                            if(!watching) Update(s,new(Outcome.Conflict,null,"Recovery checkpoint no longer available"));
                        }
                        else Update(s,result);
                    }
                }
            } catch(Exception ex) { Log("Retry: "+ex.Message); }
            finally { Volatile.Write(ref polling,0); }
        });
    }

    static void Deleting(GodotFileIo __instance,string __0)
    {
        try {
            if(For(__instance,__0) is not {} s) return;
            lock(s) {
                if(fullRun?.Slot==s) fullRun=null;
                s.Generation++;
                s.Writing=false;
                s.Journal.Cancel();
                Update(s,new(Outcome.None));
            }
        } catch(Exception ex) { Log("Delete notification: "+ex.Message); }
    }

    static void Begin(GodotFileIo __instance,string __0,byte[] __1,out Attempt? __state)
    {
        __state=null;
        try {
            if(For(__instance,__0) is not {} s) return;
            lock(s) {
                s.Writing=true;
                long generation=++s.Generation;
                var active=fullRun;
                try { __state=new(s,generation,s.Journal.Begin(__1,active?.Slot==s ? active.Start : 0)); }
                catch { __state=new(s,generation,null);throw; }
            }
        } catch(Exception ex) { Log("Staging: "+ex.Message); }
    }
    static void After(byte[] __1,Attempt? __state,ref Task __result)
    {
        if(__state!=null) __result=Verify(__state,__1,__result,true);
    }
    static Exception? AfterSync(byte[] __1,Attempt? __state,Exception? __exception)
    {
        if(__state==null) return __exception;
        try {
            Verify(__state,__1,__exception==null?Task.CompletedTask:Task.FromException(__exception),false).GetAwaiter().GetResult();
            return null;
        } catch(Exception ex) { return ex; }
    }

    static async Task Verify(Attempt a,byte[] bytes,Task original,bool asynchronous)
    {
        Exception? error=null;
        try { await original; } catch(Exception ex) { error=ex; }
        Slot s=a.Slot;
        try {
            for(int pass=0;pass<=(asynchronous?2:1);pass++){
                if(pass>0 && asynchronous) await Task.Delay(pass==1?180:520);
                lock(s) {
                    if(a.Generation!=s.Generation) { if(error!=null) throw error;return; }
                    try {
                        if(s.Journal.Confirm(bytes,a.Ticket)) { Update(s,new(Outcome.None));return; }
                    } catch(Exception ex) { error=ex; }
                    if(asynchronous && pass==0) continue;
                    var result=a.Ticket==null ? new Result(Outcome.None) : s.Journal.Recover(a.Ticket.Id);
                    if(result.State==Outcome.Restored) { Update(s,result);return; }
                    if(result.State==Outcome.Conflict || pass==(asynchronous?2:1)) {
                        string? copy=Rescue(s.Path,bytes);
                        if(result.State==Outcome.None) result=new(Outcome.Waiting,null,"No verified pending record");
                        Update(s,result);
                        Log($"path={s.Path} status={result.State} recovery={copy??"none"} cause={error?.Message ?? result.Reason}");
                        // Native loading can consume the exact durable submission even
                        // while a lock prevents replacing the primary. Other failures
                        // must propagate so the game cannot advertise a successful save.
                        if(nativeReads && result.State==Outcome.Protected) return;
                        throw error ?? new IOException(result.Reason ?? "Checkpoint verification failed");
                    }
                }
            }
        } finally { lock(s) if(a.Generation==s.Generation) s.Writing=false; }
    }
    static string? Rescue(string path,byte[] bytes)
    {
        string digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        foreach(string root in new[]{RuntimeFiles.Cache,RuntimeFiles.Local}) try {
            using var doc=JsonDocument.Parse(bytes);
            long start=doc.RootElement.GetProperty("start_time").GetInt64();
            int act=doc.RootElement.GetProperty("current_act_index").GetInt32();
            int count=doc.RootElement.GetProperty("visited_map_coords").GetArrayLength();
            string dir=Path.Combine(root,"recovery",start.ToString());
            Directory.CreateDirectory(dir);
            string copy=Path.Combine(dir,$"{Path.GetFileNameWithoutExtension(path)}-a{act+1}-n{count}-{digest[..12]}.save");
            if(!File.Exists(copy)) CheckpointFiles.WriteNew(copy,bytes);
            if(File.ReadAllBytes(copy).AsSpan().SequenceEqual(bytes)) return copy;
        } catch(Exception ex) { GD.PushWarning("[Advisor save] recovery copy: "+ex.Message); }
        return null;
    }
}
