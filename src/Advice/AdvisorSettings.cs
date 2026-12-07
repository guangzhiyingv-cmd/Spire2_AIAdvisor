using BaseLib.Config;
using Godot;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Localization;

namespace AlphaDefectAdvisor;

internal sealed record InferenceOptions(int Threads, string Family, string Model)
{
    public string DisplayName => Family == "spirenet" ? "SpireNet v2.2" : "AlphaDefect";
}
internal static class Ui
{
    public static bool Chinese => LocManager.Instance?.Language is "zhs" or "zht";
    public static string T(string zh, string en) => Chinese ? zh : en;
}

internal sealed partial class AdvisorSettings : SimpleModConfig
{
    static int transparency = 20;
    internal static event Action<int>? TransparencyChanged;
    public static bool EnableAnalysis { get; set; } = true;
#if !STS2_STABLE
    public static bool EnableTeammateSpireNet { get; set; } = true;
#endif
    public static bool ShowWinEstimate { get; set; } = true;
    public static bool ShowEnemyHighlight { get; set; } = true;
    public static bool ShowCardHighlight { get; set; } = true;
    public static bool ShowOptionHighlight { get; set; } = true;
    public static bool EnableReview { get; set; } = true;
    public static bool AutoCombatGold { get; set; } = true;
    public static bool AutoCombatRelics { get; set; } = true;
    static int combatHotkey = CombatBinding.DefaultKey;
    [ConfigHideInUI] public static int CombatHotkey {
        get => combatHotkey;
        set => combatHotkey = CombatBinding.IsValid(value) ? value : CombatBinding.DefaultKey;
    }
    static int fullRunHotkey = CombatBinding.DefaultFullKey;
    [ConfigHideInUI] public static int FullRunHotkey {
        get => fullRunHotkey != CombatHotkey ? fullRunHotkey :
            CombatHotkey == CombatBinding.DefaultFullKey ? CombatBinding.DefaultKey : CombatBinding.DefaultFullKey;
        set => fullRunHotkey = CombatBinding.IsValid(value) ? value : CombatBinding.DefaultFullKey;
    }
    [ConfigSlider(0, 100, 1, Format = "{0}%")]
    public static int Transparency {
        get => transparency;
        set { transparency = Math.Clamp(value, 0, 100); TransparencyChanged?.Invoke(transparency); }
    }
    [ConfigSlider(0, 32, 1)] public static int Threads { get; set; }
    public static bool ShowPerformance { get; set; }
    static MegaRichTextLabel TextBlock(string text, int size)
    {
        var label = CreateRawLabelControl(text, size);
        label.FitContent = true;
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        label.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        return label;
    }

