using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;
using Sts2Headless;

namespace AlphaDefectAdvisor;

// Own separate visual nodes. The game's hover, targeting and upgrade preview
// remain free to change their own materials, selection state and card models.
internal sealed class RecommendationVisuals
{
    static readonly Color Gold = new("ffda78");
    Control? glow, target, optionMark, marked;
    NCardHighlight? source;
    NSelectionReticle? reticle;
    Choice? previous;
    readonly Dictionary<NGridCardHolder, Label> rates = new();
    Task<CardPickData>? data;
    ulong nextPoll;
    string? warning;

    static bool Live(Node? node) => GodotObject.IsInstanceValid(node) && !node!.IsQueuedForDeletion() && node.IsInsideTree();
    static void Remove(Control? node)
    {
        if (!GodotObject.IsInstanceValid(node) || node!.IsQueuedForDeletion()) return;
        node.Hide();
        node.QueueFree();
    }

    void Warn(Exception ex)
    {
        if (warning == ex.Message) return;
        warning = ex.Message;
        RecentErrors.Record("推荐高亮","切换界面后会重新读取。若持续异常，可先在设置中关闭对应高亮，并注明触发界面。",ex);
    }

    public void Clear()
    {
        ClearAdvice();
        ClearRates();
    }

    // A disabled advisor must also forget the held card. Show(null) normally
    // keeps that recommendation visible while the player is targeting.
    public void ClearAdvice()
    {
        Remove(glow); Remove(target); Remove(optionMark);
        optionMark = marked = null;
        glow = target = null;
        source = null; reticle = null; previous = null;
    }

    static NCardHolder? FindCard(Node screen, CardModel card)
    {
        if (screen is NCombatRoom)
            return NPlayerHand.Instance?.ActiveHolders.FirstOrDefault(h => ReferenceEquals(h.CardModel, card) && h.IsVisibleInTree());
        if (screen is NCardRewardSelectionScreen reward) return reward.GetCardHolder(card);
        return screen.FindChildren("*", "", true, false).OfType<NCardHolder>()
            .FirstOrDefault(h => h.IsVisibleInTree() && ReferenceEquals(h.CardModel, card));
    }

    public void Show(Choice? choice)
    {
        if (!AdvisorSettings.EnableAnalysis) { ClearAdvice(); return; }
        try {
            var screen = ActiveScreenContext.Instance.GetCurrentScreen() as Node;
            if (choice == null && previous is { Kind: ActionKind.PlayCard } && screen is NCombatRoom &&
                NPlayerHand.Instance is { InCardPlay: true } hand &&
                hand.GetChildren().OfType<NCardPlay>().Any(p =>
                    !p.IsQueuedForDeletion() && ReferenceEquals(p.Holder?.CardModel, previous.A)))
                choice = previous;
            previous = choice;
            var card = AdvisorSettings.ShowCardHighlight && screen != null && choice?.Kind is ActionKind.PlayCard or ActionKind.SelectCard or ActionKind.PickCardReward &&
                choice.A is CardModel model ? FindCard(screen, model)?.CardNode : null;
            SetGlow(card?.CardHighlight);
            Control? option = !AdvisorSettings.ShowOptionHighlight ? null : choice?.Kind switch {
                ActionKind.UsePotion or ActionKind.DiscardPotion => NRun.Instance?.GlobalUi.TopBar.PotionContainer.FindChildren("*", "", true, false).OfType<MegaCrit.Sts2.Core.Nodes.Potions.NPotionHolder>()
                    .FirstOrDefault(h => h.IsVisibleInTree() && ReferenceEquals(h.Potion?.Model, choice.A)),
                ActionKind.EventOption => screen?.FindChildren("*", "", true, false).OfType<NEventOptionButton>()
                    .FirstOrDefault(b => b.IsVisibleInTree() && b.IsEnabled && ReferenceEquals(b.Option, choice.A)),
                ActionKind.TakeReward when choice.A is PotionReward => screen?.FindChildren("*", "", true, false).OfType<NRewardButton>()
                    .FirstOrDefault(b => b.IsVisibleInTree() && ReferenceEquals(b.Reward, choice.A)),
                _ => null
            };
            SetOption(option);
            var enemy = AdvisorSettings.ShowEnemyHighlight && screen is NCombatRoom && choice?.Kind is ActionKind.PlayCard or ActionKind.UsePotion &&
                choice.B is Creature { IsEnemy: true, IsAlive: true } victim
                ? NCombatRoom.Instance?.GetCreatureNode(victim) : null;
            SetTarget(enemy?.GetNodeOrNull<NSelectionReticle>("%SelectionReticle"));
        } catch (Exception ex) { Clear(); Warn(ex); }
    }

    static Control CopyFrame(NSelectionReticle native)
    {
        var copy = (Control)native.Duplicate(0);
        copy.UniqueNameInOwner = false;
        foreach (var part in copy.FindChildren("*", "", true, false).OfType<Control>().Prepend(copy)) {
            part.MouseFilter = Control.MouseFilterEnum.Ignore;
            part.FocusMode = Control.FocusModeEnum.None;
        }
        copy.Modulate = Gold;
        copy.Show();
        return copy;
    }

