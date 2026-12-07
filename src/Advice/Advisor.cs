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
    public static void InitializeWorkshop() => Initialize();

    public static void Initialize()
    {
        RuntimeFiles.Initialize();
        BaseLib.Config.ModConfigRegistry.Register("AlphaDefectAdvisor", AdvisorSettings.Open());
        CheckpointRepair.Install(new Harmony("local.alphadefect.checkpoints"));
#if !STS2_STABLE
        Optional("card localization", SorrowfulStrikeLocalization.Install);
#endif
        Optional("review", () => RunReview.Install(new Harmony("local.alphadefect.review")));
        Optional("card statistics", CardPickMenu.Install);
        Optional("reward preview", RewardUpgradePreview.Install);
        Optional("optional models", AdvisorSettings.CheckInstalled);
        Callable.From(Attach).CallDeferred();
    }

    static void Optional(string feature, Action install)
    {
        try { install(); }
        catch (Exception ex) { RecentErrors.Record(feature,"可选功能初始化失败。请核对游戏分支、BaseLib 版本和重复安装，重启游戏。",ex); }
    }

    static void Attach()
    {
        try {
            var tree = (SceneTree)Engine.GetMainLoop();
            var runtime = RuntimeFiles.Mod;
#if !STS2_STABLE
            Optional("Co-op Bots integration", () => CoopBotIntegration.Install(tree, runtime));
#endif
            var controller = new Controller(tree, runtime);
            tree.ProcessFrame += controller.Update;
            tree.Root.TreeExiting += controller.Close;
            GD.Print("[AlphaDefectAdvisor] Ready · " + runtime);
        } catch (Exception ex) {
            RecentErrors.Record("AI 面板启动","请核对游戏和模组版本，运行对应的安装器后重启。",ex);
            if (DisplayServer.GetName()!="headless") OS.Alert("AI 面板启动失败。请核对安装版本。若仍失败，请反馈设置中的「最近报错」或 logs/godot.log。\n"+ex,"AI决策学习");
        }
    }
}

internal sealed record Prediction(double[] Scores, double? Win);

