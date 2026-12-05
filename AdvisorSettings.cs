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
        AddRestoreDefaultsButton(container);
        foreach (var button in container.FindChildren("*", "Control", true, false).OfType<BaseLib.Config.UI.NConfigButton>()) {
            var label = button.GetNode<Label>("Label");
            label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        }
        SetupFocusNeighbors(container);
    }
}
