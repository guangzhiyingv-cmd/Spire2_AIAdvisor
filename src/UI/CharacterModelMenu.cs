using BaseLib.Config.UI;
using BaseLib.Utils;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;

namespace AlphaDefectAdvisor;

internal sealed partial class AdvisorSettings
{
    private static readonly string[] ModelDisplayOrder = ["IRONCLAD", "SILENT", "DEFECT", "FOOL", "REGENT", "NECROBINDER"];

    private static string ModelText(string key) =>
        new LocString("settings_ui", $"ALPHADEFECTADVISOR-MODEL_{key}").GetRawText();

    private void AddCharacterModels(Control container)
    {
        container.AddChild(CreateSectionHeader("CharacterModels", false, false));
        var inset = new MarginContainer { Name = "CharacterModelsBody" };
        inset.AddThemeConstantOverride("margin_left", 12);
        inset.AddThemeConstantOverride("margin_right", 12);
        container.AddChild(inset);
        var body = new VBoxContainer();
        body.AddThemeConstantOverride("separation", 0);
        inset.AddChild(body);

        var sources = new HBoxContainer { Name = "ModelSources" };
        sources.AddThemeConstantOverride("separation", 12);
        body.AddChild(sources);
        NConfigButton Source(string family, string url)
        {
            var button = CreateRawButtonControl($"{family} · {ModelText("AUTHOR")}", () => OS.ShellOpen(url));
            button.Name = $"Source{family}";
            button.TooltipText = url;
            button.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            button.CustomMinimumSize = new(0, 54);
            button.GetNode<Label>("Label").AddThemeFontSizeOverride("font_size", 24);
            sources.AddChild(button);
            return button;
        }
        var spireSource = Source("SpireNet v2.2", "https://github.com/YuuLuo/spirenet/releases");
        var alphaSource = Source("AlphaDefect", "https://github.com/hmty-CHEN/AlphaDefect-Public/releases");
        body.AddChild(new Control { CustomMinimumSize = new(0, 10), MouseFilter = Control.MouseFilterEnum.Ignore });

        var options = new List<AdvisorDropdown>(ModelDisplayOrder.Length);
        foreach (string role in ModelDisplayOrder) {
            var divider = new ColorRect {
                CustomMinimumSize = new(0, 1), Color = new Color("75848250"), MouseFilter = Control.MouseFilterEnum.Ignore
            };
            body.AddChild(divider);
            var line = new HBoxContainer { Name = "ModelRow_" + role, CustomMinimumSize = new(0, 66) };
            line.AddThemeConstantOverride("separation", 12);
            body.AddChild(line);
            string character = new LocString("characters", role + ".title").GetFormattedText();
            var name = CreateRawLabelControl(character, 26);
            name.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            line.AddChild(name);
            var state = CreateRawLabelControl("", 20);
            state.Name = "ModelState_" + role;
            state.FitContent = true;
            state.AutowrapMode = TextServer.AutowrapMode.Off;
            state.MouseFilter = Control.MouseFilterEnum.Pass;
            line.AddChild(state);
            var retry = CreateRawButtonControl(ModelText("RETRY"), () => ChooseFamily(role, "alphadefect"));
            retry.Name = "ModelRetry_" + role;
            retry.CustomMinimumSize = new(86, 44);
            retry.GetNode<Label>("Label").AddThemeFontSizeOverride("font_size", 21);
            retry.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            line.AddChild(retry);

            var choose = new AdvisorDropdown { Name = "ModelSelect_" + role };
            choose.Configure(["SpireNet v2.2", "AlphaDefect"], index => ChooseFamily(role, index == 0 ? "spirenet" : "alphadefect"),
                ["SpireNetOption", "AlphaDefectOption"]);
            line.AddChild(choose);
            options.Add(choose);

            void Refresh()
            {
                bool supports = SpireNetSupports(role);
                string? path = LegacyPath(role);
                int? progress = DownloadProgress(role);
                string? error = DownloadError(role);
                string source = SelectedFamily(role);
                bool changedFocus = retry.Visible != (error != null);
                string spireTip = supports ? "SpireNet v2.2 · " + role.ToLowerInvariant() : "";
                string backupTip = path ?? (Scanning ? "" : ModelText("PENDING"));
                choose.ShowSelection(source == "spirenet" ? 0 : 1, source == "spirenet" ? "SpireNet v2.2" : "AlphaDefect",
                    source == "spirenet" ? spireTip : backupTip);
                choose.ShowOption(0, supports ? "SpireNet v2.2" : "SpireNet v2.2" + ModelText("UNSUPPORTED"), supports, spireTip);
                string backupLabel = path == null && !progress.HasValue && !Scanning
                    ? "AlphaDefect" + ModelText("INSTALL") : "AlphaDefect";
                choose.ShowOption(1, backupLabel, !progress.HasValue && (!Scanning || path != null), backupTip);
                state.Visible = progress.HasValue || error != null;
                state.Text = progress.HasValue ? ModelText("DOWNLOADING") + $" {progress.Value}%" :
                    error != null ? ModelText("FAILED") : "";
                state.Modulate = error != null ? new Color("e9a38b") : new Color("d9c29b");
                state.TooltipText = error ?? "";
                retry.Visible = error != null;
                retry.FocusMode = retry.Visible ? Control.FocusModeEnum.All : Control.FocusModeEnum.None;
                retry.TooltipText = error ?? "";
                if (changedFocus && container.IsInsideTree()) UpdateNavigation();
            }

            OnConfigReloaded += Refresh;
            AvailabilityChanged += Refresh;
            line.TreeExiting += () => { OnConfigReloaded -= Refresh; AvailabilityChanged -= Refresh; };
            Refresh();
        }

        void UpdateNavigation()
        {
            SetupFocusNeighbors(container);
            if (!spireSource.IsInsideTree() || !alphaSource.IsInsideTree()) return;
            spireSource.FocusNeighborRight = alphaSource.GetPath();
            alphaSource.FocusNeighborLeft = spireSource.GetPath();
            if (options.Count != 0) spireSource.FocusNeighborBottom = options[0].GetPath();
        }
        // BaseLib builds its default vertical navigation after SetupConfigUI returns.
        Callable.From(() => { if (GodotObject.IsInstanceValid(inset) && inset.IsInsideTree()) UpdateNavigation(); }).CallDeferred();
    }
}

