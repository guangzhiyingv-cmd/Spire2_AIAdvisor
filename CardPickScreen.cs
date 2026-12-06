using Godot;
using Godot.NativeInterop;
using System.Diagnostics;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using static AlphaDefectAdvisor.CardPickMenu;
using static AlphaDefectAdvisor.AdvisorMenuStyle;

namespace AlphaDefectAdvisor;

// Shared by the card statistics screen and the single-player review.
internal static class AdvisorMenuStyle
{
    internal const string Backdrop = "14212a", Gold = "e5c67f", Muted = "b6c6c6", Rule = "7b9ea377";
    internal const string BodyFontPath = "res://themes/kreon_regular_shared.tres";

    internal static Control SetupOption(AdvisorDropdown button, Container parent, string[] labels, Action changed)
    {
        // NDropdown raises itself in its parent on open. A dedicated slot keeps
        // the filters in reading order and its menu on the main game viewport.
        var slot = new MarginContainer();
        button.Configure(labels, index => { button.ShowSelection(index, labels[index]); changed(); });
        parent.AddChild(slot);
        slot.AddChild(button);
        return slot;
    }
}

internal sealed partial class CardPickScreen : NSubmenu
{
    private static readonly string[] RoleIds = ["IRONCLAD", "SILENT", "DEFECT", "FOOL", "REGENT", "NECROBINDER"];
    private static readonly string[] ColorsByTier = ["f59b81", "f7c37d", "decd81", "a8c89c", "80c1c6", "99a7ce", "a2a7ac"];
    private static readonly string[] Thresholds = ["≥ 70%", "≥ 50%", "≥ 30%", "≥ 15%", "≥ 5%", "< 5%", ""];
    private readonly AdvisorDropdown roles = new() { Name = "Character" };
    private readonly AdvisorDropdown filter = new() { Name = "Scope" };
    private readonly AdvisorDropdown acts = new() { Name = "Act" };
    private Control actField = null!;
    private readonly SpinBox from = new() { Name = "FromFloor" }, to = new() { Name = "ToFloor" };
    private readonly NTickbox upgrades = new() { Name = "ViewUpgrades" };
    private readonly ScrollContainer scroll = new() { Name = "CardScroll", HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
    private readonly VBoxContainer tiers = new() { Name = "Tiers", SizeFlagsHorizontal = SizeFlags.ExpandFill };
    private readonly Label context = new(), floorLabel = new(), between = new();
    private readonly RichTextLabel footer = new();
    private readonly Color gold = new(Gold), soft = new(Muted);
    private readonly List<Tile> tiles = [];
    private readonly List<CardModel> order = [];
    private readonly Dictionary<string,PickCounts> byId = new(StringComparer.Ordinal);
    private CardPickData? data;
    private PickCharacter? character;
    private List<CardModel> pool = [];
    private int rewards;
    private string? loadIssue;
    private Task<CardPickData>? loading;
    private bool tableDirty;
    private bool paintQueued;
    private readonly Queue<Tile> pendingArt = new();
    private readonly Queue<Tile> offscreenArt = new();
    private readonly Queue<(HBoxContainer Row, ScrollContainer Lane, CardModel Model, PickCounts Counts, int Tier)> pendingTiles = new();
    private const int FooterMargin = 60, FooterHeight = 84;
    internal bool Initialized { get; private set; }
    private const string CardScenePath = "res://scenes/cards/card.tscn";
    private ulong nextArtRetry = ulong.MaxValue;
    private const int MinTileWidth = 70;
    private int tileHeight = 102, tileWidth = MinTileWidth;
    private sealed record Tile(CardModel Model, Button Box, ScrollContainer Lane)
    {
        public NCard? Art;
        public bool ShowsUpgrade;
        public ulong RetryAt;
    }
    public override Control? InitialFocusedControl => roles;
    internal string? InitialRole { get; init; }
    private static string NoData => LocalText("暂无数据","暫無資料","No data");

    public override void _Ready()
    {
        Theme = new Theme { DefaultFont = GD.Load<Font>(BodyFontPath), DefaultFontSize = 23 };
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        loading = CardPickData.ReadAsync();
        var backdrop = new ColorRect { Color = new(Backdrop+"f7"), MouseFilter = MouseFilterEnum.Ignore };
        AddChild(backdrop);
        backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var layout = new VBoxContainer { Name = "Content" };
        AddChild(layout);
        layout.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        layout.OffsetLeft = 42; layout.OffsetRight = -42; layout.OffsetTop = 18; layout.OffsetBottom = -FooterMargin;
        layout.AddThemeConstantOverride("separation", 5);

        var title = new Label { Text = Caption };
        Decorate(title, 34, gold);
        layout.AddChild(title);
        var filters = new HFlowContainer { Name = "Filters" };
        filters.AddThemeConstantOverride("h_separation", 12);
        filters.AddThemeConstantOverride("v_separation", 6);
        layout.AddChild(filters);
        Label FilterTitle(string text) {
            var l = new Label { Text = text }; Decorate(l, 22, soft); filters.AddChild(l); return l;
        }
        FilterTitle(LocalText("角色","角色","Character"));
        var characters = ModelDb.AllCharacters.ToDictionary(c => c.Id.Entry, StringComparer.Ordinal);
        var roleLabels = RoleIds.Select(role => characters.TryGetValue(role, out var model)
            ? model.Title.GetFormattedText() : role).ToArray();
        SetupOption(roles, filters, roleLabels, ChangeRole);
        int initialIndex = Array.IndexOf(RoleIds, InitialRole);
        if (initialIndex >= 0) roles.ShowSelection(initialIndex, roleLabels[initialIndex]);
        FilterTitle(LocalText("楼层","樓層","Floors"));
        SetupOption(filter, filters, [LocalText("全部楼层","全部樓層","All floors"), LocalText("按幕","按幕","By act"),
            LocalText("指定楼层","指定樓層","Single floor"), LocalText("楼层区间","樓層區間","Floor range")],
            () => { SetControls(); tableDirty = true; });
        actField = SetupOption(acts, filters, Enumerable.Range(1, 3)
            .Select(a => LocalText($"第 {a} 幕",$"第 {a} 幕",$"Act {a}")).ToArray(), () => tableDirty = true);
        floorLabel.Text = LocalText("第","第","Floor"); Decorate(floorLabel, 22, soft); filters.AddChild(floorLabel);
        SetupFloor(from, filters);
        between.Text = "–"; Decorate(between, 22, soft); filters.AddChild(between);
        SetupFloor(to, filters);
        Decorate(context, 21, soft);
        CardDigits.Apply(context);
        context.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        context.Text = LocalText("正在读取统计…","正在讀取統計…","Loading statistics…");
        layout.AddChild(context);
        var line = new ColorRect { Color = new(Rule), CustomMinimumSize = new(0,2), MouseFilter = MouseFilterEnum.Ignore };
        layout.AddChild(line);
        scroll.SizeFlagsVertical = SizeFlags.ExpandFill; scroll.FollowFocus = true;
        layout.AddChild(scroll); scroll.AddChild(tiers); tiers.AddThemeConstantOverride("separation", 4);
        scroll.GetVScrollBar().ValueChanged += _ => QueuePaint();
        tiers.Resized += QueuePaint;
        scroll.Resized += () => { FitTiles(); QueuePaint(); };
        var bottom = new HBoxContainer { CustomMinimumSize = new(0,FooterHeight) };
        bottom.AddThemeConstantOverride("separation", 20); layout.AddChild(bottom);
        // The game's back arrow occupies the bottom-left corner.
        bottom.AddChild(new Control { CustomMinimumSize = new(135,0), MouseFilter = MouseFilterEnum.Ignore });
        AddUpgradeToggle(bottom, upgrades);
        footer.Name = "HoveredStats"; footer.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        footer.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        FormatStats(footer,20);bottom.AddChild(footer);
        var back = GD.Load<PackedScene>("res://scenes/ui/back_button.tscn").Instantiate<NBackButton>();
        back.Name = "BackButton";
        back.Position += new Vector2(0, -FooterMargin + (110 - FooterHeight) / 2f - back.OffsetBottom);
        AddChild(back); ConnectSignals();
        from.ValueChanged += v => { if (filter.Selected == 3 && v > to.Value) to.SetValueNoSignal(v); tableDirty = true; };
        to.ValueChanged += v => { if (filter.Selected == 3 && v < from.Value) from.SetValueNoSignal(v); tableDirty = true; };
        upgrades.Connect(NTickbox.SignalName.Toggled,Callable.From<NTickbox>(_ => {
            foreach (var tile in tiles) tile.RetryAt = 0;
            QueuePaint();
        }));
        SetControls();
        var tree = GetTree();
        tree.ProcessFrame += OnFrame;
        TreeExiting += () => tree.ProcessFrame -= OnFrame;
        Initialized = true;
    }

    internal static HBoxContainer AddUpgradeToggle(Container parent, NTickbox tick)
    {
        var row = new HBoxContainer { SizeFlagsVertical = SizeFlags.ShrinkCenter };
        row.AddThemeConstantOverride("separation", 14);
        parent.AddChild(row);
        tick.CustomMinimumSize = new(64, 64);
        tick.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        tick.FocusMode = FocusModeEnum.All;
        var visuals = GD.Load<PackedScene>("res://scenes/ui/tickbox.tscn").Instantiate<Control>();
        tick.AddChild(visuals);
        visuals.Owner = tick;
        visuals.UniqueNameInOwner = true;
        row.AddChild(tick);
        tick.IsTicked = false;

        var caption = new Button { Name = "UpgradeCaption", Flat = true, CustomMinimumSize = new(0, 64),
            SizeFlagsVertical = SizeFlags.ShrinkCenter, Text = LocalText("查看升级", "查看升級", "Show upgrades") };
        row.AddChild(caption);
        caption.AddThemeFontSizeOverride("font_size", 23);
        caption.AddThemeColorOverride("font_color", new Color(Gold));
        caption.AddThemeFontOverride("font", parent.GetThemeDefaultFont());
        caption.ApplyLocaleFontSubstitution(FontType.Regular, "font");
        caption.Pressed += tick.ForceToggleTick;
        return row;
    }

    private void SetupFloor(SpinBox box, Container parent)
    {
        box.MinValue = 1; box.MaxValue = 57; box.Step = 1; box.Value = 1;
        box.UpdateOnTextChanged = false; box.CustomMinimumSize = new(105,45);
        box.GetLineEdit().Alignment = HorizontalAlignment.Center;
        Decorate(box.GetLineEdit(),22,Colors.White); parent.AddChild(box);
    }

    private void Decorate(Control control, int size, Color color)
    {
        control.AddThemeFontSizeOverride("font_size",size);
        control.AddThemeColorOverride("font_color",color);
        SetBodyFont(control, "font");
    }

    private void SetBodyFont(Control control, string key)
    {
        control.AddThemeFontOverride(key, Theme.DefaultFont);
        control.ApplyLocaleFontSubstitution(FontType.Regular, key);
    }

    private void SetControls()
    {
        actField.Visible = filter.Selected == 1;
        floorLabel.Visible = from.Visible = filter.Selected >= 2;
        between.Visible = to.Visible = filter.Selected == 3;
        if (from.Value > to.Value) to.SetValueNoSignal(from.Value);
    }

    private void ChangeRole()
    {
        string id = RoleIds[roles.Selected];
        character = data?.Characters.FirstOrDefault(c => c.Id == id);
        var model = ModelDb.AllCharacters.FirstOrDefault(c => c.Id.Entry == id);
        var normalIds = character?.NormalPoolIds?.ToHashSet(StringComparer.Ordinal) ?? (model?.CardPool.AllCards ?? [])
            .Where(c => c.Rarity is CardRarity.Common or CardRarity.Uncommon or CardRarity.Rare && c.MultiplayerConstraint != CardMultiplayerConstraint.MultiplayerOnly)
            .Select(c => c.Id.Entry).ToHashSet(StringComparer.Ordinal);
        pool = (model?.CardPool.AllCards ?? []).Where(c => normalIds.Contains(c.Id.Entry)).DistinctBy(c=>c.Id.Entry).ToList();
        int maxFloor = LastFloor(character);
        from.MaxValue = to.MaxValue = maxFloor;
        SetControls(); tableDirty = true;
    }

    internal static int LastFloor(PickCharacter? role) =>
        Math.Max(57, role?.Floors.Select(f => f.Floor).DefaultIfEmpty().Max() ?? 0);

    private void Refresh()
    {

        footer.Clear();
        int mode = filter.Selected, act = acts.Selected + 1, start = (int)from.Value, end = (int)to.Value;
        var totals = mode == 0 ? character?.AllFloors : PickTotals.From((character?.Floors ?? []).Where(f => mode switch {
            1 => f.Act == act, 2 => f.Floor == start, _ => f.Floor >= start && f.Floor <= end }));
        rewards = totals?.Rewards ?? 0;
        string source = character == null || character.Games == 0 ? NoData : $"{character.Source} {character.ModelVersion}";
        string wins = Percent(character?.Wins ?? 0, character?.Games ?? 0);
        context.Text = loadIssue != null ? LocalText("暂时无法读取随包统计","暫時無法讀取隨包統計","Bundled data unavailable") :
            LocalText($"来源 {source}　 游戏版本 {data!.GameVersion}　 模拟 {character?.Games ?? 0:N0} 局　 胜率 {wins}　 当前筛选 {rewards:N0} 次卡牌奖励",
                $"來源 {source}　 遊戲版本 {data!.GameVersion}　 模擬 {character?.Games ?? 0:N0} 局　 勝率 {wins}　 目前篩選 {rewards:N0} 次卡牌獎勵",
                $"Source {source}    Game version {data!.GameVersion}    Simulated runs {character?.Games ?? 0:N0}    Win rate {wins}    Filtered card rewards {rewards:N0}");
        pendingArt.Clear();
        offscreenArt.Clear();
        pendingTiles.Clear();
        context.TooltipText = loadIssue ?? character?.ModelSha256 ?? "";
        foreach (var child in tiers.GetChildren()) { tiers.RemoveChild(child); child.QueueFree(); }
        tiles.Clear(); byId.Clear(); order.Clear(); scroll.ScrollVertical = 0;
        var groups = pool.Select(model => (model, stat:totals?.Cards.GetValueOrDefault(model.Id.Entry) ?? new PickCounts(model.Id.Entry,0,0)))
            .OrderBy(p => p.stat.Tier).ThenByDescending(p => p.stat.Rate).ThenByDescending(p => p.stat.Offered)
            .ThenBy(p => p.model.Id.Entry, StringComparer.Ordinal).ToLookup(p => p.stat.Tier);
        for (int i = 0; i < 7; i++) {
            if (i == 6 && !groups[i].Any()) continue;
            var (flow,lane) = CreateTier(i,groups[i].Count());
            foreach (var (model,stat) in groups[i]) {
                order.Add(model);
                byId[model.Id.Entry] = stat;
                pendingTiles.Enqueue((flow,lane,model,stat,i));
            }
            if (!groups[i].Any()) {
                var empty = new Label { Text = "—", MouseFilter = MouseFilterEnum.Ignore };
                Decorate(empty,20,soft); flow.AddChild(empty);
            }
        }
        if (byId.Values.Any(s=>s.Offered is >0 and <100))
            footer.AddText(LocalText("* 出现次数不足 100 次","* 出現次數不足 100 次","* Fewer than 100 offers"));
        QueuePaint();
    }

    private (HBoxContainer,ScrollContainer) CreateTier(int index, int count)
    {
        var band = new PanelContainer { Name = $"Tier{index}", MouseFilter = MouseFilterEnum.Ignore };
        var color = new Color(ColorsByTier[index]);
        var style = new StyleBoxFlat { BgColor = new("ffffff06"), BorderColor = color.Darkened(.28f),
            BorderWidthLeft = 4, ContentMarginLeft = 12, ContentMarginTop = 2, ContentMarginRight = 10, ContentMarginBottom = 2 };
        band.AddThemeStyleboxOverride("panel", style); tiers.AddChild(band);
        var row = new HBoxContainer(); row.AddThemeConstantOverride("separation", 12); band.AddChild(row);
        var labels = new VBoxContainer { CustomMinimumSize = new(108,0), SizeFlagsVertical = SizeFlags.ShrinkCenter };
        labels.AddThemeConstantOverride("separation",0);
        row.AddChild(labels);
        labels.AddChild(TableText(index == 6 ? NoData : $"T{index}", index == 6 ? 20 : 32, color));
        if (index < 6) labels.AddChild(TableText(Thresholds[index], 18, soft));
        var lane = new ScrollContainer { Name=$"Lane{index}", SizeFlagsHorizontal=SizeFlags.ExpandFill,
            HorizontalScrollMode=ScrollContainer.ScrollMode.ShowNever, VerticalScrollMode=ScrollContainer.ScrollMode.Disabled, FollowFocus=true };
        row.AddChild(lane);
        var flow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore }; flow.AddThemeConstantOverride("separation",3);
        lane.AddChild(flow);
        lane.SortChildren += QueuePaint;
        var nav = new VBoxContainer { SizeFlagsVertical=SizeFlags.ShrinkCenter, CustomMinimumSize=new(86,0) };
        row.AddChild(nav);
        nav.AddChild(TableText(LocalText($"{count} 张",$"{count} 張",$"{count} cards"), 18, soft, HorizontalAlignment.Center));
        var arrows = new HBoxContainer { Alignment=BoxContainer.AlignmentMode.Center };nav.AddChild(arrows);
        Button Arrow(string text,int step) {
            var b = new Button { Text=text, CustomMinimumSize=new(40,32), Name=step<0?"Previous":"Next" };Decorate(b,20,gold);
            b.Pressed += () => {
                int pitch=tileWidth+3, page=Math.Max(1,(int)(lane.Size.X/pitch)-1);
                lane.ScrollHorizontal += step*page*pitch;
            };
            arrows.AddChild(b);return b;
        }
        var prev=Arrow("‹",-1);var next=Arrow("›",1);var bar=lane.GetHScrollBar();
        void Nav() {
            double limit=bar.MaxValue-bar.Page;
            arrows.Visible=limit>1;
            prev.Disabled=bar.Value<=1; next.Disabled=bar.Value>=limit-1;
        }
        bar.Changed += Nav;bar.ValueChanged += _ => {Nav();QueuePaint();};
        return (flow,lane);
    }

