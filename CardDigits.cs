using System.Runtime.CompilerServices;
using Godot;

namespace AlphaDefectAdvisor;

// Used only for the in-run advisor overlay. Settings use the native control fonts.
internal static class CardDigits
{
    private static readonly Lazy<FontFile> Face = new(() => {
        var font = new FontFile { AllowSystemFallback = false };
        var path = Path.Combine(RuntimeFiles.Mod, "assets", "CardPickCascadiaMono.ttf");
        if (font.LoadDynamicFont(path) != Error.Ok) throw new InvalidDataException(path);
        return font;
    });
    private static readonly ConditionalWeakTable<Font, FontVariation> Cache = new();
    private static FontFile Mono => Face.Value;

    internal static Font Mixed(Font original)
    {
        if (original == Mono || original is FontVariation v && v.BaseFont == Mono) return original;
        return Cache.GetValue(original, font => new FontVariation { BaseFont = Mono, Fallbacks = [font] });
    }

}
