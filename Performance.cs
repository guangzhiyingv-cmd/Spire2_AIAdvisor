using System.Diagnostics;
using Godot;
namespace AlphaDefectAdvisor;

internal static class Performance
{
    internal static bool Running { get; private set; }
    internal static string Status { get; private set; } = "";
    internal static ModelDiagnostic? Failure { get; private set; }
    internal sealed record Measurement(double Median, double P95, double ModelMedian, double Cpu, long Memory, int ComputeThreads, int ProcessThreads);
    internal static IReadOnlyList<Measurement> Results { get; private set; } = [];
    internal static string ModelName { get; private set; } = "";
    internal static event Action? Updated;
    internal static void Run()
    {
        if (Running) return;
        Failure=null;
        var options=AdvisorSettings.Options("IRONCLAD");
        if (options == null) {
            Results = [];
            Status = Ui.T("请在模组设置中为铁甲战士选择 AlphaDefect，下载对应权重。","Select AlphaDefect for Ironclad in mod settings to download its checkpoint.");
            Updated?.Invoke();
            return;
        }
        bool zh=Ui.Chinese;
        string game=MegaCrit.Sts2.Core.Debug.ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? "?";
        string mod=AdvisorPanel.ModVersion.Value;
        ModelName=options.DisplayName + (options.Model.Length > 0 ? " · " + Path.GetFileName(options.Model) : "");
        Results=[];
        Running=true;
        Status=Ui.T("正在预热并测试四组局面…","Warming up and benchmarking four positions…");
        Updated?.Invoke();
        _=Task.Run(()=> {
            string result;
            ModelDiagnostic? failure=null;
            var measurements=new List<Measurement>();
            var worker=new ClockedWorker(RuntimeFiles.Mod);
            try {
                var rows=new List<string>{ $"CPU  Ironclad  {ModelName}", "Scene\tRound trip p50 (ms)\tp95 (ms)\tInference p50 (ms)\tCPU (ms/op)\tRAM (MiB)\tCompute threads\tProcess threads" };
                string probeRoot = options.Family == "spirenet" ? Path.Combine(RuntimeFiles.Mod, "spirenet") : RuntimeFiles.Mod;
                foreach(var (scene,title) in new[]{("COMBAT","战斗"),("MAP","地图"),("SHOP","商店"),("CARD_REWARD","选牌")}) {
                    var frame=File.ReadAllBytes(Path.Combine(probeRoot,"probes",scene+".frame"));
                    for(int i=0;i<4;i++)worker.Infer("IRONCLAD",frame,options).GetAwaiter().GetResult();
                    var p=worker.Start();
                    var cpu=p.TotalProcessorTime;
                    List<double> times=[];
                    List<double> modelTimes=[];
                    for(int i=0;i<40;i++) {
                        var timer=Stopwatch.StartNew();
                        worker.Infer("IRONCLAD",frame,options,true).GetAwaiter().GetResult();
                        times.Add(timer.Elapsed.TotalMilliseconds);
                        modelTimes.Add(worker.LastCost!.Inference);
                    }
                    p.Refresh(); times.Sort(); modelTimes.Sort();
                    var m=new Measurement((times[19]+times[20])/2,times[37],(modelTimes[19]+modelTimes[20])/2,(p.TotalProcessorTime-cpu).TotalMilliseconds/40,p.WorkingSet64>>20,worker.Threads,p.Threads.Count);
                    measurements.Add(m);
                    rows.Add($"{(zh?title:scene)}\t{m.Median:F1}\t{m.P95:F1}\t{m.ModelMedian:F1}\t{m.Cpu:F1}\t{m.Memory}\t{m.ComputeThreads}\t{m.ProcessThreads}");
                }
                File.WriteAllLines(Path.Combine(RuntimeFiles.Cache,"benchmark.txt"),rows);
                result="";
            } catch(Exception ex){
                failure=ModelDiagnostic.Create(ex,"benchmark","IRONCLAD",options.Family,game,mod,zh);
                RecentErrors.Remember(failure);
                result=(failure.NeedsFeedback ? (zh?"需要反馈  ":"Please report  ") : (zh?"需要操作  ":"Action needed  "))+failure.Problem+
                    "\n"+failure.Remedy;
                measurements.Clear();
            }
            finally{worker.Close();}
            Callable.From(()=>{Running=false;Failure=failure;Status=result;Results=measurements;Updated?.Invoke();}).CallDeferred();
        });
    }
}
