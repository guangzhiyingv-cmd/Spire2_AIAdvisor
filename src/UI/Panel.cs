using Godot;
using Godot.NativeInterop;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace AlphaDefectAdvisor;

// Retain transient failures after a successful retry. No reports leave the device.
internal static class RecentErrors
{
    internal sealed record Entry(string Summary, string Original, bool NeedsFeedback);
    static readonly List<Entry> entries = new();
    internal static void Remember(ModelDiagnostic error) =>
        Remember(new Entry(error.Stage+"  "+error.Problem+"\n"+error.Remedy,error.Original,error.NeedsFeedback));

    static void Remember(Entry entry)
    {
        lock(entries) {
            entries.RemoveAll(e=>e.Original==entry.Original);
            entries.Insert(0,entry);
            if (entries.Count > 8) entries.RemoveAt(8);
        }
    }
    internal static Entry[] Read() { lock(entries) return entries.ToArray(); }
    internal static void Record(string feature, string action, Exception ex)
    {
        var cause=ex.GetBaseException();
        bool feedback=cause is not (UnauthorizedAccessException or FileNotFoundException or
            DirectoryNotFoundException or InvalidDataException or System.Text.Json.JsonException or
            System.Net.Http.HttpRequestException) && (cause.HResult & 0xffff) is not (39 or 112);
        string summary=feature+"\n"+action;
        // Optional features can fail on worker threads, before localization is available.
        if(feedback) summary+="\n请复制完整报错，附上触发步骤反馈给作者。\nPlease send the full error and steps to reproduce it.";
        string text=$"AlphaDefectAdvisor {AdvisorPanel.ModVersion.Value}  {summary}\n{ex}";
        Remember(new Entry(summary,text,feedback));
        GD.PushWarning("[AlphaDefectAdvisor] "+ModelDiagnostic.Redact(text));
    }
}

internal sealed partial class AdvisorInputLayer : CanvasLayer
{
    static readonly StringName InputCallback = nameof(_Input);
    protected override bool HasGodotClassMethod(in godot_string_name method) =>
        method == InputCallback || base.HasGodotClassMethod(in method);
    internal Action<InputEvent>? OnInput;
    public override void _Input(InputEvent input) => OnInput?.Invoke(input);
}