internal sealed class Controller
{
    readonly AdvisorPanel panel;
    readonly RunSession view = new();
    readonly RunPilot full = new();
    readonly SaveMonitor saves = new();
    readonly RewardCheckpoint beforeRewards = new();
    readonly CombatPilot pilot = new();
    readonly MapRecommendation mapRecommendation = new();
    MapPoint? lastRoute;
    readonly string runtimeDirectory;
    ClockedWorker worker;
    readonly LiveMetrics metrics = new();
    readonly Window window;
    Key heldHotkey;
    readonly WinIndicator indicator = new();
    readonly RecommendationVisuals visuals = new();
    double? lastWin, displayedWin;
    WorkerModel? displayedModel;
    double[] lastScores = [];
    Task<Prediction>? pending;
    Task? preparing;
    WorkerModel? preparingModel, failedModel;
    Exception? loadError;
    ulong retryLoadAt;
    sealed record Position(object Run, DecisionKind Kind, string Role, InferenceOptions Options, bool Chinese, byte[] Frame, List<Choice>? Targets, Screens.SelectionState? Selection)
    {
        public bool Matches(Position? other, bool executing)
        {
            if (other == null || Kind != other.Kind || !ReferenceEquals(Run, other.Run) || Role != other.Role || Options != other.Options ||
                Chinese != other.Chinese || !Frame.AsSpan().SequenceEqual(other.Frame)) return false;
            if (Kind == DecisionKind.CardSelect && Selection?.Matches(other.Selection) != true) return false;
            if (!executing && Kind is not (DecisionKind.Map or DecisionKind.CardSelect)) return true;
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
    Screens.SelectionState? previousSelection;
    ulong selectionUnstableSince;
    string lastError = "";
    string lastBest = "", lastOther = "";
    int lastBestIndex;
    bool refreshOnResult;

    ulong next, retryAt;
    int idleInterval = 50;
    object? previousRun;
    bool? showingAdvice;
    bool showingWin;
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
        try { harmony.CreateClassProcessor(typeof(Screens.SelectionSource)).Patch(); }
        catch (Exception ex) { GD.PushWarning("[Advisor] Selection source unavailable: " + ex); }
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

    ulong nextSaveCheck;
    bool unsafeSave;
    MegaCrit.Sts2.Core.Runs.RunState? monitoredRun;

    public void Update()
    {
        var run = NRun.Instance != null ? RunSession.State : null;
        CheckpointRepair.Tick();
        visuals.UpdateRates(run);
        bool live = AdvisorSettings.EnableAnalysis;
        bool showWin = live && AdvisorSettings.ShowWinEstimate;
        if (showWin != showingWin) {
            showingWin = showWin;
            indicator.Show(showWin && ReferenceEquals(previousRun,run) ? displayedWin : null);
            next = 0;
        }
        ulong now = Time.GetTicksMsec();
        if (!ReferenceEquals(run,monitoredRun) || now>=nextSaveCheck) {
            monitoredRun=run;
            nextSaveCheck=now+180;
            if(run==null) saves.Reset();
            unsafeSave=run!=null && saves.Update(run,now);
        }
        panel.SetIndependentSaveWarning(unsafeSave
            ? (!live ? saves.Detail ?? Ui.T("存档进度尚未确认，请暂停推进。","Save not confirmed. Pause here.") : null)
            : CheckpointRepair.RecoveryNotice, !unsafeSave);
        bool reviewOnly = !live && AdvisorSettings.EnableReview && RunSession.TrySoloPlayer(run) != null;
        var state = run != null && (live || reviewOnly) && ActiveScreenContext.Instance.GetCurrentScreen() is not NGameOverScreen ? run : null;
        var me = RunSession.TryAdvicePlayer(state);
        if (state == null || me == null) {
            if (previousRun != null || pilot.Tracking || full.Active) EndAnalysis();
            return;
        }
        if (!ReferenceEquals(previousRun, state)) {
            if (previousRun != null) EndAnalysis();
            previousRun = state;
            RunReview.StartRun(state,me.NetId);
            view.Steps = 0;
            next = 0;
            showingAdvice = null;
        }
        if (showingAdvice != live) {
            showingAdvice = live;
            panel.Visible(live);
            next = 0;
            if (!live) {
                full.Reset();
                pilot.Reset();
                panel.SetFullControl(false);
                ReleaseHotkey();
                mapRecommendation.Clear();
                indicator.Show(null);
                visuals.ClearAdvice();
            }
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
        bool ready = refreshOnResult && (pending is { IsCompleted: true } || preparing is { IsCompleted: true });
        if (now < next && !ready) return;
        if (ready) refreshOnResult = false;
        next = now + (ulong)idleInterval;
        bool measure = live && AdvisorSettings.ShowPerformance;
        long started = measure ? Stopwatch.GetTimestamp() : 0;
        long allocated = measure ? GC.GetAllocatedBytesForCurrentThread() : 0;
        RunReview.Reset();
        Choice? highlight = null;
        bool staleSelection = false;
        // Keep the last estimate through animations, reward collection and asynchronous inference.
        try {
            panel.SetSaveWarning(live && unsafeSave,saves.Detail);
            if(unsafeSave && (full.Active || pilot.Active)){
                full.Reset();pilot.Reset();panel.SetFullControl(false);
            }
            bool controlling = full.Active || pilot.Active;
            bool canAct = controlling && full.Ready(full.Active ? panel.ActionInterval : 0);
            panel.SetReviewPause(controlling ? full.Pause : ReviewPause.None);
            string character = me.Character.Id.Entry;
            var options = AdvisorSettings.Options(character);
            var source = options?.Family == "spirenet" ? new WorkerModel(character, options.Family, options.Model) : null;
            if (source != displayedModel) {
                displayedModel = source;
                displayedWin = null;
            }
            bool allowAutomatic = live && !unsafeSave && !window.GetTree().Paused && !NDevConsole.IsConsoleVisible && !full.HasModal &&
                (!controlling || canAct);
            bool onRewards = ActiveScreenContext.Instance.GetCurrentScreen() is NRewardsScreen;
            Decision? decision = null;
            if (onRewards) {
                // Claim independent rewards before capturing the model input. The game
                // sets SuccessfullySelected only after the reward and its hooks finish.
                if (live && RunSession.TrySoloPlayer(state) == me &&
                    RewardsFlow.ActiveSet is { Room: CombatRoom room } set && set.Player == me) {
                    var priority = Screens.NextCombatReward(set.Rewards, full.Active || AdvisorSettings.AutoCombatGold,
                        full.Active || AdvisorSettings.AutoCombatRelics);
                    if (priority != null || full.Active) {
                        if (!allowAutomatic) {
                            pendingKey = lastKey = null;
                            next = now + 50;
                            return;
                        }
                        if (beforeRewards.WaitFor(state,room) is string pendingSave) {
                            pendingKey = lastKey = null;
                            next = now + 50;
                            Wait(pendingSave);
                            return;
                        }
                        if (priority != null) {
                            pendingKey = lastKey = null;
                            refreshOnResult = false;
                            next = now + 50;
                            panel.Show(Title(DecisionKind.Rewards), Screens.ClaimCombatReward(set, priority));
                            return;
                        }
                    }
                }
                decision = Screens.ReadForModel(me, view, options?.Family == "spirenet", full.Active);
                if (decision != null && GoldIndex(decision) is int gold) {
                    mapRecommendation.Clear();
                    string floor = Ui.Chinese ? $"第{state.TotalFloor}层" : $"Floor {state.TotalFloor}";
                    string label = Clean(decision.Choices[gold].Label);
                    panel.Show(floor + " " + Title(decision.Kind) + CombatHint(decision.Kind),
                        Ui.T($"领取{label}", $"Claim {label}"));
                    if (allowAutomatic && full.Active && canAct && !full.Navigate()) Apply(me, decision, gold);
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
            // Warm the worker early, but only score review decisions in silent mode.
            // Reading rewards above preserves context for the subsequent card pick.
            if (reviewOnly && (onRewards || !Screens.IsReviewScreen())) return;
            // Gate both forced actions and scored actions, including completed
            // worker results. Never carry a pre-animation choice into F7/F8.
            var seats = SpireHost.Driver.RunContext.PlayersForView(state.Players, state.GetPlayerSlotIndex(me));
            if (RelicCounterWait.Any(seats)) {
                pendingKey = lastKey = null;
                previousSelection = null;
                refreshOnResult = false;
                next = now + 32;
                Wait(Ui.T("等待遗物计数更新…", "Waiting for relic counters…"));
                return;
            }
            if (!onRewards) decision = Screens.ReadForModel(me, view, options.Family == "spirenet", full.Active);
            var selection = decision == null ? null : Screens.SelectionOf(decision);
            if (selection != null && !selection.Matches(previousSelection)) {
                previousSelection = selection;
                pendingKey = null;
                staleSelection = true;
                if (selectionUnstableSince == 0) selectionUnstableSince = now;
                if (now - selectionUnstableSince >= 1500) throw new SelectionChanged("Selection never stabilized across consecutive reads");
                next = now + 50;
                Wait(Ui.T("正在核对选牌…","Checking card selection…"));
                return;
            }
            previousSelection = selection;
            if (decision == null) { Wait(Ui.T("等待可操作的决策界面", "Waiting for a decision")); return; }
            string hint = state.Players.Count > 4 && options.Family == "spirenet"
                ? Ui.T(" · 联机建议（详细信息限本人和3名队友）", " · Co-op (details for you and 3 allies)")
                : CombatHint(decision.Kind);
            string scene = Ui.Chinese ? $"第{state.TotalFloor}层 {Title(decision.Kind)}（{options.DisplayName}）"
                : $"Floor {state.TotalFloor}, {Title(decision.Kind)} ({options.DisplayName})";
            string header = scene + hint;
            bool forced = decision.Choices.Count == 1;
            if (forced) {
                highlight = decision.Choices[0];
                if (live) mapRecommendation.Show(state, decision.Choices[0].Kind == ActionKind.MapMove ? decision.Choices[0].A as MapPoint : null);
                // Its probability under any legal-action softmax is exactly one.
                if (canAct || options.Family != "spirenet") {
                    panel.Show(header, Clean(highlight.Label) + "\n100.0%");
                    RunReview.Observe(state,decision,options.DisplayName,[1],null);
                    if (canAct) Apply(me, decision, 0);
                    idleInterval = Math.Min(200, idleInterval + 25);
                    return;
                }
            }
            byte[] bytes;
            if (options.Family == "spirenet") {
                try { bytes = SpireNetObservation.Build(view, decision); }
                catch (Exception ex) when (forced && ex is not SelectionChanged) {
                    // Some single-button transitions have no encodable observation.
                    panel.Show(header, Clean(highlight!.Label) + "\n100.0%");
                    return;
                }
            } else {
                Observation.FormatOverride = fmt;
                int battles = state.MapPointHistory.SelectMany(a => a).SelectMany(p => p.Rooms)
                    .Count(r => r.RoomType is RoomType.Monster or RoomType.Elite or RoomType.Boss);
                UiFlows.CombatsWon = Math.Max(0, battles - (CombatManager.Instance.IsInProgress ? 1 : 0));
                bytes = Observation.Build(view, decision, true).Serialize();
            }
            var key = new Position(state, decision.Kind, character, options, Ui.Chinese, bytes,
                full.Active || decision.Kind is DecisionKind.Combat or DecisionKind.CardSelect or DecisionKind.Map ? decision.Choices : null,selection);
            if (pending is { IsCompleted: true }) {
                var task = pending;
                pending = null;
                try {
                    var (p, win) = task.GetAwaiter().GetResult();
                    if (key.Matches(pendingKey, pilot.Active || full.Active)) {
                        if (p.Length != decision.Choices.Count || p.Any(v => !double.IsFinite(v))) throw new InvalidDataException("候选数量或分数不匹配");
                        // Physically identical cards may appear as separate actions. Keep the strongest action first.
                        var ranks = p.Select((v,i) => (v, name: Clean(decision.Choices[i].Label))).OrderByDescending(x => x.v)
                            .DistinctBy(x => x.name).Take(3).ToList();
                        lastWin = win;
                        lastScores = p;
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
                        lastOther = string.Join("\n", ranks.Skip(1).Select((x,i) => Ui.Chinese ? $"备选{i+1} {x.name}（{x.v * 100:0.0}%）" : $"Alt {i+1} {x.name} ({x.v * 100:0.0}%)"));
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
                if (live) mapRecommendation.Show(state, decision.Kind == DecisionKind.Map ? lastRoute : null);
                if (displayedModel != null && lastWin is >= 0 and <= 1) displayedWin = lastWin;
                RunReview.Observe(state,decision,options.DisplayName,lastScores,lastWin);
                highlight = decision.Choices[lastBestIndex];
                panel.Show(header,lastBest,lastOther);
                if (canAct) Apply(me, decision, lastBestIndex);
                return;
            }
            idleInterval = 50;
            next = now + 50;
            if (!forced) mapRecommendation.Clear();
            if (now < retryAt && key.Matches(pendingKey, pilot.Active || full.Active)) return;
            if (!panel.Retrying(new(character, options.Family, options.Model)))
                panel.Show(header, forced ? Clean(highlight!.Label) + "\n100.0%" : Ui.T("正在计算…", "Computing…"));
            if (pending == null) {
                pendingKey = key;
                refreshOnResult = true;
                if (measure) metrics.Requests++;
                var currentWorker = worker;
                pending = Task.Run(() => currentWorker.Infer(character, bytes, options, measure));
            }
        } catch (Exception ex) when (ex is SelectionChanged || ex is KeyNotFoundException && view.Selecting != null) {
            staleSelection = true;
            highlight = null;
            pendingKey = lastKey = null;
            next = now + 150;
            if (selectionUnstableSince == 0) selectionUnstableSince = now;
            if (now - selectionUnstableSince < 1500)
                Wait(Ui.T("选牌状态已变化，正在重新读取…","Card selection changed. Reading again…"));
            else Error(Ui.T("选牌状态仍不一致","Card selection still differs"),ex,"selection");
        } catch (Exception ex) {
            highlight = null;
            Error(Ui.T("读取当前界面时遇到问题", "Could not read the current screen"),ex);
        }
        finally {
            if (!staleSelection) selectionUnstableSince = 0;
            indicator.Show(showWin ? displayedWin : null);
            if (live) visuals.Show(highlight);
            if (measure) metrics.Record(started, allocated, worker, panel);
            else metrics.Reset(panel);
        }
    }

    internal static int? GoldIndex(Decision decision)
    {
        if (decision.Kind != DecisionKind.Rewards) return null;
        int index = decision.Choices.FindIndex(c => c.Kind == ActionKind.TakeReward && c.A is GoldReward { ParentRewardSet: null });
        return index >= 0 ? index : null;
    }

    void Apply(Player player, Decision decision, int index)
    {
        if (full.HasModal) return;
        if (full.Active) {
            RunReview.Driving = true;
            try { full.Apply(player, decision, index, pilot); }
            finally { RunReview.Driving = false; }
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
            panel.Show(options.DisplayName, LocalChecks.Running(model)
                ? Ui.T("正在自检缓存权限、文件和运行库…","Checking cache permissions, files and dependencies…")
                : WeightRecovery.Downloading == character
                    ? Ui.T("正在从 GitHub 补齐当前角色权重…", "Restoring this character’s weights from GitHub…")
                    : Ui.T("模型加载中", "Loading model…"));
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

    internal static string Clean(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\[/?[a-zA-Z_][^\]]*\]", "").Replace("\n", " ");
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
        displayedWin = null;
        if (panel.ShowModelError(model, ex, stage) is { } report && report != lastError) {
            GD.PushWarning("[AlphaDefectAdvisor] " + report);
            lastError = report;
        }
    }
    void Error(string title, Exception ex, string stage="screen")
    {
        mapRecommendation.Clear();
        lastKey = null;
        if (panel.ShowScreenError(title,ex,stage) is {} report && report != lastError) {
            GD.PushWarning("[AlphaDefectAdvisor] " + report);
            lastError = report;
        }
    }
    void EndAnalysis()
    {
        visuals.Clear();
        displayedModel = null;
        displayedWin = lastWin = null;
        indicator.Show(null);
        RunReview.Reset();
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
        previousSelection = null;
        selectionUnstableSince = 0;
        retryAt = retryLoadAt = 0; loadError = null; lastError = "";
        refreshOnResult = false;
        idleInterval = 50;
        view.Selecting = null; view.SelectedIndices = [];
        RewardsFlow.Pending = null; RewardsFlow.ActiveSet = null; RewardsFlow.ActiveChoice = null;
        metrics.Reset(panel);
    }
    public void Close()
    {
        visuals.Clear();
        mapRecommendation.Clear();
        full.Reset();
        panel.SetFullControl(false);
        pilot.Reset();
        AdvisorSettings.TransparencyChanged -= OnTransparencyChanged;
        window.FocusExited -= ReleaseHotkey;
        indicator.Show(null);
        worker.Close();
    }
}

internal sealed record WorkerModel(string Character, string Family, string Path);
