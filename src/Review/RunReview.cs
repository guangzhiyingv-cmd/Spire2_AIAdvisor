using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;
using Sts2Headless;

namespace AlphaDefectAdvisor;

internal record ReviewOption(string Name, double Score);
internal record ReviewRow(int Act, int Floor, string Group, string Topic, string Model, bool Auto,
    int Selected, ReviewOption[] Options, double? Win)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Scored => Selected >= 0 && Selected < Options.Length && Options.Length > 1 && Options.All(o=>o.Score>=0);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Match => Scored && Options.Max(o=>o.Score)-Options[Selected].Score <= 0.000001;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Counted => Scored && !Auto;
}

internal static class RunReview
{
    internal static readonly string[] Groups = ["cards","ancient","map","event","rest"];
    static readonly FieldInfo? Start = AccessTools.Field(typeof(RunManager), "_startTime");
    static readonly FieldInfo? Event = AccessTools.Field(typeof(NEventRoom), "_event");
    sealed record Snapshot(object Screen, RunState Run, int Floor, string Model, Choice[] Actions, double[] Scores, double? Win);
    static Snapshot? current;
    internal static bool Driving;
    static string? lastWarning;
    static void Guard(Action work)
    {
        try { work(); }
        catch (Exception ex) {
            if (lastWarning != ex.Message) RecentErrors.Record("AI评价报告","检查本地磁盘空间，保留原报告，重新打开历史记录。",ex);
            lastWarning = ex.Message;
        }
    }

    public static void Reset() => current = null;
    public static void Observe(RunState run, Decision decision, string model, double[] scores, double? win)
    {
        if (!AdvisorSettings.EnableReview || RunSession.TrySoloPlayer(run)==null) { current=null; return; }
        if (decision.Kind is not (DecisionKind.CardReward or DecisionKind.Map or DecisionKind.Event or DecisionKind.RestSite)) return;
        if (ActiveScreenContext.Instance.GetCurrentScreen() is {} screen && scores.Length==decision.Choices.Count)
            current = new(screen,run,run.TotalFloor,model,decision.Choices.ToArray(),scores,win);
    }

    // Only the run identity is hashed. No game save, deck, Steam name or RNG state is written.
    static string FileFor(long start,string seed,ulong player)
    {
        string key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{start}/{seed}/{player}")));
        return Path.Combine(OS.GetUserDataDir(),"SpireCoach","reviews-v1",key+".jsonl");
    }
    static (long start,string seed,ulong player)? lastRun;
    public static void StartRun(RunState run, ulong player)
    {
        pendingRest=null;
        current=null;
        lastRun = RunSession.TrySoloPlayer(run)!=null && Start?.GetValue(RunManager.Instance) is long start ? (start,run.Rng.StringSeed,player) : null;
    }

    public static List<ReviewRow> Read(RunHistory? history, bool ending, out string issue)
    {
        issue="";
        var rows=new List<ReviewRow>();
        if (history is { Players.Count: >1 } || (!ending && history?.Players.Count!=1)) return rows;
        var id=ending ? lastRun : null;
        long start=history?.StartTime ?? 0;
        if (start<=0 && id!=null) start=id.Value.start;
        string seed=string.IsNullOrEmpty(history?.Seed) ? id?.seed ?? "" : history.Seed;
        if (ending && history is { StartTime:>0 } && id!=null && (id.Value.start!=start || id.Value.seed!=seed)) return rows;
        ulong? who=history?.Players.FirstOrDefault()?.Id ??
            (id?.start==start && id?.seed==seed ? id?.player : null);
        if (start<=0 || who==null) return rows;
        try {
            string path=FileFor(start,seed,who.Value);
            if (!File.Exists(path)) return rows;
            foreach (string line in File.ReadLines(path)) {
                try {
                    var row=JsonSerializer.Deserialize<ReviewRow>(line);
                    if (row?.Options==null || row.Selected<0 || row.Selected>=row.Options.Length ||
                        !Groups.Contains(row.Group) || row.Act<1 || row.Options.Any(o=>o==null || o.Name==null || !double.IsFinite(o.Score) || o.Score>1.000001)) throw new JsonException();
                    // Keep only the final route choice at a revisited fork.
                    if (row.Group=="map") rows.RemoveAll(r=>r.Group=="map" && r.Act==row.Act && r.Floor==row.Floor);
                    rows.Add(row);
                } catch(JsonException ex) {
                    if (issue.Length==0) RecentErrors.Record("AI评价报告","已跳过损坏条目，保留其余记录。请保留原报告用于排查。",ex);
                    issue=Ui.T("已跳过损坏条目。详情见设置中的「最近报错」。","Skipped damaged entries. See Recent errors in settings.");
                }
            }
        } catch(Exception ex) {
            issue=Ui.T("读取本地报告失败。请查看设置中的「最近报错」。","Could not read local report. See Recent errors in settings.");
            RecentErrors.Record("AI评价报告","请保留报告文件，检查文件占用和磁盘状态后重新打开。",ex);
        }
        return rows;
    }

    static bool InGroup(string group,Choice c) => group switch {
        "cards"=>c.Kind is ActionKind.PickCardReward or ActionKind.CardRewardAlt,
        "map"=>c.Kind==ActionKind.MapMove,
        "rest"=>c.Kind is ActionKind.RestOption or ActionKind.Leave,
        _=>c.Kind==ActionKind.EventOption && c.A is EventOption { IsProceed:false }
    };

