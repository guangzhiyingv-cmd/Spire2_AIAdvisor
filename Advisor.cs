using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Debug;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using Sts2Headless;

namespace AlphaDefectAdvisor;

[ModInitializer(nameof(Initialize))]
public static class Advisor
{
    public static void InitializeWorkshop()
    {
        RunSession.WorkshopMultiplayer = true;
        Initialize();
    }

    public static void Initialize()
    {
        RuntimeFiles.Initialize();
#if !STS2_STABLE
        SorrowfulStrikeLocalization.Install();
#endif
        CardPickMenu.Install();
        RewardUpgradePreview.Install();
        BaseLib.Config.ModConfigRegistry.Register("AlphaDefectAdvisor", AdvisorSettings.Open());
        AdvisorSettings.CheckInstalled();
        Callable.From(Attach).CallDeferred();
    }

    static void Attach()
    {
        try {
            var tree = (SceneTree)Engine.GetMainLoop();
            var runtime = RuntimeFiles.Mod;
            var controller = new Controller(tree, runtime);
            tree.ProcessFrame += controller.Update;
            tree.Root.TreeExiting += controller.Close;
            GD.Print("[AlphaDefectAdvisor] Ready · " + runtime);
        } catch (Exception ex) { GD.PushError("[AlphaDefectAdvisor] " + ex); }
    }
}

internal sealed class Controller
{
    readonly AdvisorPanel panel;
    readonly RunSession view = new();
    readonly RunPilot full = new();
    readonly SaveMonitor saves = new();
    readonly CombatPilot pilot = new();
    readonly MapRecommendation mapRecommendation = new();
    MapPoint? lastRoute;
    readonly string runtimeDirectory;
    ClockedWorker worker;
    readonly LiveMetrics metrics = new();
    readonly Window window;
    Key heldHotkey;
    Task<double[]>? pending;
    Task? preparing;
    WorkerModel? preparingModel, failedModel;
    Exception? loadError;
    ulong retryLoadAt;
    sealed record Position(object Run, DecisionKind Kind, string Role, InferenceOptions Options, bool Chinese, byte[] Frame, List<Choice>? Targets)
    {
        public bool Matches(Position? other, bool executing)
        {
            if (other == null || Kind != other.Kind || !ReferenceEquals(Run, other.Run) || Role != other.Role || Options != other.Options ||
                Chinese != other.Chinese || !Frame.AsSpan().SequenceEqual(other.Frame)) return false;
            if (!executing && Kind != DecisionKind.Map) return true;
            if (Targets == null || other.Targets == null || Targets.Count != other.Targets.Count) return false;
            for (int i = 0; i < Targets.Count; i++) {
                var a = Targets[i];
                var b = other.Targets[i];
                if (a.Kind != b.Kind || !ReferenceEquals(a.A, b.A) ||
                    a.Key != b.Key || a.F0 != b.F0 || a.F1 != b.F1 || a.F2 != b.F2 ||
                    a.Kind != ActionKind.SelectCard && a.Kind != ActionKind.EventOption && !ReferenceEquals(a.B, b.B)) return false;
            }
            return true;
        }
    }
    Position? pendingKey, lastKey;
    string lastError = "";
    string lastBest = "", lastOther = "";
    int lastBestIndex;
    bool refreshOnResult;

    ulong next, retryAt;
    int idleInterval = 50;
    object? previousRun;
    static readonly Dictionary<string,int> Formats = new() {
#if !STS2_STABLE
        ["FOOL"]=27,
#endif
        ["IRONCLAD"]=28, ["SILENT"]=23, ["REGENT"]=20, ["DEFECT"]=19, ["NECROBINDER"]=28
    };
    public Controller(SceneTree tree, string runtime)
    {
        window = tree.Root;
        panel = new AdvisorPanel(tree, OnInput);
        window.FocusExited += ReleaseHotkey;
        panel.SetTransparency(AdvisorSettings.Transparency);
        AdvisorSettings.TransparencyChanged += OnTransparencyChanged;
        runtimeDirectory = runtime;
        worker = new ClockedWorker(runtime);
        Vocab.Load(Path.Combine(runtime,"vocab.txt"));
        if (Vocab.Count < 2500) throw new InvalidDataException("AlphaDefect 词表不完整");
        Observation.RouteSummary = true;
        var harmony = new Harmony("local.alphadefect.advisor.preview");
        harmony.CreateClassProcessor(typeof(Screens.ChooseOneSource)).Patch();
#if !STS2_STABLE
        Observation.RawPreview.Install(harmony);
#endif
        Observation.DrawTop.Install(harmony);
    }