internal sealed class AdvisorPanel
{
    readonly SceneTree tree;
    readonly Font sharedBodyFont;
    readonly AdvisorInputLayer layer = new() { Layer = 90 };
    const int DefaultWidth = 600, MinWidth = 260, Edge = 8, Margin = 18;
    float preferredWidth = DefaultWidth, preferredHeight; // Zero height follows the current text.
    Vector2I resizeEdge;
    Rect2 startRect;
    Vector2 dragDelta;
    readonly ScrollContainer scroll = new() {
        HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        MouseFilter = Control.MouseFilterEnum.Pass, FollowFocus = false };
    readonly Control body = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
    readonly Panel panel = new() { MouseFilter = Control.MouseFilterEnum.Stop };
    readonly Label context;
    readonly Label saveWarning;
    Label? independentWarning;
    CanvasLayer? warningLayer;
    readonly Label best;
    readonly Label others;
    readonly ColorRect metricRule = new() { Color=new Color("739d8970"), MouseFilter=Control.MouseFilterEnum.Ignore };
    readonly MetricGroup mainMetrics, workerMetrics;
    readonly Button fold;
    readonly Button copyError = new() { Name = "CopyModelError", Visible = false,
        FocusMode = Control.FocusModeEnum.None, MouseFilter = Control.MouseFilterEnum.Stop };
    readonly Button detailsError = new() { Name = "ShowFullError", Visible = false,
        FocusMode = Control.FocusModeEnum.None, MouseFilter = Control.MouseFilterEnum.Stop };
    bool expandedError;
    string diagnosticTitle = "";
    WorkerModel? errorModel;
    Exception? errorSource;
    ModelDiagnostic? diagnostic;
    bool diagnosticChinese;
    int copySequence;
    internal static readonly Lazy<string> ModVersion = new(() => {
        try {
            using var json = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(
                System.IO.Path.Combine(RuntimeFiles.Mod, "AlphaDefectAdvisor.json")));
            return json.RootElement.GetProperty("version").GetString() ?? "?";
        } catch { return "?"; }
    });
    readonly HSlider speed = new() { Name = "RunPilotSpeed", MinValue = 0, MaxValue = 29, Step = 1,
        FocusMode = Control.FocusModeEnum.None, MouseFilter = Control.MouseFilterEnum.Stop, Visible = false };
    readonly Label pace, cardPause;
    ReviewPause reviewPause;
    float transparency;
    public ulong ActionInterval => (ulong)(3000 - 100 * speed.Value);
    readonly ConfigFile settings = new();
    const string SettingsPath = "user://alphadefect_advisor.cfg";
    bool moving, compact;
    LocManager? locale;
    (string Scene, string Primary, string Other)? displayed;

    public AdvisorPanel(SceneTree scene, Action<InputEvent> onInput)
    {
        tree = scene;
        layer.OnInput = onInput;
        scene.Root.AddChild(layer);
        layer.SetProcessInput(true);
        // The font mod updates this shared game resource and handles mixed-script spacing.
        sharedBodyFont = ResourceLoader.Load<Font>("res://themes/kreon_regular_shared.tres");
        panel.Theme = new Theme();
        panel.Theme.SetFont("font", "Label", sharedBodyFont);
        panel.Theme.SetFont("font", "Button", sharedBodyFont);
        layer.AddChild(panel);
        var skin = new StyleBoxFlat { BgColor = new Color("14211e"), BorderColor = new Color("739d89") };
        skin.SetBorderWidthAll(1);
        skin.SetCornerRadiusAll(12);
        panel.AddThemeStyleboxOverride("panel", skin);
        panel.AddChild(scroll);
        scroll.AddChild(body);
        context = AddLabel(panel, 17, "e0f2e7");
        saveWarning = AddLabel(panel, 19, "ff997d");
        saveWarning.Visible = false;
        pace = AddLabel(panel,16,"e0f2e7");
        pace.Visible = false;
        cardPause = AddLabel(panel,20,"ffe7aa");
        cardPause.Name = "CardReviewPause";
        cardPause.Visible = false;
        panel.AddChild(speed);
        best = AddLabel(body, 24, "ffe7aa");
        others = AddLabel(body, 19, "f0f5f1");
        body.AddChild(metricRule);
        mainMetrics = new(this, ("游戏主线程（近 2 秒）","Game main thread (last 2 s)"), [
            ("采集与显示","Observe + display"), ("单次峰值","Peak per check"), ("托管分配","Allocations"),
            ("局面检查次数","Position checks"), ("推理请求次数","Inference requests")]);
        workerMetrics = new(this, ("推理进程","Inference worker"), [
            ("CPU（单核）","CPU (one core)"), ("常驻内存","Resident memory"), ("线程数","Threads"),
            ("最近一次推理","Last inference"), ("模型加载","Model load")]);

        fold = new Button { Text = "−", Flat = true, Size = new(36, 30),
            FocusMode = Control.FocusModeEnum.None, TooltipText = "折叠 / 展开" };
        panel.AddChild(fold);
        panel.AddChild(copyError);
        copyError.AddThemeFontSizeOverride("font_size", 17);
        copyError.Pressed += CopyReport;
        panel.AddChild(detailsError);
        detailsError.AddThemeFontSizeOverride("font_size",17);
        detailsError.Pressed += () => { expandedError = !expandedError; RenderDiagnostic(); };
        fold.Pressed += () => {
            compact = !compact;
            fold.Text = compact ? "+" : "−";
            Layout();
        };
        panel.GuiInput += HandleInput;
        settings.Load(SettingsPath);
        speed.Value = (double)settings.GetValue("pilot","speed",21d);
        speed.ValueChanged += _ => { RefreshPace(); Layout(); };
        speed.DragEnded += _ => {
            settings.SetValue("pilot","speed",speed.Value);
            settings.Save(SettingsPath);
        };
        preferredWidth = (float)settings.GetValue("panel", "width", (float)DefaultWidth);
        preferredHeight = (float)settings.GetValue("panel", "height", 0f);
        var rect = tree.Root.GetVisibleRect().Size;
        panel.Position = (Vector2)settings.GetValue("panel", "position", new Vector2(rect.X * .35f, rect.Y * .14f));
        Layout();
        HideMetrics();
        tree.Root.SizeChanged += Layout;
        // The font mod updates this shared resource when its settings change.
        void QueueFontRefresh() => Callable.From(() => {
            if (GodotObject.IsInstanceValid(panel) && locale != null) RefreshFont();
        }).CallDeferred();
        sharedBodyFont.Changed += QueueFontRefresh;
        layer.TreeExiting += () => {
            if (GodotObject.IsInstanceValid(sharedBodyFont)) sharedBodyFont.Changed -= QueueFontRefresh;
        };
        layer.Visible = false;
    }

    Label AddLabel(Control parent, int size, string color)
    {
        // Render at the final logical size. The viewport handles high-DPI scaling.
        var label = new Label {
            TextureFilter = CanvasItem.TextureFilterEnum.Linear,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", new Color(color));
        parent.AddChild(label);
        return label;
    }

    // Measure at the actual wrap width and with the current locale's glyph metrics.

    static float Place(Label label, float y, float width, float x = 0)
    {
        label.Position = new(x, y);
        label.Size = new(width, label.Size.Y);
        float height = Mathf.Ceil(label.GetMinimumSize().Y) + 2;
        label.Size = new(width, height);
        return y + height;
    }

    float BodyHeight(float width)
    {
        float bottom = Place(best, 0, width);
        if (others.Visible) bottom = Place(others, bottom + 7, width);
        if (metricRule.Visible) {
            metricRule.Position = new(0,bottom+8);
            metricRule.Size = new(width,1);
            float top = bottom + 16;
            if (width >= 430) {
                float column = (width-30)/2;
                bottom = Math.Max(mainMetrics.PlaceAt(0,top,column), workerMetrics.PlaceAt(column+30,top,column));
            } else {
                bottom = mainMetrics.PlaceAt(0,top,width);
                bottom = workerMetrics.PlaceAt(0,bottom+10,width);
            }
        }
        return bottom;
    }

    void Layout()
    {
        var viewport = tree.Root.GetVisibleRect().Size;
        float width = Math.Clamp(preferredWidth, Math.Min(MinWidth, viewport.X), viewport.X);
        float header = Math.Max(42, Place(context, 5, Math.Max(1, width - 78), Margin) + 4);
        fold.Position = new(width - Margin - fold.Size.X, Edge);
        if (saveWarning.Visible)
            header = Place(saveWarning, header, Math.Max(1, width - Margin*2), Margin) + 8;
        if (speed.Visible) {
            header = Place(pace,header,width - Margin*2,Margin) + 2;
            speed.Position = new(Margin,header);
            speed.Size = new(width-Margin*2,24);
            header += 30;
        }
        if (cardPause.Visible)
            header = Place(cardPause, header + 2, Math.Max(1,width - Margin*2), Margin) + 6;
        scroll.Visible = !compact;
        detailsError.Visible = copyError.Visible = !compact && diagnostic != null;
        if (copyError.Visible) {
            copyError.Position = new(Margin, header);
            copyError.Size = new(Math.Min(196, (width - 2 * Margin - 8)/2), 36);
            detailsError.Position = new(Margin+copyError.Size.X+8,header);
            detailsError.Size = copyError.Size;
            header += copyError.Size.Y + 8;
        }
        float height = header;
        if (!compact) {
            others.Visible = others.Text.Length != 0;
            float textWidth = Math.Max(1, width - Margin * 2);
            float content = BodyHeight(textWidth);
            float desired = preferredHeight > 0 ? preferredHeight : header + content + 12;
            height = Math.Clamp(desired, Math.Min(header + 48, viewport.Y), viewport.Y);
            float available = Math.Max(1, height - header - 12);
            if (content > available) {
                float scrollbar = scroll.GetVScrollBar().GetCombinedMinimumSize().X;
                content = BodyHeight(Math.Max(1, textWidth - scrollbar));
            }
            body.CustomMinimumSize = new(0, content);
            scroll.Position = new(Margin, header);
            scroll.Size = new(textWidth, available);
        }
        panel.Size = new(width, height);
        Clamp();
    }

    Vector2I EdgeAt(Vector2 point)
    {
        int x = point.X <= Edge ? -1 : point.X >= panel.Size.X - Edge ? 1 : 0;
        int y = compact ? 0 : point.Y <= Edge ? -1 : point.Y >= panel.Size.Y - Edge ? 1 : 0;
        return new(x, y);
    }

    static Control.CursorShape Cursor(Vector2I edge) => (edge.X, edge.Y) switch {
        (0, 0) => Control.CursorShape.Arrow,
        (0, _) => Control.CursorShape.Vsize,
        (_, 0) => Control.CursorShape.Hsize,
        _ when edge.X == edge.Y => Control.CursorShape.Fdiagsize,
        _ => Control.CursorShape.Bdiagsize
    };

    void Resize()
    {
        var view = tree.Root.GetVisibleRect().Size;
        var end = startRect.End;
        if (resizeEdge.X != 0) {
            float limit = resizeEdge.X < 0 ? end.X : view.X - startRect.Position.X;
            preferredWidth = Math.Clamp(startRect.Size.X + resizeEdge.X * dragDelta.X, Math.Min(MinWidth, limit), limit);
        }
        if (resizeEdge.Y != 0) {
            float limit = resizeEdge.Y < 0 ? end.Y : view.Y - startRect.Position.Y;
            preferredHeight = Math.Clamp(startRect.Size.Y + resizeEdge.Y * dragDelta.Y, Math.Min(90, limit), limit);
        }
        Layout();
        panel.Position = new(resizeEdge.X < 0 ? end.X - panel.Size.X : startRect.Position.X,
                             resizeEdge.Y < 0 ? end.Y - panel.Size.Y : startRect.Position.Y);
        Clamp();
    }

    void HandleInput(InputEvent ev)
    {
        if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Left } click) {
            if (click.Pressed) {
                resizeEdge = EdgeAt(click.Position);
                moving = resizeEdge == Vector2I.Zero && click.Position.Y <= 42;
                if (!moving && resizeEdge == Vector2I.Zero) return;
                startRect = panel.GetRect();
                dragDelta = Vector2.Zero;
            } else {
                if (!moving && resizeEdge == Vector2I.Zero) return;
                moving = false;
                resizeEdge = Vector2I.Zero;
                settings.SetValue("panel", "position", panel.Position);
                settings.SetValue("panel", "width", preferredWidth);
                settings.SetValue("panel", "height", preferredHeight);
                settings.Save(SettingsPath);
            }
            panel.MouseDefaultCursorShape = Cursor(EdgeAt(click.Position));
            panel.AcceptEvent();
        } else if (ev is InputEventMouseMotion motion) {
            panel.MouseDefaultCursorShape = Cursor(resizeEdge == Vector2I.Zero ? EdgeAt(motion.Position) : resizeEdge);
            if (!moving && resizeEdge == Vector2I.Zero) return;
            dragDelta += motion.Relative;
            if (moving) {
                panel.Position = startRect.Position + dragDelta;
                Clamp();
            } else Resize();
            panel.AcceptEvent();
        }
    }

    void Clamp()
    {
        var max = (tree.Root.GetVisibleRect().Size - panel.Size).Max(Vector2.Zero);
        panel.Position = panel.Position.Round().Clamp(Vector2.Zero, max);
    }

    void RefreshPace()
    {
        cardPause.Text = reviewPause == ReviewPause.Shop
            ? Ui.T("暂停中...方便查看商店", "Paused... time to browse the shop")
            : Ui.T("暂停中...方便选牌查看", "Paused... time to review the cards");
        double seconds = ActionInterval / 1000d;
        pace.Text = Ui.T($"操作速度　慢 → 快　·　间隔 {seconds:F1} 秒", $"Action speed   Slow → Fast   ·   {seconds:F1} s delay");
    }
    public void SetReviewPause(ReviewPause pause)
    {
        if (reviewPause == pause) return;
        reviewPause = pause;
        cardPause.Visible = pause != ReviewPause.None;
        RefreshPace();
        SetTransparency(transparency);
        Layout();
    }

    public void SetFullControl(bool active)
    {
        speed.Visible = pace.Visible = active;
        if (!active) { reviewPause = ReviewPause.None; cardPause.Visible = false; }
        RefreshPace();
        SetTransparency(transparency);
        Layout();
    }

    // Keep save protection visible even when the user has hidden AI suggestions.
    public void SetIndependentSaveWarning(string? message,bool recovered)
    {
        if (message==null) {
            if (independentWarning is { Visible:true }) independentWarning.Hide();
            return;
        }
        if (independentWarning==null) {
            warningLayer=new CanvasLayer { Layer=91 };
            tree.Root.AddChild(warningLayer);
            independentWarning=new Label {
                Name="AdvisorSaveWarning", Position=new Vector2(30,110), Size=new Vector2(620,0),
                AutowrapMode=TextServer.AutowrapMode.WordSmart, MouseFilter=Control.MouseFilterEnum.Ignore
            };
            warningLayer.AddChild(independentWarning);
            var box=new StyleBoxFlat { BgColor=new Color("14211ef5"), BorderColor=new Color("f59b81"),
                ContentMarginLeft=18, ContentMarginRight=18, ContentMarginTop=12, ContentMarginBottom=12 };
            box.SetBorderWidthAll(1);
            box.SetCornerRadiusAll(8);
            independentWarning.AddThemeStyleboxOverride("normal",box);
            independentWarning.AddThemeFontOverride("font",sharedBodyFont);
            independentWarning.ApplyLocaleFontSubstitution(FontType.Regular,"font");
            independentWarning.AddThemeFontSizeOverride("font_size",23);
        }
        if (independentWarning.Text!=message) {
            independentWarning.AddThemeColorOverride("font_color",new Color(recovered ? "88d6b3" : "ffca9d"));
            ((StyleBoxFlat)independentWarning.GetThemeStylebox("normal")).BorderColor=new Color(recovered ? "619e8b" : "f59b81");
            independentWarning.Position=recovered ? new Vector2(Math.Max(12,(tree.Root.GetVisibleRect().Size.X-620)/2),90) : new Vector2(30,110);
            independentWarning.Text=message;
            independentWarning.Size=new Vector2(620,0);
        }
        independentWarning.Show();
    }

    string? saveDetail;
    public void SetSaveWarning(bool show,string? detail=null)
    {
        if (saveWarning.Visible == show && saveDetail==detail) return;
        saveDetail=detail;
        saveWarning.Visible = show;
        if (show) RefreshSaveWarning();
        SetTransparency(transparency);
        Layout();
    }

    void RefreshSaveWarning() => saveWarning.Text = saveDetail ?? Ui.T(
        "存档异常提醒\n连续两个节点未能核实存档，已停止接管。暂勿读档或退出。请在日志查找 Failed to save run 和 [Advisor save]，确认磁盘空间与存档目录权限。",
        "Save warning\nCould not verify the last two checkpoints. Pause here and avoid reloading or quitting. You may lose progress.");

    public void SetTransparency(float percent)
    {
        float alpha = 1f - Math.Clamp(percent, 0f, 100f) / 100f;
        transparency = percent;
        if (speed.Visible || cardPause.Visible) alpha = Math.Max(.45f,alpha);
        if (saveWarning.Visible) alpha = Math.Max(.9f,alpha);
        panel.Modulate = new Color(1f, 1f, 1f, alpha);
        panel.Visible = alpha > 0;
    }

    public void Visible(bool show)
    {
        layer.Visible = show;
        if (!show && diagnostic != null) Show("", "");
        if (show && locale == null && LocManager.Instance is {} manager) {
            locale = manager;
            locale.SubscribeToLocaleChange(RefreshFont);
            layer.TreeExiting += () => manager.UnsubscribeToLocaleChange(RefreshFont);
            RefreshFont();
        }
    }

    void RefreshFont()
    {
        RefreshPace();
        RefreshSaveWarning();
        mainMetrics.Localize();
        workerMetrics.Localize();
        var labels = new[]{context,best,others,pace,cardPause,saveWarning}.Concat(mainMetrics.Labels).Concat(workerMetrics.Labels).ToArray();
        foreach (var control in labels.Cast<Control>().Append(fold).Append(copyError).Append(detailsError)) {
            control.RemoveThemeFontOverride("font");
            control.ApplyLocaleFontSubstitution(FontType.Regular, "font");
        }
        fold.TooltipText = Ui.T("折叠 / 展开","Collapse / expand");
        foreach (var label in labels) {
            // LabelSettings controls glyph rendering. Keep the theme font visible to
            // the font mod so its own Label.SetText spacing hook still runs.
            var mixed = CardDigits.Mixed(label.GetThemeFont("font"));
            label.LabelSettings = new LabelSettings { Font=mixed, FontSize=label.GetThemeFontSize("font_size"),
                FontColor=label.GetThemeColor("font_color"), LineSpacing=label.GetThemeConstant("line_spacing") };
        }
        if (displayed is {} text) {
            displayed = null;
            ShowText(text.Scene, text.Primary, text.Other);
        } else Layout();
    }

    public void Show(string scene, string primary, string other = "")
    {
        if (diagnostic != null) {
            diagnostic = null;
            expandedError = false;
            errorSource = null;
            errorModel = null;
            displayed = null;
            copySequence++;
        }
        ShowText(scene, primary, other);
    }

    internal bool Retrying(WorkerModel model) => errorModel == model;

    internal string? ShowScreenError(string title, Exception ex, string stage)
    {
        string game = MegaCrit.Sts2.Core.Debug.ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? "?";
        var result = ModelDiagnostic.Create(ex,stage,"UI","Advisor",game,ModVersion.Value,Ui.Chinese);
        if (errorModel == null && diagnostic == result && diagnosticTitle == title) return null;
        if (diagnostic == null || diagnostic.Problem != result.Problem || diagnostic.NeedsFeedback != result.NeedsFeedback)
            expandedError = result.NeedsFeedback;
        errorModel = null;
        errorSource = null;
        diagnosticTitle = title;
        diagnostic = result;
        RecentErrors.Remember(result);
        copySequence++;
        ResetCopyButton();
        RenderDiagnostic();
        return result.Report;
    }

    void RenderDiagnostic()
    {
        if (diagnostic == null) return;
        detailsError.Text = expandedError ? Ui.T("收起详情","Hide details") : Ui.T("完整报错","Full error");
        string status=diagnostic.NeedsFeedback ? Ui.T("需要反馈","Please report") : Ui.T("需要操作","Action needed");
        ShowText(status+"  "+diagnosticTitle,diagnostic.Problem,expandedError ? diagnostic.Original : diagnostic.Remedy);
    }

    internal string? ShowModelError(WorkerModel model, Exception ex, string stage)
    {
        if (errorModel == model && errorSource == ex && diagnosticChinese == Ui.Chinese) return null;
        string game = MegaCrit.Sts2.Core.Debug.ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? "?";
        var result = ModelDiagnostic.Create(ex, stage, model.Character, model.Family, game, ModVersion.Value, Ui.Chinese);
        if (diagnostic != result || errorModel != model) {
            if (diagnostic == null || diagnostic.Problem != result.Problem || diagnostic.NeedsFeedback != result.NeedsFeedback)
                expandedError = result.NeedsFeedback;
            RecentErrors.Remember(result);
            copySequence++;
            ResetCopyButton();
        }
        errorModel = model;
        errorSource = ex;
        diagnosticChinese = Ui.Chinese;
        diagnostic = result;
        diagnosticTitle = result.Stage;
        RenderDiagnostic();
        return result.Report;
    }

    void ResetCopyButton()
    {
        copyError.Text = Ui.T("复制报错信息", "Copy error");
        copyError.TooltipText = Ui.T("复制版本、角色和错误详情。分享前请检查个人信息。",
            "Copy versions, character and error details. Review before sharing.");
    }

    void CopyReport()
    {
        if (diagnostic == null) return;
        bool copied = false;
        try {
            if (DisplayServer.HasFeature(DisplayServer.Feature.Clipboard)) {
                DisplayServer.ClipboardSet(diagnostic.Report);
                copied = DisplayServer.ClipboardGet().ReplaceLineEndings() == diagnostic.Report.ReplaceLineEndings();
            }
        } catch (Exception) { /* The window system may deny clipboard access. */ }
        copyError.Text = copied ? Ui.T("已复制", "Copied") : Ui.T("复制失败，请截图", "Failed · screenshot");
        int sequence = ++copySequence;
        tree.CreateTimer(2).Timeout += () => {
            if (sequence == copySequence && GodotObject.IsInstanceValid(copyError)) ResetCopyButton();
        };
    }

    void ShowText(string scene, string primary, string other)
    {
        // Keep source strings because the font mod may insert spacing into the controls.
        if (displayed == (scene, primary, other)) return;
        displayed = (scene, primary, other);
        scroll.ScrollVertical = 0;
        context.Text = scene;
        best.Text = primary;
        others.Text = other;
        Layout();
    }

    sealed class MetricGroup
    {
        readonly Label heading;
        readonly (string Zh,string En) title;
        readonly (string Zh,string En)[] names;
        readonly (Label Key,Label Value)[] rows;
        public IEnumerable<Label> Labels => rows.SelectMany(row=>new[]{row.Key,row.Value}).Prepend(heading);
        public MetricGroup(AdvisorPanel owner, (string,string) title, (string,string)[] names)
        {
            this.title=title; this.names=names;
            heading=owner.AddLabel(owner.body,16,"ddc999");
            rows=names.Select(_=>{
                var key=owner.AddLabel(owner.body,15,"aec3bd");
                var value=owner.AddLabel(owner.body,15,"edf4ed");
                value.HorizontalAlignment=HorizontalAlignment.Right;
                return (key,value);
            }).ToArray();
        }
        public void Localize() {
            heading.Text=Ui.T(title.Zh,title.En);
            for(int i=0;i<rows.Length;i++) rows[i].Key.Text=Ui.T(names[i].Zh,names[i].En);
        }
        public void SetValues(string[] values) {
            heading.Visible=true;
            for(int i=0;i<rows.Length;i++) {
                rows[i].Value.Text=values[i];
                rows[i].Key.Visible=rows[i].Value.Visible=values[i].Length>0;
            }
        }
        public float PlaceAt(float x,float y,float width) {
            y=Place(heading,y,width,x)+4;
            float keyWidth=width*.54f;
            foreach(var row in rows.Where(r=>r.Key.Visible)) {
                y=Math.Max(Place(row.Key,y,keyWidth,x), Place(row.Value,y,width-keyWidth-4,x+keyWidth+4));
            }
            return y;
        }
    }
    public void SetMetrics(string[] main,string[] worker)
    {
        metricRule.Visible=true;
        mainMetrics.SetValues(main);
        workerMetrics.SetValues(worker);
        Layout();
    }
    public void HideMetrics()
    {
        metricRule.Visible=false;
        foreach(var label in mainMetrics.Labels.Concat(workerMetrics.Labels)) label.Visible=false;

        Layout();
    }
}
