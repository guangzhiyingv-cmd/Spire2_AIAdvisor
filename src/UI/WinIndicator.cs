using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace AlphaDefectAdvisor;

// A sibling stays visible when the player hides the native timer during combat.
internal sealed class WinIndicator
{
    Label? label;
    Control? timer;

    internal void Show(double? value)
    {
        var top=NRun.Instance?.GlobalUi?.TopBar;
        if(!AdvisorSettings.EnableAnalysis || !AdvisorSettings.ShowWinEstimate || value==null || top?.Timer==null) {
            if(GodotObject.IsInstanceValid(label)) label!.Hide();
            return;
        }
        if(timer!=top.Timer || !GodotObject.IsInstanceValid(label)) {
            if(GodotObject.IsInstanceValid(label)) label!.QueueFree();
            timer=top.Timer;
            label=new Label {Name="AdvisorWin",MouseFilter=Control.MouseFilterEnum.Ignore,
                HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center,
                Size=new Vector2(246,54)};
            top.AddChild(label);
            label.AddThemeFontOverride("font",GD.Load<Font>("res://themes/kreon_regular_shared.tres"));
            label.ApplyLocaleFontSubstitution(FontType.Regular,"font");
            CardDigits.Apply(label);
            label.AddThemeFontSizeOverride("font_size",31);
            label.AddThemeColorOverride("font_color",new Color("8ce786"));
            label.AddThemeColorOverride("font_outline_color",new Color("102215"));
            label.AddThemeConstantOverride("outline_size",5);
        }
        string text=Ui.T("胜率 ","Win ")+$"{value.Value*100:F1}%";
        if(label!.Text!=text) label.Text=text;
        var p=top.GetGlobalTransform().AffineInverse()*timer!.GetGlobalTransform();
        label.Position=(p*new Vector2(0,timer.Size.Y/2)-new Vector2(label.Size.X+36,label.Size.Y/2)).Round();
        label.Show();
    }
}