    private void AddTile(HBoxContainer flow, ScrollContainer lane, CardModel model, PickCounts stat, int tier)
    {
        var tile = new PickRateButton { Name = "Pick_" + model.Id.Entry, Flat = true, CustomMinimumSize = new(tileWidth,tileHeight),
            Text = model.Title, ClipText = true,
            FocusMode = FocusModeEnum.All, MouseFilter = MouseFilterEnum.Pass, MouseDefaultCursorShape = CursorShape.PointingHand };
        Decorate(tile, 16, soft);
        flow.AddChild(tile);
        var rate = TableText(stat.Offered == 0 ? NoData : stat.DisplayRate + (stat.Offered < 100 ? "*" : ""),
            18, new Color(ColorsByTier[tier]), HorizontalAlignment.Center);
        tile.AddChild(rate); rate.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomWide); rate.OffsetTop = -24; rate.OffsetBottom = 0;
        var entry = new Tile(model,tile,lane); tiles.Add(entry);
        tile.TooltipText = tile.Text;
        tile.BuildTip = () => {
            var tip=new RichTextLabel { CustomMinimumSize=new(510,0) };
            FormatStats(tip,20);WriteStats(tip,model,stat);return tip;
        };
        void Select() => WriteStats(footer,model,stat);
        tile.MouseEntered += Select; tile.FocusEntered += Select;
        tile.Pressed += () => { Select(); Inspect(model); };
    }

    private Control TableText(string text, int size, Color color, HorizontalAlignment alignment = HorizontalAlignment.Left)
    {
        var slot = new Control { CustomMinimumSize = new(0, size + 6), MouseFilter = MouseFilterEnum.Ignore };
        var label = new Label { MouseFilter = MouseFilterEnum.Ignore,
            HorizontalAlignment = alignment, VerticalAlignment = VerticalAlignment.Center,
            TextureFilter = TextureFilterEnum.Linear, ClipText = true };
        Decorate(label, size, color);
        if (text.Contains('%')) {
            CardDigits.Apply(label);
            // Leave room for the low-sample asterisk even at the minimum tile width.
            int pixels = size;
            var font = label.GetThemeFont("font");
            while (pixels > 12 && font.GetStringSize(text, fontSize: pixels).X > MinTileWidth) pixels--;
            label.AddThemeFontSizeOverride("font_size", pixels);
        }
        label.Text = text;
        slot.AddChild(label);
        void Resize() => label.Size = slot.Size;
        slot.Resized += Resize;
        Resize();
        return slot;
    }

    private void FormatStats(RichTextLabel label, int size)
    {
        label.BbcodeEnabled=false;label.FitContent=true;label.ScrollActive=false;
        label.MouseFilter=MouseFilterEnum.Ignore;label.AutowrapMode=TextServer.AutowrapMode.WordSmart;
        SetBodyFont(label,"normal_font");
        CardDigits.Apply(label, "normal_font");
        label.AddThemeFontSizeOverride("normal_font_size",size);
        label.AddThemeColorOverride("default_color",new Color("d3d7d1"));
    }

    private void WriteStats(RichTextLabel label, CardModel model, PickCounts s)
    {
        string seen = Percent(s.Offered, rewards), picked = s.Offered == 0 ? "—" : s.DisplayRate;
        int threshold = s.Offered < 100 ? 100 : 1000;
        string note = s.Offered < 1000 && rewards > 0 ? LocalText($"（出现次数不足 {threshold:N0} 次）",
            $"（出現次數不足 {threshold:N0} 次）", $" (fewer than {threshold:N0} offers)") : "";
        label.Text = model.Title + "    " + LocalText(
            $"出现 {s.Offered:N0} 次　 出现率 {seen}　 选取 {s.Picked:N0} 次　 选取率 {picked}",
            $"出現 {s.Offered:N0} 次　 出現率 {seen}　 選取 {s.Picked:N0} 次　 選取率 {picked}",
            $"Offered {s.Offered:N0} times    Offer rate {seen}    Picked {s.Picked:N0} times    Pick rate {picked}") + note;
    }

    private static string Percent(int count, int total)
    {
        if (total == 0) return "—";
        double pct = 100.0 * count / total;
        return pct is > 0 and < 0.05 ? "<0.1%" : $"{pct:0.0}%";
    }

    private void FitTiles()
    {
        if (scroll.Size.Y < 20) return;
        int height = Math.Clamp((int)((scroll.Size.Y-23)/6)-5,80,118);
        if (height == tileHeight) return;
        tileHeight=height;tileWidth=Math.Max(MinTileWidth, (int)MathF.Ceiling((height-25)*.73f)+8);
        foreach (var tile in tiles) {
            tile.Box.CustomMinimumSize=new(tileWidth,tileHeight);
            if (tile.Art is { } card) PlaceCard(card);
        }
    }

    private void PlaceCard(NCard card)
    {
        float artHeight=tileHeight-26;
        card.Scale=Vector2.One*(artHeight/425f);
        card.Position=new(tileWidth/2f,artHeight/2f+1);
    }

    private void QueuePaint() => paintQueued = true;

    private void OnFrame()
    {
        if (IsQueuedForDeletion() || !IsVisibleInTree()) return;
        if (loading is { } read) {
            if (!read.IsCompleted) return;
            loading = null;
            try { data = read.GetAwaiter().GetResult(); }
            catch (Exception ex) {
                loadIssue = Ui.T("抓牌表读取失败，请运行安装器修复。若仍失败，请反馈设置中的「最近报错」。","Repair the installation. If needed, send Recent errors from settings.");
                RecentErrors.Record("抓牌表","运行对应游戏版本的安装器修复统计文件。",ex);
            }
            ChangeRole();
        }
        if (tableDirty) {
            tableDirty = false;
            Refresh();
        }
        // Interleave building the clickable table with drawing the first cards.
        long start = Stopwatch.GetTimestamp();
        while (pendingTiles.TryDequeue(out var slot)) {
            AddTile(slot.Row, slot.Lane, slot.Model, slot.Counts, slot.Tier);
            paintQueued = true;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 1.5) break;
        }
        ulong now = Time.GetTicksMsec();
        if (paintQueued || now >= nextArtRetry) {
            paintQueued = false;
            nextArtRetry = ulong.MaxValue;
            pendingArt.Clear();
            offscreenArt.Clear();
            var view = scroll.GetGlobalRect();
            foreach (var tile in tiles) {
                if (tile.Art != null && tile.ShowsUpgrade == upgrades.IsTicked) continue;
                if (tile.RetryAt > now) {
                    nextArtRetry = Math.Min(nextArtRetry, tile.RetryAt);
                    continue;
                }
                var rect = tile.Box.GetGlobalRect();
                bool visible = view.Intersects(rect) && tile.Lane.GetGlobalRect().Intersects(rect);
                (visible ? pendingArt : offscreenArt).Enqueue(tile);
            }
        }
        // Bounds can lag behind scrolling or container layout. Use them only for
        // priority: every card in the current filter eventually gets its preview.
        if (pendingArt.Count == 0 && offscreenArt.Count == 0) return;
        long started = Stopwatch.GetTimestamp();
        while (pendingArt.TryDequeue(out var tile) || offscreenArt.TryDequeue(out tile)) {
            try {
                PaintCard(tile, upgrades.IsTicked);
                tile.RetryAt = 0;
            } catch (Exception ex) {
                tile.Art?.QueueFree();
                tile.Art = null;
                tile.Box.Text = tile.Box.TooltipText;
                bool firstFailure = tile.RetryAt == 0;
                if (firstFailure) GD.PushWarning($"[AI Decision Tutor] Preview {tile.Model.Id}: {ex}");
                tile.RetryAt = Time.GetTicksMsec() + (firstFailure ? 250UL : 5000UL);
                nextArtRetry = Math.Min(nextArtRetry, tile.RetryAt);
            }
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 2) break;
        }
    }

    private void PaintCard(Tile tile, bool showUpgrade)
    {
        var model = PreviewModel(tile.Model, showUpgrade);
        if (tile.Art == null) {
            // The game can dispose cached scenes between screens. Its asset cache
            // checks instance validity and reloads the scene when necessary.
            var card = PreloadManager.Cache.GetScene(CardScenePath).Instantiate<NCard>();
            tile.Art = card;
            card.Model = model;
            card.MouseBehaviorRecursive = MouseBehaviorRecursiveEnum.Disabled;
            tile.Box.AddChild(card);
            tile.Box.MoveChild(card, 0);
            PlaceCard(card);
            tile.Box.Text = "";
        } else {
            tile.Art.Model = model;
        }
        if (model.IsUpgraded) tile.Art.ShowUpgradePreview();
        else tile.Art.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
        tile.ShowsUpgrade = showUpgrade;
    }

    internal static CardModel PreviewModel(CardModel source, bool showUpgrade)
    {
        var model = source.ToMutable();
        bool upgraded = showUpgrade && model.IsUpgradable;
        if (upgraded) {
            model.UpgradePreviewType = CardUpgradePreviewType.Deck;
            model.UpgradeInternal();
        }
        return model;
    }

    private void Inspect(CardModel model)
    {
        int index = order.IndexOf(model);
        if (index < 0) return;
        var detail = new CardPickDetails {
            Name = "AdvisorCardPickDetails", Visible = false, Theme = Theme,
            Cards = order.ToArray(), Index = index, ViewUpgrades = upgrades.IsTicked,
            Character = character, FormatNote = label => FormatStats(label, 23),
            SetNote = (label, card) => WriteStats(label, card, byId[card.Id.Entry])
        };
        var stack = GetParent<NSubmenuStack>();
        stack.AddChild(detail);
        try {
            detail.Prepare();
        } catch {
            detail.QueueFree();
            throw;
        }
        stack.Push(detail);
    }

    public override void OnSubmenuShown() => QueuePaint();
    public override void OnSubmenuClosed()
    {
        base.OnSubmenuClosed(); QueueFree();
    }
}

internal sealed partial class PickRateButton : Button
{
    static readonly StringName TooltipCallback = nameof(_MakeCustomTooltip);
    protected override bool HasGodotClassMethod(in godot_string_name method) =>
        method == TooltipCallback || base.HasGodotClassMethod(in method);
    internal Func<Control>? BuildTip { get; set; }
    public override GodotObject _MakeCustomTooltip(string forText) => BuildTip?.Invoke() ?? new Label { Text=forText };
}
