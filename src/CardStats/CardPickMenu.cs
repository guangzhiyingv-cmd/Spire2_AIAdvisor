using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Runs;

namespace AlphaDefectAdvisor;

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
internal static class CardPickMenu
{
    internal static string LocalText(string simplified, string traditional, string english) =>
        LocManager.Instance?.Language switch { "zhs" => simplified, "zht" => traditional, _ => english };
    internal static string Caption => LocalText("卡牌选取率查询", "卡牌選取率查詢", "Card pick rates");

    internal static void Install()
    {
        var harmony = new Harmony("local.alphadefect.advisor.card-pick-rates");
        harmony.CreateClassProcessor(typeof(CardPickMenu)).Patch();
        harmony.CreateClassProcessor(typeof(CardPickPauseMenu)).Patch();
        Callable.From(() => { if (NGame.Instance?.MainMenu is { } menu && menu.IsNodeReady()) AddEntry(menu); }).CallDeferred();
    }

    [HarmonyPostfix]
    private static void AddEntry(NMainMenu __instance)
    {
        var group = __instance.GetNode<Control>("MainMenuTextButtons");
        if (group.HasNode("AdvisorCardPickRates")) return;
        _ = CardPickData.ReadAsync();
        var source = group.GetNode<NMainMenuTextButton>("CompendiumButton");
        var entry = (NMainMenuTextButton)source.Duplicate((int)Node.DuplicateFlags.Scripts);
        entry.Name = "AdvisorCardPickRates";
        group.AddChild(entry);
        group.MoveChild(entry, source.GetIndex() + 1);
        entry.Show();
        entry.Enable();
        void Localize()
        {
            if (entry.label == null) return;
            entry.label.Text = Caption;
            entry.label.ApplyLocaleFontSubstitution(FontType.Regular, "font");
            // The English caption is longer than the built-in main menu entries.
            entry.CustomMinimumSize = new(Math.Max(source.CustomMinimumSize.X,entry.label.GetMinimumSize().X), source.CustomMinimumSize.Y);
        }
        Localize();
        var locale = LocManager.Instance;
        locale?.SubscribeToLocaleChange(Localize);
        entry.TreeExiting += () => locale?.UnsubscribeToLocaleChange(Localize);
        entry.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => Open(__instance.SubmenuStack)));
    }

    internal static void Open(NSubmenuStack stack, string? characterId = null)
    {
        if (stack.Peek() is CardPickScreen) return;
        var screen = new CardPickScreen { Name = "AdvisorCardPickScreen", Visible = false, InitialRole = characterId };
        stack.AddChild(screen);
        // Godot logs _Ready exceptions inside AddChild and returns to the caller.
        if (!screen.Initialized) {
            screen.QueueFree();
            return;
        }
        screen.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        stack.Push(screen);
    }
}

[HarmonyPatch(typeof(NPauseMenu), nameof(NPauseMenu.OnSubmenuOpened))]
internal static class CardPickPauseMenu
{
    [HarmonyPostfix]
    private static void AddEntry(NPauseMenu __instance)
    {
        // The game reuses its pause menu. Use the current settings button's parent
        // so a rebuilt or wrapped button list gets its entry the next time it opens.
        var settings = __instance._settingsButton;
        var group = settings.GetParent();
        if (group.GetNodeOrNull<NPauseMenuButton>("AdvisorCardPickRates") is { } existing) {
            existing.Show();
            existing.Enable();
            return;
        }
        var compendium = __instance._compendiumButton;
        var entry = (NPauseMenuButton)settings.Duplicate((int)Node.DuplicateFlags.Scripts);
        entry.Name = "AdvisorCardPickRates";
        var image = entry.GetNode<TextureRect>("ButtonImage");
        if (image.Material is { } material) image.Material = (Material)material.Duplicate();
        group.AddChild(entry);
        group.MoveChild(entry, settings.GetIndex() + 1);
        entry.Show();
        entry.Enable();
        entry.FocusNeighborLeft = entry.FocusNeighborRight = entry.GetPath();
        entry.FocusNeighborTop = settings.GetPath();
        entry.FocusNeighborBottom = compendium.GetPath();
        settings.FocusNeighborBottom = compendium.FocusNeighborTop = entry.GetPath();

        var label = entry.GetNode<MegaLabel>("Label");
        void Localize() => label.SetTextAutoSize(CardPickMenu.Caption);
        Localize();
        var locale = LocManager.Instance;
        locale?.SubscribeToLocaleChange(Localize);
        entry.TreeExiting += () => locale?.UnsubscribeToLocaleChange(Localize);
        entry.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => {
            var role = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())?.Character.Id.Entry;
            CardPickMenu.Open(__instance.GetParent<NSubmenuStack>(), role);
        }));
    }
}