    void OnTransparencyChanged(int value) => panel.SetTransparency(value);
    void ReleaseHotkey() => heldHotkey = Key.None;

    void OnInput(InputEvent input)
    {
        if (input is InputEventKey key) {
            // Keep the release and repeat events from reaching native combat bindings,
            // even when the modifiers are released before the main key.
            var physical = key.PhysicalKeycode == Key.None ? key.Keycode : key.PhysicalKeycode;
            if (heldHotkey != Key.None && physical == heldHotkey) {
                if (!key.Pressed) ReleaseHotkey();
                window.SetInputAsHandled();
                return;
            }
            if (CombatBinding.Matches(key, fullRun: true) && !NDevConsole.IsConsoleVisible &&
                window.GuiGetFocusOwner() is not (LineEdit or TextEdit) && AdvisorSettings.EnableAnalysis &&
                NRun.Instance != null && RunSession.TrySoloPlayer(RunSession.State) is { Creature.IsAlive: true }) {
                pilot.Stop();
                full.SetActive(!full.Active);
                panel.SetFullControl(full.Active);
                heldHotkey = physical;
                window.SetInputAsHandled();
                next = 0;
                return;
            }
            if (AdvisorSettings.EnableAnalysis && CombatBinding.Matches(key) &&
                !NDevConsole.IsConsoleVisible && window.GuiGetFocusOwner() is not (LineEdit or TextEdit) &&
                NRun.Instance != null && RunSession.TrySoloPlayer(RunSession.State) is { } player && !full.Active && pilot.Toggle(player)) {
                heldHotkey = physical;
                window.SetInputAsHandled();
            }
        }
        if (input is InputEventMouseButton or InputEventKey { Echo: false } or InputEventJoypadButton) {
            idleInterval = 50;
            next = 0;
        }
    }

