using System.Runtime.CompilerServices;
using Godot;

namespace AlphaDefectAdvisor;

// Apply after locale substitution so Chinese glyphs still use the selected game font.
internal static class CardDigits
{
    private static readonly Lazy<FontFile> Face = new(() => {
        var font = new FontFile { AllowSystemFallback = false };
        var path = Path.Combine(RuntimeFiles.Mod, "assets", "CardPickCascadiaMono.ttf");
        if (font.LoadDynamicFont(path) != Error.Ok) throw new InvalidDataException(path);
        font.Antialiasing = TextServer.FontAntialiasing.Gray;
        font.Hinting = TextServer.Hinting.Light;
        font.SubpixelPositioning = TextServer.SubpixelPositioning.Disabled;
        // STS2 disables viewport oversampling. At 4K the 1920-wide canvas is
        // stretched 2x, so the default would enlarge a 1x bitmap for every digit.
        // Set density on our face only. The game's CJK fallback has its own renderer.
        var window = ((SceneTree)Engine.GetMainLoop()).Root;
        void MatchCanvas()
        {
            var scale = window.GetStretchTransform().Scale;
            // Render fractional enlargements from the next integer atlas (e.g.
            // 1440p uses 2x). Keep 1080p pixel matched. At 900p a 1.5x atlas
            // preserves thin strokes without the aliasing of a large downscale.
            float zoom = Math.Max(scale.X, scale.Y);
            float density = zoom < 1f ? (zoom >= 0.75f ? 1.5f : 1f) : MathF.Ceiling(zoom);
            if (font.Oversampling != density) font.Oversampling = density;
        }
        MatchCanvas();
        window.SizeChanged += MatchCanvas;
        return font;
    });
    private static readonly ConditionalWeakTable<Font, FontVariation> Cache = new();
    private static FontFile Mono => Face.Value;

    internal static void Apply(Control control, string key = "font")
    {
        control.TextureFilter = CanvasItem.TextureFilterEnum.Linear;
        control.AddThemeFontOverride(key, Mixed(control.GetThemeFont(key)));
    }

    // Report headings mix capitals and Han glyphs at 36 and 24 px. Align their
    // ink centres in em units, keeping the shared atlas and other HUD styles intact.
    private static readonly ConditionalWeakTable<Font, FontVariation> ReportFaces = new();
    internal static void ApplyReport(Control control)
    {
        if (!Ui.Chinese) { Apply(control); return; }
        control.TextureFilter = CanvasItem.TextureFilterEnum.Linear;
        control.AddThemeFontOverride("font", ReportFaces.GetValue(control.GetThemeFont("font"),
            font => new FontVariation { BaseFont = Mono, BaselineOffset = -0.04f,
                VariationEmbolden = 0.035f, Fallbacks = [font] }));
    }

    internal static Font Mixed(Font original)
    {
        if (original == Mono || original is FontVariation v && v.BaseFont == Mono) return original;
        return Cache.GetValue(original, font => new FontVariation { BaseFont = Mono, BaselineOffset = -0.085f, VariationEmbolden = 0.035f, Fallbacks = [font] });
    }

}
