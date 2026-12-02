using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;

namespace AlphaDefectAdvisor;

[HarmonyPatch(typeof(NCardRewardSelectionScreen))]
internal static class RewardUpgradePreview
{
    // The game initializes all enabled mods synchronously before deferred calls run.
    // Let the original [自用] mod own its preview if the player has both installed.
    internal static void Install() => Callable.From(InstallAfterModsLoad).CallDeferred();

    private static void InstallAfterModsLoad()
    {
        var refresh = AccessTools.Method(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.RefreshOptions));
        var existing = Harmony.GetPatchInfo(refresh);
        if (existing?.Postfixes.Any(p => p.PatchMethod.DeclaringType?.FullName == "SpireCardTuning.RewardUpgradePreview"
            || p.PatchMethod.DeclaringType == typeof(RewardUpgradePreview)) == true) return;
        new Harmony("local.alphadefect.advisor.reward-preview")
            .CreateClassProcessor(typeof(RewardUpgradePreview)).Patch();
    }

    private const string TogglePath = "RewardPreviewAnchor/ViewUpgrades";
    private const float BoxSize = 64f;
    private const float ButtonGap = 48f;

    [HarmonyPostfix, HarmonyPatch(nameof(NCardRewardSelectionScreen.RefreshOptions))]
    private static void Refresh(NCardRewardSelectionScreen __instance)
    {
        var buttons = __instance.GetNode<HBoxContainer>("UI/RewardAlternatives");
        var row = __instance.GetNode<Control>("UI/CardRow");
        var toggle = buttons.GetNodeOrNull<NTickbox>(TogglePath);
        if (toggle == null)
        {
            // A Node2D moves with the button row without occupying an HBox layout slot.
            var anchor = new Node2D { Name = "RewardPreviewAnchor" };
            buttons.AddChild(anchor);
            toggle = new NTickbox {
                Name = "ViewUpgrades", Size = Vector2.One * BoxSize,
                FocusMode = Control.FocusModeEnum.All,
                MouseFilter = Control.MouseFilterEnum.Stop,
                TooltipText = new LocString("card_selection", "VIEW_UPGRADES").GetFormattedText()
            };
            var visuals = GD.Load<PackedScene>("res://scenes/ui/tickbox.tscn").Instantiate<Control>();
            toggle.AddChild(visuals);
            visuals.Owner = toggle;
            visuals.UniqueNameInOwner = true;
            anchor.AddChild(toggle);
            toggle.IsTicked = false;
            toggle.Connect(NTickbox.SignalName.Toggled, Callable.From<NTickbox>(box => ShowUpgrades(row, box.IsTicked)));
            void Align()
            {
                var actions = buttons.GetChildren().OfType<NCardRewardAlternativeButton>().Where(b => !b.IsQueuedForDeletion());
                float left = actions.Select(b => b.Position.X).DefaultIfEmpty((buttons.Size.X - 276f) / 2f).Min();
                anchor.Position = new Vector2(left - ButtonGap - BoxSize, (buttons.Size.Y - BoxSize) / 2f);
            }
            buttons.SortChildren += Align;
            Align();
        }

        var holders = row.GetChildren().OfType<NGridCardHolder>().Where(h => !h.IsQueuedForDeletion()).ToArray();
        if (holders.Length > 0)
        {
            toggle.FocusNeighborTop = holders[holders.Length / 2].GetPath();
            foreach (var holder in holders)
                holder.FocusNeighborBottom = toggle.GetPath();
        }
        ShowUpgrades(row, toggle.IsTicked);
    }

    private static void ShowUpgrades(Control row, bool enabled)
    {
        foreach (var holder in row.GetChildren().OfType<NGridCardHolder>().Where(h => !h.IsQueuedForDeletion()))
            holder.SetIsPreviewingUpgrade(enabled && holder.CardModel.IsUpgradable);
    }

    [HarmonyPrefix, HarmonyPatch("SelectCard")]
    private static void RestoreClaimedCard(NCardRewardSelectionScreen __instance, NCardHolder cardHolder)
    {
        // The game reuses the selected card's visual for its flight into the deck.
        if (cardHolder is NGridCardHolder holder && __instance.GetNodeOrNull<NTickbox>("UI/RewardAlternatives/" + TogglePath)?.IsTicked == true)
            holder.SetIsPreviewingUpgrade(false);
    }
}