    void SetOption(Control? owner)
    {
        if (owner == marked && (owner == null || Live(optionMark))) return;
        Remove(optionMark);
        marked = owner; optionMark = null;
        if (!Live(owner)) return;
        var native = NCombatRoom.Instance?.CreatureNodes.FirstOrDefault()?.GetNodeOrNull<NSelectionReticle>("%SelectionReticle");
        // The top bar keeps its own native reticle even outside combat.
        if (native == null && owner is MegaCrit.Sts2.Core.Nodes.Potions.NPotionHolder holder)
            native = holder.GetNodeOrNull<NSelectionReticle>("%SelectionReticle");
        if (native == null)
            native=NRun.Instance?.GlobalUi.TopBar.PotionContainer.FindChildren("*","",true,false)
                .OfType<NSelectionReticle>().FirstOrDefault();
        if (native != null) optionMark = CopyFrame(native);
        else {
            // Events and the top bar also exist when there is no combat scene.
            var corners = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
            corners.Resized += corners.QueueRedraw;
            corners.Draw += () => {
                foreach (int x in new[]{-1,1}) foreach (int y in new[]{-1,1}) {
                    Vector2 p = new(x < 0 ? 0 : corners.Size.X, y < 0 ? 0 : corners.Size.Y);
                    Vector2[] path = [p-new Vector2(17*x,0),p,p-new Vector2(0,17*y)];
                    corners.DrawPolyline(path,new Color("422613"),6,true);
                    corners.DrawPolyline(path,Gold,3,true);
                }
            };
            optionMark = corners;
        }
        optionMark.Name = "AdvisorOption";
        optionMark.Scale = Vector2.One;
        optionMark.ZIndex = 2;
        owner!.AddChild(optionMark);
        optionMark.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
    }

    void SetGlow(NCardHighlight? native)
    {
        if (native == source && (native == null || Live(glow))) return;
        Remove(glow);
        source = native; glow = null;
        if (!Live(native)) return;
        var mark = new NCardHighlight {
            Name = "AdvisorCardGlow", Texture = native!.Texture, ExpandMode = native.ExpandMode,
            StretchMode = native.StretchMode, Position = native.Position, Size = native.Size, Scale = native.Scale * 1.04f,
            PivotOffset = native.Size / 2, Material = (Material)native.Material.Duplicate(),
            Modulate = new Color("ffb539"), MouseFilter = Control.MouseFilterEnum.Ignore
        };
        glow = mark;
        native.GetParent().AddChild(mark);
        native.GetParent().MoveChild(mark, native.GetIndex());
        mark.AnimShow();
    }

    void SetTarget(NSelectionReticle? native)
    {
        if (native != reticle || (native != null && !Live(target))) {
            Remove(target);
            reticle = native; target = null;
            if (!Live(native)) return;
            // Copy only the game's artwork, without scripts, input or selection signals.
            target = CopyFrame(native!);
            target.Name = "AdvisorTarget";
            native!.GetParent().AddChild(target);
        }
        if (target != null && native != null) {
            target.Size = native.Size;
            target.Position = native.Position;
            target.PivotOffset = native.Size / 2;
            target.Scale = Vector2.One * 1.08f;
        }
    }

    void ClearRates()
    {
        foreach (var label in rates.Values) Remove(label);
        rates.Clear();
        data = null;
    }

    // This also works when SpireCardTuning supplies the existing checkbox.
    public void UpdateRates(RunState? run)
    {
        ulong now = Time.GetTicksMsec();
        if (now < nextPoll) return;
        nextPoll = now + 75;
        try {
            if (run == null || ActiveScreenContext.Instance.GetCurrentScreen() is not NCardRewardSelectionScreen screen ||
                screen.GetNodeOrNull<NTickbox>("UI/RewardAlternatives/RewardPreviewAnchor/ViewUpgrades")?.IsTicked != true ||
                RunSession.TryAdvicePlayer(run) is not {} me) {
                ClearRates();
                return;
            }
            data ??= CardPickData.ReadAsync();
            if (data.IsFaulted) Warn(data.Exception!.GetBaseException());
            // The game indexes acts from zero. The bundled statistics number them from one.
            int act = run.CurrentActIndex + 1;
            var totals = data.IsCompletedSuccessfully
                ? data.Result.Characters.FirstOrDefault(c => c.Id == me.Character.Id.Entry)?.ByAct.GetValueOrDefault(act) : null;
            var holders = screen.GetNode<Control>("UI/CardRow").GetChildren().OfType<NGridCardHolder>().Where(Live).ToArray();
            foreach (var old in rates.Keys.Except(holders).ToArray()) {
                Remove(rates[old]); rates.Remove(old);
            }
            foreach (var holder in holders) {
                var count = totals?.Cards.GetValueOrDefault(holder.CardModel.Id.Entry);
                string rate = !data.IsCompleted ? "…" : count is { Offered: > 0 } ? count.DisplayRate : "—";
                if (!rates.TryGetValue(holder, out var label) || !Live(label)) {
                    label = new Label { Name = "AdvisorPickRate", HorizontalAlignment = HorizontalAlignment.Center,
                        MouseFilter = Control.MouseFilterEnum.Ignore };
                    holder.AddChild(label);
                    label.AddThemeFontOverride("font", ResourceLoader.Load<Font>("res://themes/kreon_regular_shared.tres"));
                    label.ApplyLocaleFontSubstitution(FontType.Regular, "font");
                    CardDigits.Apply(label);
                    label.AddThemeFontSizeOverride("font_size", 25);
                    label.AddThemeColorOverride("font_color", Gold);
                    label.AddThemeColorOverride("font_outline_color", Colors.Black);
                    label.AddThemeConstantOverride("outline_size", 6);
                    rates[holder] = label;
                }
                label.Text = Ui.T("本幕抓取率 ", "Act pick rate ") + rate;
                var box = holder.Hitbox.GetRect();
                label.Size = new(box.Size.X, 0);
                label.Position = new(box.GetCenter().X - label.Size.X / 2, box.End.Y + 29);
            }
        } catch (Exception ex) { ClearRates(); Warn(ex); }
    }
}