    public void Update()
    {
        var state = AdvisorSettings.EnableAnalysis && NRun.Instance != null ? RunSession.State : null;
        var me = RunSession.TryAdvicePlayer(state);
        if (state == null || me == null) {
            if (previousRun != null || pilot.Tracking || full.Active) EndAnalysis();
            return;
        }
        if (!ReferenceEquals(previousRun, state)) {
            if (previousRun != null) EndAnalysis();
            previousRun = state;
            view.Steps = 0;
            next = 0;
            panel.Visible(true);
        }
        if ((full.Active || pilot.Tracking) && RunSession.TrySoloPlayer(state) == null) {
            full.Reset();
            pilot.Reset();
            panel.SetFullControl(false);
        }
        if (full.Active && (me.Creature.IsDead || ActiveScreenContext.Instance.GetCurrentScreen() is NGameOverScreen)) {
            full.Reset();
            pilot.Stop();
            panel.SetFullControl(false);
        }
        if (pilot.Tracking) pilot.Update(me);
        ulong now = Time.GetTicksMsec();
        bool ready = refreshOnResult && (pending is { IsCompleted: true } || preparing is { IsCompleted: true });
        if (now < next && !ready) return;
        if (ready) refreshOnResult = false;
        next = now + (ulong)idleInterval;
        bool measure = AdvisorSettings.ShowPerformance;
        long started = measure ? Stopwatch.GetTimestamp() : 0;
        long allocated = measure ? GC.GetAllocatedBytesForCurrentThread() : 0;
        try {
            panel.SetSaveWarning(saves.Update(state, now));
            bool controlling = full.Active || pilot.Active;
            bool canAct = controlling && full.Ready(full.Active ? panel.ActionInterval : 0);
            panel.SetReviewPause(controlling ? full.Pause : ReviewPause.None);
            string character = me.Character.Id.Entry;
            var options = AdvisorSettings.Options(character);
            // Free gold takes priority even while the model is unavailable. Reuse the
            // normal reward choices so disabled and already claimed buttons stay excluded.
            bool onRewards = ActiveScreenContext.Instance.GetCurrentScreen() is NRewardsScreen;
            Decision? decision = null;
            if (onRewards) {
                decision = Screens.ReadForModel(me, view, options?.Family == "spirenet", full.Active);
                if (decision != null && GoldIndex(decision) is int gold) {
                    mapRecommendation.Clear();
                    string floor = Ui.Chinese ? $"第{state.TotalFloor}层" : $"Floor {state.TotalFloor}";
                    string label = Clean(decision.Choices[gold].Label);
                    panel.Show(floor + " · " + Title(decision.Kind) + CombatHint(decision.Kind),
                        Ui.T($"领取{label}", $"Claim {label}"));
                    if (full.Active && canAct && !full.Navigate()) Apply(me, decision, gold);
                    idleInterval = Math.Min(200, idleInterval + 25);
                    return;
                }
            }
            if (!Formats.TryGetValue(character, out int fmt)) { Wait(Ui.T("此角色暂无论文权重", "No paper checkpoint for this character")); return; }
            if (options == null) {
                Wait(AdvisorSettings.Scanning ? Ui.T("正在检查本地权重…", "Checking local checkpoints…") :
                    Ui.T("请在模组设置中为此角色选择 AlphaDefect，下载对应权重。",
                    "Choose AlphaDefect for this character in mod settings to download its checkpoint."));
                return;
            }
            if (!ModelReady(character, options, now)) return;
            if (full.Active && canAct && full.Navigate()) {
                Wait(Ui.T("正在推进流程", "Advancing"));
                return;
            }
            if (!onRewards) decision = Screens.ReadForModel(me, view, options.Family == "spirenet", full.Active);
            if (decision == null) { Wait(Ui.T("等待可操作的决策界面", "Waiting for a decision")); return; }
            string hint = state.Players.Count > 4 && options.Family == "spirenet"
                ? Ui.T(" · 联机建议（详细信息限本人和3名队友）", " · Co-op (details for you and 3 allies)")
                : CombatHint(decision.Kind);
            string scene = (Ui.Chinese ? $"第{state.TotalFloor}层" : $"Floor {state.TotalFloor}") + " · " + Title(decision.Kind) + " · " + options.DisplayName + hint;
            if (decision.Choices.Count == 1) {
                mapRecommendation.Show(state, decision.Choices[0].Kind == ActionKind.MapMove ? decision.Choices[0].A as MapPoint : null);
                // Its probability under any legal-action softmax is exactly one.
                panel.Show(scene, Clean(decision.Choices[0].Label) + "\n100.0%");
                if (canAct) Apply(me, decision, 0);
                idleInterval = Math.Min(200, idleInterval + 25);
                return;
            }
            byte[] bytes;
            if (options.Family == "spirenet") {
                bytes = SpireNetObservation.Build(view, decision);
            } else {
                Observation.FormatOverride = fmt;
                int battles = state.MapPointHistory.SelectMany(a => a).SelectMany(p => p.Rooms)
                    .Count(r => r.RoomType is RoomType.Monster or RoomType.Elite or RoomType.Boss);
                UiFlows.CombatsWon = Math.Max(0, battles - (CombatManager.Instance.IsInProgress ? 1 : 0));
                bytes = Observation.Build(view, decision, true).Serialize();
            }
            var key = new Position(state, decision.Kind, character, options, Ui.Chinese, bytes,
                full.Active || decision.Kind is DecisionKind.Combat or DecisionKind.CardSelect or DecisionKind.Map ? decision.Choices : null);
            if (pending is { IsCompleted: true }) {
                var task = pending;
                pending = null;
                try {
                    var p = task.GetAwaiter().GetResult();
                    if (key.Matches(pendingKey, pilot.Active || full.Active)) {
                        if (p.Length != decision.Choices.Count || p.Any(v => !double.IsFinite(v))) throw new InvalidDataException("候选数量或分数不匹配");
                        // Physically identical cards may appear as separate actions. Keep the strongest action first.
                        var ranks = p.Select((v,i) => (v, name: Clean(decision.Choices[i].Label))).OrderByDescending(x => x.v)
                            .DistinctBy(x => x.name).Take(3).ToList();
                        lastBestIndex = Array.IndexOf(p, p.Max());
                        lastRoute = null;
                        if (decision.Kind == DecisionKind.Map) {
                            double bestRouteScore = double.NegativeInfinity;
                            for (int i = 0; i < p.Length; i++) {
                                if (decision.Choices[i] is { Kind: ActionKind.MapMove, A: MapPoint route } && p[i] > bestRouteScore) {
                                    lastRoute = route;
                                    bestRouteScore = p[i];
                                }
                            }
                        }
                        lastBest = $"{ranks[0].name}\n{ranks[0].v * 100:0.0}%";
                        lastOther = string.Join("\n", ranks.Skip(1).Select((x,i) => $"{Ui.T("备选","Alt ")}{i+1}  {x.name}   {x.v * 100:0.0}%"));
                        // Retain the objects originally scored, including when the HUD
                        // reused equivalent cards just before control was enabled.
                        lastKey = pendingKey;
                        lastError = "";
                    }
                } catch (Exception ex) {
                    if (key.Matches(pendingKey, pilot.Active || full.Active)) {
                        retryAt = now + 4000;
                        ModelError(new(character, options.Family, options.Model), ex, "infer");
                        return;
                    }
                }
            }
            if (key.Matches(lastKey, pilot.Active || full.Active)) {
                idleInterval = Math.Min(200, idleInterval + 25);
                mapRecommendation.Show(state, decision.Kind == DecisionKind.Map ? lastRoute : null);
                panel.Show(scene,lastBest,lastOther);
                if (canAct) Apply(me, decision, lastBestIndex);
                return;
            }
            idleInterval = 50;
            next = now + 50;
            mapRecommendation.Clear();
            if (now < retryAt && key.Matches(pendingKey, pilot.Active || full.Active)) return;
            if (!panel.Retrying(new(character, options.Family, options.Model)))
                panel.Show(scene, Ui.T("正在计算…", "Computing…"));
            if (pending == null) {
                pendingKey = key;
                refreshOnResult = true;
                if (measure) metrics.Requests++;
                var currentWorker = worker;
                pending = Task.Run(() => currentWorker.Infer(character, bytes, options, measure));
            }
        } catch (Exception ex) { Error(Ui.T("读取当前界面时遇到问题", "Could not read the current screen"),ex); }
        finally {
            if (measure) metrics.Record(started, allocated, worker, panel);
            else metrics.Reset(panel);
        }
    }

