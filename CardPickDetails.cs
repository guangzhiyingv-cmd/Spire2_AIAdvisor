using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace AlphaDefectAdvisor;

internal sealed partial class CardPickDetails : NSubmenu
{
    internal required CardModel[] Cards { get; init; }
    internal required int Index { get; set; }
    internal required bool ViewUpgrades { get; init; }
    internal PickCharacter? Character { get; init; }
    internal required Action<RichTextLabel> FormatNote { get; init; }
    internal required Action<RichTextLabel, CardModel> SetNote { get; init; }

    private readonly RichTextLabel note = new() { Name = "AdvisorPickStatistics" };
    private readonly CardPickTrend trend = new();
    private readonly NTickbox upgrade = new() { Name = "Upgrade" };
    private readonly Button previous = new() { Name = "Previous", Text = "‹" };
    private readonly Button next = new() { Name = "Next", Text = "›" };
    private readonly Control tipsAnchor = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly Label fallback = new() {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        AutowrapMode = TextServer.AutowrapMode.WordSmart, MouseFilter = MouseFilterEnum.Ignore
    };
    private HBoxContainer upgradeRow = null!;
    private NCard? art;
    private bool followListUpgrade;
    public override Control InitialFocusedControl => upgradeRow.Visible ? upgrade : _backButton;

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var background = new ColorRect { Color = new("101a22fa") };
        AddChild(background);
        background.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        background.GuiInput += e => {
            if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false }) _stack.Pop();
        };
        FormatNote(note);
        Place(note, .04f, .025f, .96f, .12f);
        Place(trend, .035f, .26f, .30f, .59f);
        trend.ApplyLocaleFontSubstitution(FontType.Regular, "font");
        Place(fallback, .32f, .18f, .68f, .80f);
        fallback.AddThemeFontSizeOverride("font_size", 28);
        fallback.ApplyLocaleFontSubstitution(FontType.Regular, "font");
        Place(tipsAnchor, .695f, .26f, .695f, .26f);
        var controls = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        controls.AddThemeConstantOverride("separation", 24);
        Place(controls, .25f, .88f, .75f, .97f);
        void AddArrow(Button button) {
            controls.AddChild(button);
            button.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            button.CustomMinimumSize = new(64, 54);
            button.AddThemeFontSizeOverride("font_size", 36);
            button.ApplyLocaleFontSubstitution(FontType.Regular, "font");
        }
        AddArrow(previous);
        upgradeRow = CardPickScreen.AddUpgradeToggle(controls, upgrade);
        AddArrow(next);
        previous.Pressed += Previous;
        next.Pressed += Next;
        upgrade.Toggled += _ => { followListUpgrade = false; RenderCard(); };
        var back = GD.Load<PackedScene>("res://scenes/ui/back_button.tscn").Instantiate<NBackButton>();
        back.Name = "BackButton";
        back.Position += new Vector2(0, -26 - back.OffsetBottom);
        AddChild(back);
        ConnectSignals();
        Resized += FitCard;
    }

    private void Place(Control node, float left, float top, float right, float bottom)
    {
        AddChild(node);
        node.SetAnchorAndOffset(Side.Right, right, 0);
        node.SetAnchorAndOffset(Side.Bottom, bottom, 0);
        node.SetAnchorAndOffset(Side.Left, left, 0);
        node.SetAnchorAndOffset(Side.Top, top, 0);
    }

    internal void Prepare()
    {
        followListUpgrade = ViewUpgrades;
        SelectCard();
    }

    private void Previous() { if (Index > 0) { Index--; SelectCard(); } }
    private void Next() { if (Index + 1 < Cards.Length) { Index++; SelectCard(); } }

    private void SelectCard()
    {
        var source = Cards[Index];
        previous.Disabled = Index == 0;
        next.Disabled = Index == Cards.Length - 1;
        upgradeRow.Visible = source.IsUpgradable;
        upgrade.IsTicked = followListUpgrade && source.IsUpgradable;
        trend.SetCard(Character, source.Id.Entry);
        RenderCard();
    }

    private void RenderCard()
    {
        // Populate the native card while hidden. A failed render must never expose
        // the editor's "Broken Card" template or the previously selected card.
        var source = Cards[Index];
        art?.Hide();
        fallback.Hide();
        var model = source;
        try {
            model = CardPickScreen.PreviewModel(source, upgrade.IsTicked);
            if (art == null) {
                art = PreloadManager.Cache.GetScene("res://scenes/cards/card.tscn").Instantiate<NCard>();
                art.Name = "Card";
                art.Hide();
                art.MouseBehaviorRecursive = MouseBehaviorRecursiveEnum.Disabled;
                AddChild(art);
            }
            art.Model = model;
            if (model.IsUpgraded) art.ShowUpgradePreview();
            else art.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
            FitCard();
            art.Show();
        } catch (Exception ex) {
            GD.PushWarning($"[AI Decision Tutor] Card detail {source.Id}: {ex}");
            fallback.Text = model.Title;
            try { fallback.Text += "\n\n" + model.GetDescriptionForPile(PileType.None); }
            catch (Exception descriptionError) {
                GD.PushWarning($"[AI Decision Tutor] Card description {source.Id}: {descriptionError.Message}");
            }
            fallback.Show();
        }
        SetNote(note, model);
#if !STS2_STABLE
        if (art is { Visible: true }) {
            // UpdateVisuals already assigned the standard portrait. Keep it if the
            // optional large portrait is unavailable.
            try { if (model.BigPortrait is { } portrait) art.SetPortraitTexture(portrait); }
            catch (Exception ex) { GD.PushWarning($"[AI Decision Tutor] Large portrait {source.Id}: {ex.Message}"); }
        }
#endif
        if (IsVisibleInTree()) ShowTips();
    }

    private void FitCard()
    {
        if (art == null) return;
        art.Scale = Vector2.One * Math.Min(Size.Y * .70f / 425f, Size.X * .36f / 310f);
        art.Position = Size * new Vector2(.5f, .49f);
    }

    private void ShowTips()
    {
        NHoverTipSet.Remove(this);
        if (art is not { Visible: true, Model: { } model }) return;
        try {
            NHoverTipSet.CreateAndShow(this, model.HoverTips)?.SetAlignment(tipsAnchor, HoverTipAlignment.Right);
        } catch (Exception ex) {
            GD.PushWarning($"[AI Decision Tutor] Card keywords {model.Id}: {ex.Message}");
        }
    }

    public override void OnSubmenuShown()
    {
        ShowTips();
#if STS2_STABLE
        NHotkeyManager.Instance?.PushHotkeyPressedBinding(MegaInput.left, Previous);
        NHotkeyManager.Instance?.PushHotkeyPressedBinding(MegaInput.right, Next);
#else
        NHotkeyManager.Instance?.PushHotkeyPressedBinding(MegaInput.left, this, Previous);
        NHotkeyManager.Instance?.PushHotkeyPressedBinding(MegaInput.right, this, Next);
#endif
    }

    public override void OnSubmenuHidden()
    {
#if STS2_STABLE
        NHotkeyManager.Instance?.RemoveHotkeyPressedBinding(MegaInput.left, Previous);
        NHotkeyManager.Instance?.RemoveHotkeyPressedBinding(MegaInput.right, Next);
#else
        NHotkeyManager.Instance?.RemoveHotkeyPressedBinding(MegaInput.left, this, Previous);
        NHotkeyManager.Instance?.RemoveHotkeyPressedBinding(MegaInput.right, this, Next);
#endif
        NHoverTipSet.Remove(this);
    }

    public override void OnSubmenuClosed()
    {
        base.OnSubmenuClosed();
        QueueFree();
    }
}