    static void Record(object screen,string group,object? chosen,string label,string? alt=null,string topic="")
    {
        if (!AdvisorSettings.EnableReview) { current=null; pendingRest=null; return; }
        var run=RunSession.State;
        var me=RunSession.TrySoloPlayer(run);
        if (me==null || Start?.GetValue(RunManager.Instance) is not long start || start<=0) return;
        var snap=current;
        current=null;
        var options=new List<ReviewOption>();
        int selected=-1;
        if (snap!=null && ReferenceEquals(screen,snap.Screen) && ReferenceEquals(run,snap.Run) && run.TotalFloor==snap.Floor) {
            for(int i=0;i<snap.Actions.Length;i++) {
                var action=snap.Actions[i];
                if (!InGroup(group,action)) continue;
                if (alt!=null ? action.Kind==ActionKind.CardRewardAlt && action.Key==alt : ReferenceEquals(action.A,chosen))
                    selected=options.Count;
                string name=Controller.Clean(action.Label);
                if(group=="map") name=name.Replace("可选路线从左数第","左起第");
                options.Add(new(name,snap.Scores[i]));
            }
        }
        if (selected<0) { options=[new(Controller.Clean(label),-1)]; selected=0; snap=null; }
        var row=new ReviewRow(run.CurrentActIndex+1,run.TotalFloor,group,Controller.Clean(topic),snap?.Model ?? "",
            Driving,selected,options.ToArray(),snap?.Win);
        lastRun=(start,run.Rng.StringSeed,me.NetId);
        string path=FileFor(start,run.Rng.StringSeed,me.NetId);
        if (chosen is RestSiteOption rest) {
            // The player may cancel the smith selection. Wait for the game to confirm success.
            pendingRest=(rest,path,row);
            return;
        }
        Append(path,row);
    }

    static (RestSiteOption option,string path,ReviewRow row)? pendingRest;
    static void RestConfirmed(RestSiteOption __0) => Guard(()=>{
        if(pendingRest is not {} saved || !ReferenceEquals(saved.option,__0)) return;
        pendingRest=null;
        if(AdvisorSettings.EnableReview && RunSession.TrySoloPlayer(RunSession.State)!=null) Append(saved.path,saved.row);
    });

    static void Append(string path,ReviewRow row)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // One small append per submitted macro decision. A truncated last line cannot erase earlier floors.
        using var file=new FileStream(path,FileMode.OpenOrCreate,System.IO.FileAccess.ReadWrite,FileShare.Read);
        if(file.Length>0){
            file.Seek(-1,SeekOrigin.End);
            if(file.ReadByte()!=10) file.WriteByte(10);
        }
        JsonSerializer.Serialize(file,row);
        file.WriteByte(10);
    }

    static void Card(NCardRewardSelectionScreen __instance,NCardHolder __0) =>
        Guard(()=>{if (__0.CardModel is {} card) Record(__instance,"cards",card,card.Title);});
    static void Alternative(NCardRewardSelectionScreen __instance,int __0) => Guard(()=>{
        var alt=__instance._extraOptions[__0];
        Record(__instance,"cards",null,alt.Title.GetFormattedText(),Vocab.Alt(alt.OptionId));
    });
    static void EventChoice(NEventRoom __instance,EventOption __0) => Guard(()=>{
        if (__0.IsLocked || __0.IsProceed) return;
        var e=Event?.GetValue(__instance) as EventModel;
        Record(__instance,e is AncientEventModel ? "ancient":"event",__0,__0.Title.GetFormattedText(),topic:e?.Title.GetFormattedText() ?? "");
    });
    static void Route(NMapScreen __instance,NMapPoint __0) =>
        Guard(()=>Record(__instance,"map",__0.Point,__0.Point.PointType.ToString()));
    static void Rest(RestSiteOption __0) => Guard(()=>{
        if (ActiveScreenContext.Instance.GetCurrentScreen() is {} screen) Record(screen,"rest",__0,__0.Title.GetFormattedText());
    });
    static void History(NRunHistory __instance,RunHistory __0) => Guard(()=>
        ReportPanel.Attach(__instance,__0,false,__0.Players.Count==1));

    static void Ending(NGameOverScreen __instance) => Guard(()=>{
        var history=AccessTools.Field(typeof(NGameOverScreen),"_history")?.GetValue(__instance) as RunHistory;
        bool solo=RunManager.Instance.NetService?.Type==NetGameType.Singleplayer;
        ReportPanel.Attach(__instance,history,true,solo && history is not { Players.Count: >1 });
    });
    internal static void Install(Harmony h)
    {
        void Patch(Type type,string method,string callback,bool after=false) => Guard(()=>{
            var hook=new HarmonyMethod(typeof(RunReview),callback);
            h.Patch(AccessTools.Method(type,method),prefix:after?null:hook,postfix:after?hook:null);
        });
        Patch(typeof(NCardRewardSelectionScreen),"SelectCard",nameof(Card));
        Patch(typeof(NCardRewardSelectionScreen),"OnAlternateRewardSelected",nameof(Alternative));
        Patch(typeof(NEventRoom),"OptionButtonClicked",nameof(EventChoice));
        Patch(typeof(NMapScreen),"OnMapPointSelectedLocally",nameof(Route));
        Patch(typeof(NRestSiteButton),"SelectOption",nameof(Rest));
        Patch(typeof(NRestSiteRoom),"AfterSelectingOption",nameof(RestConfirmed));
        Patch(typeof(NRunHistory),"DisplayRun",nameof(History),true);
        Patch(typeof(NGameOverScreen),"_Ready",nameof(Ending),true);
    }
}