    internal static int? GoldIndex(Decision decision)
    {
        if (decision.Kind != DecisionKind.Rewards) return null;
        int index = decision.Choices.FindIndex(c => c.Kind == ActionKind.TakeReward && c.A is GoldReward);
        return index >= 0 ? index : null;
    }

    void Apply(Player player, Decision decision, int index)
    {
        if (full.HasModal) return;
        if (full.Active) {
            full.Apply(player, decision, index, pilot);
        } else if (pilot.Active) {
            ulong before = pilot.Actions;
            pilot.Apply(player, decision, index);
            if (pilot.Actions != before) full.Record();
        }
    }

    bool ModelReady(string character, InferenceOptions options, ulong now)
    {
        var model = new WorkerModel(character, options.Family, options.Model);
        if (preparing is { IsCompleted: true } complete) {
            preparing = null;
            try { complete.GetAwaiter().GetResult(); }
            catch (Exception ex) {
                if (preparingModel == model) {
                    failedModel = model;
                    loadError = ex;
                    retryLoadAt = now + 4000;
                }
            }
        }
        if (preparing == null && worker.ReadyFor(model)) return true;
        mapRecommendation.Clear();
        lastKey = null;
        if (pending is { IsFaulted: true } failed && pendingKey?.Role == character &&
            pendingKey.Options.Family == options.Family && pendingKey.Options.Model == options.Model) {
            loadError = failed.Exception!.InnerException!;
            failedModel = model;
            retryLoadAt = now + 4000;
            pending = null;
            pendingKey = null;
        }
        if (failedModel == model && now < retryLoadAt && loadError != null) {
            ModelError(model, loadError, "prepare");
            return false;
        }
        if (!panel.Retrying(model))
            panel.Show(options.DisplayName, Ui.T("模型加载中", "Loading model…"));
        idleInterval = 50;
        next = now + 50;
        if (preparing == null && pending is not { IsCompleted: false }) {
            if (pending != null) {
                // Its process or selected model changed while that decision was in flight.
                _ = pending.Exception;
                pending = null;
                pendingKey = null;
            }
            failedModel = null;
            loadError = null;
            preparingModel = model;
            var currentWorker = worker;
            preparing = Task.Run(() => currentWorker.Prepare(model, options.Threads));
            refreshOnResult = true;
        }
        return false;
    }