    public override void SetupConfigUI(Control container)
    {
        GenerateOptionsForAllProperties(container);
        AddHotkey(container, fullRun: false);
        AddHotkey(container, fullRun: true);
        AddCharacterModels(container);

        container.AddChild(CreateSectionHeader("Benchmarks", false, false));
        var run = CreateButton("TestPositions", "RunTest", Performance.Run);
        container.AddChild(run);
        var caption = TextBlock("", 20);
        caption.BbcodeEnabled = false;
        caption.MouseFilter = Control.MouseFilterEnum.Pass;
        caption.TooltipText = Ui.T("测试使用当前模型的铁甲战士权重。", "Uses the active model's Ironclad checkpoint.");
        container.AddChild(caption);
        var report = new VBoxContainer { Name="PerformanceTable" };
        report.AddThemeConstantOverride("separation", 0);
        container.AddChild(report);
        var note = TextBlock(Ui.T(
            "每个局面预热 4 次，测量 40 次。往返时间包含进程通信。",
            "Each position runs 4 warmups and 40 measurements. Round trips include communication with the worker."), 19);
        note.Modulate = new Color("bdb7ac");
        container.AddChild(note);

        void UpdateReport() {
            foreach (var child in report.GetChildren()) {
                report.RemoveChild(child);
                child.QueueFree();
            }
            var results = Performance.Results;
            string model = results.Count>0 || Performance.Running ? Performance.ModelName : SelectedFamily("IRONCLAD") == "alphadefect" ? "AlphaDefect" : "SpireNet v2.2";
            caption.Text = Performance.Status.Length>0 ? Performance.Status :
                Ui.T("铁甲战士模型　","Ironclad model   ") + model + "    CPU";
            if (Performance.Failure is {} error) {
                var buttons=new HBoxContainer();
                var copy=new Button { Text=Ui.T("复制报错信息","Copy error") };
                var toggle=new Button { Text=Ui.T("完整报错","Full error") };
                var details=TextBlock("",18);
                details.BbcodeEnabled=false;
                details.Text=error.Original;
                details.Visible=error.NeedsFeedback;
                if (details.Visible) toggle.Text=Ui.T("收起详情","Hide details");
                copy.Pressed+=()=>{
                    try {
                        DisplayServer.ClipboardSet(error.Report);
                        if (DisplayServer.ClipboardGet().ReplaceLineEndings()==error.Report.ReplaceLineEndings()) {
                            copy.Text=Ui.T("已复制","Copied");
                            return;
                        }
                    } catch (Exception) { }
                    copy.Text=Ui.T("请展开详情","Open details");
                };
                toggle.Pressed+=()=>{
                    details.Visible=!details.Visible;
                    toggle.Text=details.Visible ? Ui.T("收起详情","Hide details") : Ui.T("完整报错","Full error");
                };
                buttons.AddChild(copy);
                buttons.AddChild(toggle);
                report.AddChild(buttons);
                report.AddChild(details);
            }
            int stripe = 0;
            void Row(string name, string[] values, bool header=false, bool highlight=false) {
                var band = new PanelContainer { MouseFilter=Control.MouseFilterEnum.Ignore };
                var skin = new StyleBoxFlat {
                    BgColor = header ? new Color("51665e70") : stripe++ % 2 == 0 ? new Color("8b9d9820") : Colors.Transparent,
                    ContentMarginLeft=14, ContentMarginRight=14, ContentMarginTop=3, ContentMarginBottom=3
                };
                band.AddThemeStyleboxOverride("panel",skin);
                report.AddChild(band);
                var line = new HBoxContainer();
                band.AddChild(line);
                string tint = header || highlight ? "#f4d796" : "#e5e5de";
                var label = TextBlock($"[color={tint}]{name}[/color]",21);
                label.SizeFlagsStretchRatio=2.1f;
                line.AddChild(label);
                foreach(string value in values) {
                    var cell=TextBlock($"[center][color={tint}]{value}[/color][/center]",21);
                    line.AddChild(cell);
                }
            }
            void Values(string zh, string en, Func<Performance.Measurement,string> read, bool highlight=false) =>
                Row(Ui.T(zh,en), results.Select(read).ToArray(),highlight:highlight);
            Row(Ui.T("耗时（毫秒）","Latency (ms)"), Ui.Chinese ? ["战斗","地图","商店","选牌"] : ["Combat","Map","Shop","Card pick"],header:true);
            if (results.Count>0)
                Values("本机往返中位数","Round trip (median)",m=>m.Median.ToString("F1"),true);
            if (results.Count>0) {
                Values("本机往返 P95","Round trip (P95)",m=>m.P95.ToString("F1"));
                Values("其中推理中位数","Inference (median)",m=>m.ModelMedian.ToString("F1"));
                Row(Ui.T("推理进程开销","Worker resources"),Ui.Chinese ? ["战斗","地图","商店","选牌"] : ["Combat","Map","Shop","Card pick"],header:true);
                Values("CPU 时间（ms/次）","CPU time (ms/call)",m=>m.Cpu.ToString("F1"));
                Values("常驻内存（MiB）","Resident RAM (MiB)",m=>m.Memory.ToString());
                Values("计算线程数","Compute threads",m=>m.ComputeThreads.ToString());
                Values("进程总线程数","Total threads",m=>m.ProcessThreads.ToString());
            }
            if (run.SettingControl is BaseLib.Config.UI.NConfigButton button) {
                if (Performance.Running) button.Disable(); else button.Enable();
            }
        }
        Performance.Updated+=UpdateReport;
        OnConfigReloaded+=UpdateReport;
        report.TreeExiting+=()=>{ Performance.Updated-=UpdateReport; OnConfigReloaded-=UpdateReport; };
        UpdateReport();
        var history = new Button { Text=Ui.T("最近报错","Recent errors") };
        var historyBox = new VBoxContainer { Visible=false };
        container.AddChild(history);
        container.AddChild(historyBox);
        history.Pressed+=()=>{
            historyBox.Visible=!historyBox.Visible;
            if (!historyBox.Visible) return;
            foreach (var child in historyBox.GetChildren()) { historyBox.RemoveChild(child); child.QueueFree(); }
            var reports=RecentErrors.Read();
            historyBox.AddChild(TextBlock(reports.Length==0 ? Ui.T("本次启动暂无记录","No errors this session") :
                Ui.T("保留本次启动最近八条记录。复制时会尝试隐藏个人路径，分享前请核对。",
                     "The last eight errors from this session are kept. Personal paths are masked where possible when copying. Review before sharing."),18));
            foreach (var entry in reports) {
                string original=entry.Original;
                var box=new VBoxContainer();
                var title=TextBlock("",19);
                title.BbcodeEnabled=false;
                title.Text=(entry.NeedsFeedback ? Ui.T("需要反馈","Please report") : Ui.T("处理建议","Suggested action"))+"  "+entry.Summary;
                var row=new HBoxContainer();
                var toggle=new Button {Text=Ui.T("完整报错","Full error")};
                var copy=new Button {Text=Ui.T("复制报错信息","Copy error")};
                var detail=TextBlock("",18);
                detail.BbcodeEnabled=false;
                detail.Visible=entry.NeedsFeedback;
                if(detail.Visible) {
                    detail.Text=original;
                    toggle.Text=Ui.T("收起详情","Hide details");
                }
                toggle.Pressed+=()=>{
                    detail.Visible=!detail.Visible;
                    detail.Text=detail.Visible ? original : "";
                    toggle.Text=detail.Visible ? Ui.T("收起详情","Hide details") : Ui.T("完整报错","Full error");
                };
                copy.Pressed+=()=>{
                    try {
                        string text=ModelDiagnostic.Redact(original);
                        DisplayServer.ClipboardSet(text);
                        if (DisplayServer.ClipboardGet().ReplaceLineEndings()==text.ReplaceLineEndings()) {
                            copy.Text=Ui.T("已复制","Copied");
                            return;
                        }
                    } catch(Exception) { }
                    copy.Text=Ui.T("请展开详情","Open details");
                };
                row.AddChild(toggle);row.AddChild(copy);
                box.AddChild(title);box.AddChild(row);box.AddChild(detail);
                historyBox.AddChild(box);
            }
        };
        AddRestoreDefaultsButton(container);
        foreach (var button in container.FindChildren("*", "Control", true, false).OfType<BaseLib.Config.UI.NConfigButton>()) {
            var label = button.GetNode<Label>("Label");
            label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        }
        SetupFocusNeighbors(container);
    }
}