// The game's dropdown lives on the main viewport, so opening it keeps audio focus.
internal sealed partial class AdvisorDropdown : NDropdown
{
    Action<int> chosen = null!;
    NConfigDropdownItem[] items = [];
    string[] labels = [], tips = [];
    string[]? itemNames;
    bool[] available = [];
    string selectionLabel = "";
    internal int Selected { get; private set; }
    NDropdownContainer? menu;

    public AdvisorDropdown()
    {
        CustomMinimumSize = new(310, 54);
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        FocusMode = FocusModeEnum.All;
        this.TransferAllNodes(SceneHelper.GetScenePath("screens/settings_dropdown"));
    }

    internal void Configure(string[] options, Action<int> onChosen, string[]? names = null)
    {
        labels = options;
        chosen = onChosen;
        itemNames = names;
        items = new NConfigDropdownItem[options.Length];
        tips = Enumerable.Repeat("", options.Length).ToArray();
        available = Enumerable.Repeat(true, options.Length).ToArray();
        ShowSelection(0, options[0]);
    }

    public override void _Ready()
    {
        ConnectSignals();
        ClearDropdownItems();
        menu = GetNode<NDropdownContainer>("%DropdownContainer");
        var dismisser = GetNode<Control>("%Dismisser");
        for (int i = 0; i < items.Length; i++) {
            int index = i;
            var item = NConfigDropdownItem.Create(new(labels[i], i, () => chosen(index)));
            items[i] = item;
            if (itemNames != null) item.Name = itemNames[i];
            _dropdownItems.AddChild(item);
            item.Init(i);
            item.Connect(NDropdownItem.SignalName.Selected, Callable.From<NDropdownItem>(_ => {
                if (!available[index]) return;
                CloseDropdown();
                item.Data.OnSet();
            }));
            ShowOption(i, labels[i], available[i], tips[i]);
        }
        ShowSelection(Selected, selectionLabel, TooltipText);
        menu.RefreshLayout();

        // Attach both controls above the scroll area, so later rows cannot intercept
        // pointer events. They still belong to this selector and are freed with it.
        var overlay = new CanvasLayer { Name = "MenuOverlay", Layer = (GetCanvasLayerNode()?.Layer ?? 0) + 1 };
        AddChild(overlay);
        var surface = new Control { MouseFilter = MouseFilterEnum.Ignore };
        overlay.AddChild(surface);
        surface.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        dismisser.Reparent(surface, false);
        dismisser.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        menu.Reparent(surface, false);
        menu.SetAnchorsAndOffsetsPreset(LayoutPreset.TopLeft, LayoutPresetMode.KeepSize);
        menu.VisibilityChanged += () => {
            SetProcess(menu.Visible);
            if (menu.Visible) PositionMenu();
        };
        SetProcess(false);
    }

    public override void OnRelease()
    {
        base.OnRelease();
        if (!IsOpen) return;
        foreach (var item in items)
            item.FocusMode = available[item.DisplayIndex] ? FocusModeEnum.All : FocusModeEnum.None;
        if (available[Selected]) items[Selected].GrabFocus();
    }

    internal bool DismissMenu()
    {
        if (menu?.Visible != true) return false;
        CloseDropdown();
        GrabFocus();
        return true;
    }

    public override void _Process(double delta) => PositionMenu();

    void PositionMenu()
    {
        if (menu == null) return;
        var transform = GetGlobalTransformWithCanvas();
        var pos = transform.Origin;
        var scale = transform.Scale;
        var bounds = GetViewportRect().Size;
        menu.Scale = scale;
        menu.Size = new(Size.X, menu.Size.Y);
        float height = menu.Size.Y * scale.Y;
        float bottom = pos.Y + Size.Y * scale.Y;
        menu.Position = new(Mathf.Clamp(pos.X, 0, Math.Max(0, bounds.X - Size.X * scale.X)),
            bottom + height <= bounds.Y ? bottom : Math.Max(0, pos.Y - height));
    }

    internal void ShowSelection(int index, string label, string tooltip = "")
    {
        Selected = index;
        selectionLabel = label;
        TooltipText = tooltip;
        _currentOptionLabel?.SetTextAutoSize(label);
    }

    internal void ShowOption(int index, string text, bool enabled, string tooltip)
    {
        labels[index] = text;
        available[index] = enabled;
        tips[index] = tooltip;
        if (items[index] is not { } item) return;
        if (item.Data.Text != text) {
            item.Data = new(text, index, item.Data.OnSet);
            item.Init(index);
        }
        item.TooltipText = tooltip;
        if (enabled) item.Enable(); else item.Disable();
        item.Modulate = enabled ? Colors.White : new Color("999999");
    }
}