    static string Clean(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\[/?[a-zA-Z_][^\]]*\]", "").Replace("\n", " ");
    static string Title(DecisionKind kind) => kind switch {
        DecisionKind.Map => Ui.T("路线", "Route"), DecisionKind.Combat => Ui.T("战斗", "Combat"), DecisionKind.CardReward => Ui.T("卡牌奖励", "Card reward"),
        DecisionKind.Rewards => Ui.T("奖励", "Rewards"), DecisionKind.Event => Ui.T("事件", "Event"), DecisionKind.RestSite => Ui.T("营火", "Rest site"),
        DecisionKind.Shop => Ui.T("商店", "Shop"), DecisionKind.CardSelect => Ui.T("选牌", "Card selection"), DecisionKind.Bundle => Ui.T("选卡包", "Bundle"),
        DecisionKind.Treasure => Ui.T("宝箱", "Treasure"), DecisionKind.Minigame => Ui.T("占卜", "Divination"), _ => Ui.T("决策", "Decision")
    };
    string CombatHint(DecisionKind kind)
    {
        if (RunSession.TrySoloPlayer(RunSession.State) == null) return Ui.T(" · 联机建议", " · Co-op advice");
        string runKey = CombatBinding.DisplayName(true);
        if (full.Active) return Ui.T($" · {runKey} 停止全程接管", $" · {runKey} stop autopilot");
        if (!pilot.Active && kind == DecisionKind.Map) return Ui.T($" · {runKey} 全程接管", $" · {runKey} autopilot");
        if (!pilot.Active && kind != DecisionKind.Combat) return "";
        string key = CombatBinding.DisplayName(false);
        return pilot.Active ? Ui.T($" · AI 接管中（{key} 取消）", $" · AI control ({key} to stop)") :
            Ui.T($" · {key} 战斗 / {runKey} 全程", $" · {key} combat / {runKey} autopilot");
    }
    void Wait(string text) { mapRecommendation.Clear(); panel.Show(Ui.T("观察中", "Observing") + CombatHint(DecisionKind.Stuck),text); lastKey = null; }
    void ModelError(WorkerModel model, Exception ex, string stage)
    {
        mapRecommendation.Clear();
        lastKey = null;
        if (panel.ShowModelError(model, ex, stage) is { } report && report != lastError) {
            GD.PushWarning("[AlphaDefectAdvisor] " + report);
            lastError = report;
        }
    }
    void Error(string title, Exception ex)
    {
        mapRecommendation.Clear();
        string message = ex.GetBaseException().Message;
        if (message != lastError) GD.PushWarning("[AlphaDefectAdvisor] " + ex);
        lastError = message;
        lastKey = null;
        panel.Show(Ui.T("诊断", "Diagnostics"),title,message);
    }
    void EndAnalysis()
    {
        saves.Reset();
        panel.SetSaveWarning(false);
        mapRecommendation.Clear();
        lastRoute = null;
        panel.Visible(false);
        full.Reset();
        panel.SetFullControl(false);
        pilot.Reset();
        ReleaseHotkey();
        worker.Retire();
        foreach (Task? task in new Task?[] { pending, preparing }) {
            if (task != null) _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }
        worker = new ClockedWorker(runtimeDirectory);
        pending = null; preparing = null; preparingModel = failedModel = null;
        lastKey = pendingKey = null; previousRun = null;
        retryAt = retryLoadAt = 0; loadError = null; lastError = "";
        refreshOnResult = false;
        idleInterval = 50;
        view.Selecting = null; view.SelectedIndices = [];
        RewardsFlow.Pending = null; RewardsFlow.ActiveSet = null; RewardsFlow.ActiveChoice = null;
        metrics.Reset(panel);
    }
    public void Close()
    {
        mapRecommendation.Clear();
        full.Reset();
        panel.SetFullControl(false);
        pilot.Reset();
        AdvisorSettings.TransparencyChanged -= OnTransparencyChanged;
        window.FocusExited -= ReleaseHotkey;
        worker.Close();
    }
}

internal sealed record WorkerModel(string Character, string Family, string Path);

internal sealed class ClockedWorker(string root)
{
    Process? process;
    readonly StringBuilder stderr = new();
    TaskCompletionSource? stderrEnded;
    readonly object gate = new();
    readonly SemaphoreSlim commands = new(1);
    volatile WorkerModel? loaded;
    double firstLoadMs;
    volatile bool closed;
    internal bool ReadyFor(WorkerModel key) => loaded == key;

    public int Threads { get; private set; }
    internal sealed record Cost(double Inference, double Load);
    internal volatile Cost? LastCost;
    internal (int Pid, double CpuMs, long Resident, int Threads)? Sample()
    {
        if (!Monitor.TryEnter(gate)) return null;
        try {
            if (process == null || process.HasExited) return null;
            process.Refresh();
            int threadCount;
            try { threadCount = process.Threads.Count; } catch (NotSupportedException) { threadCount = 0; }
            return (process.Id, process.TotalProcessorTime.TotalMilliseconds, process.WorkingSet64, threadCount);
        } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
        finally { Monitor.Exit(gate); }
    }

    public Process Start()
    {
        if (closed) throw new OperationCanceledException();
        string runtime;
        try { runtime = RuntimeFiles.Ready.GetAwaiter().GetResult(); }
        catch (Exception ex) { throw new ModelFailure("runtime", ex, ""); }
        lock (gate) {
            if (closed) throw new OperationCanceledException();
            if (process == null || process.HasExited) {
                loaded = null;
                process?.Dispose();
                var start = new ProcessStartInfo(RuntimeFiles.PythonExecutable(runtime)) {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
                };
                start.ArgumentList.Add(OperatingSystem.IsMacOS() ? "-IB" : "-B");
                start.ArgumentList.Add("-u");
                start.Environment["PYTHONIOENCODING"] = "utf-8";
                start.StandardErrorEncoding = Encoding.UTF8;
                start.ArgumentList.Add(Path.Combine(root,"worker.py"));
                process = Process.Start(start) ?? throw new IOException("Could not start Python");
                var child = process;
                // Process raises Exited under its own lock. Never acquire gate there:
                // the failure path holds gate while disposing that same process.
                child.Exited += (_,_) => ThreadPool.QueueUserWorkItem(_ => {
                    lock (gate) if (ReferenceEquals(process, child)) loaded = null;
                });
                child.EnableRaisingEvents = true;
                var ended = stderrEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                process.ErrorDataReceived += (_,e) => {
                    if (e.Data == null) { ended.TrySetResult(); return; }
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    lock (stderr) {
                        if (!ReferenceEquals(stderrEnded, ended)) return;
                        stderr.AppendLine(e.Data);
                        if (stderr.Length > 8192) stderr.Remove(0, stderr.Length - 8192);
                    }
                    GD.Print("[AlphaDefect policy] " + e.Data);
                };
                process.BeginErrorReadLine();
            }
            return process;
        }
    }
    async Task<JsonDocument> Exchange(Process child, object request)
    {
        await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        await child.StandardInput.FlushAsync();
        var answer = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90));
        return JsonDocument.Parse(answer ?? throw new EndOfStreamException("Worker exited"));
    }

    async Task EnsureLoaded(Process child, WorkerModel key, int threads)
    {
        if (ReadyFor(key)) return;
        loaded = null;
        using var doc = await Exchange(child, new { op="prepare", character=key.Character, family=key.Family, model=key.Path, threads });
        var reply = doc.RootElement;
        if (reply.TryGetProperty("error", out var error)) throw new InvalidDataException(error.GetString());
        if (!reply.GetProperty("ready").GetBoolean() || reply.GetProperty("character").GetString() != key.Character ||
            reply.GetProperty("family").GetString() != key.Family || reply.GetProperty("model").GetString() != key.Path)
            throw new InvalidDataException("Worker acknowledged a different model");
        firstLoadMs = reply.GetProperty("loadMs").GetDouble();
        lock (gate) {
            if (closed || process != child || child.HasExited) throw new EndOfStreamException("Worker exited during model preparation");
            loaded = key;
        }
    }

    internal Task Prepare(WorkerModel key, int threads) => Request(key, threads, null, false);

    public Task<double[]> Infer(string character, byte[] bytes, InferenceOptions options, bool measure = false) =>
        Request(new(character, options.Family, options.Model), options.Threads, bytes, measure);

    async Task<double[]> Request(WorkerModel key, int threads, byte[]? bytes, bool measure)
    {
        await commands.WaitAsync();
        Process? child = null;
        string stage = "start";
        lock (stderr) stderr.Clear();
        try {
            child = Start();
            stage = "prepare";
            await EnsureLoaded(child, key, threads);
            if (bytes == null) return [];
            stage = "infer";
            using var doc = await Exchange(child, new { op="infer", character=key.Character, frame=bytes, family=key.Family, model=key.Path, threads, measure });
            if (doc.RootElement.TryGetProperty("error",out var err)) throw new InvalidDataException(err.GetString());
            Threads=doc.RootElement.GetProperty("threads").GetInt32();
            LastCost = measure ? new(doc.RootElement.GetProperty("inferMs").GetDouble(), firstLoadMs) : null;
            firstLoadMs = 0;
            return doc.RootElement.GetProperty("p").Deserialize<double[]>()!;
        } catch (Exception ex) {
            // stdout can close before the last Python traceback arrives on stderr.
            if (child != null && stderrEnded is { } ended)
                await Task.WhenAny(ended.Task, Task.Delay(300)).ConfigureAwait(false);
            string detail;
            lock (gate) {
                lock (stderr) { detail = stderr.ToString(); stderrEnded = null; }
                if (child != null && process == child) {
                    if (child.HasExited) detail += $"\nExit code 0x{child.ExitCode:X8}";
                    Stop();
                }
            }
            if (closed || ex is ModelFailure) throw;
            throw new ModelFailure(stage, ex, detail);
        } finally { commands.Release(); }
    }

    void Stop()
    {
        loaded = null;
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
        process.Dispose();
        process = null;
    }
    // Called from the game frame when leaving a run. Process.Start and process
    // teardown can block on the OS. Neither belongs on the path back to the menu.
    public void Retire()
    {
        closed = true;
        _ = Task.Run(() => {
            try { Close(); }
            catch (Exception ex) { GD.PushWarning("[AlphaDefectAdvisor] Worker cleanup: " + ex.Message); }
        });
    }

    public void Close()
    {
        closed = true;
        lock (gate) Stop();
    }
}
