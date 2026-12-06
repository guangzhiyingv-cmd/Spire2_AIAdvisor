using System.Text.Json;
using BaseLib.Config;
using Godot;

namespace AlphaDefectAdvisor;

internal enum ModelFamily { SpireNet, AlphaDefect }

internal sealed partial class AdvisorSettings
{
    [ConfigHideInUI] public static ModelFamily IroncladModel { get; set; } = ModelFamily.SpireNet;
    [ConfigHideInUI] public static ModelFamily SilentModel { get; set; } = ModelFamily.SpireNet;
    [ConfigHideInUI] public static ModelFamily DefectModel { get; set; } = ModelFamily.SpireNet;
    [ConfigHideInUI] public static ModelFamily FoolModel { get; set; } = ModelFamily.SpireNet;
    [ConfigHideInUI] public static ModelFamily RegentModel { get; set; } = ModelFamily.SpireNet;
    [ConfigHideInUI] public static ModelFamily NecrobinderModel { get; set; } = ModelFamily.SpireNet;

    // Older installs may have chosen specific AlphaDefect checkpoint files.
    [ConfigHideInUI] public static string Ironclad { get; set; } = "";
    [ConfigHideInUI] public static string Silent { get; set; } = "";
    [ConfigHideInUI] public static string Defect { get; set; } = "";
    [ConfigHideInUI] public static string Fool { get; set; } = "";
    [ConfigHideInUI] public static string Regent { get; set; } = "";
    [ConfigHideInUI] public static string Necrobinder { get; set; } = "";
    [ConfigHideInUI, ConfigIgnoreRestoreDefaults] public static bool UpdatedDefaults { get; set; }

    [ConfigHideInUI, ConfigIgnoreRestoreDefaults] public static bool SixRoleDefaults { get; set; } = true;

    sealed record RoleConfig(string Name, bool SupportsSpireNet, Func<ModelFamily> Get, Action<ModelFamily> Set, Func<string> CustomPath);
    static readonly Dictionary<string, RoleConfig> RoleConfigs = new(StringComparer.Ordinal) {
        ["IRONCLAD"] = new(nameof(Ironclad), true, () => IroncladModel, v => IroncladModel = v, () => Ironclad),
        ["SILENT"] = new(nameof(Silent), true, () => SilentModel, v => SilentModel = v, () => Silent),
        ["DEFECT"] = new(nameof(Defect), true, () => DefectModel, v => DefectModel = v, () => Defect),
        ["FOOL"] = new(nameof(Fool), true, () => FoolModel, v => FoolModel = v, () => Fool),
        ["REGENT"] = new(nameof(Regent), true, () => RegentModel, v => RegentModel = v, () => Regent),
        ["NECROBINDER"] = new(nameof(Necrobinder), true, () => NecrobinderModel, v => NecrobinderModel = v, () => Necrobinder)
    };

    // BaseLib rewrites missing fields in its constructor. Migrate all six choices
    // atomically first, including when the previous configuration had custom files.
    internal static AdvisorSettings Open()
    {
        string path = Path.Combine(OS.GetUserDataDir(), "mod_configs", "AlphaDefectAdvisor.cfg");
        if (File.Exists(path)) {
            try { MigrateChoices(path); }
            catch (JsonException) { } // BaseLib handles broken files and preserves a backup.
        }
        var settings = new AdvisorSettings();
        if (!UpdatedDefaults) {
            if (Transparency == 4) Transparency = 20;
            UpdatedDefaults = true;
            settings.Save();
        }
        return settings;
    }

    static void MigrateChoices(string path)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
        if (values == null) return;
        bool hasGlobal = bool.TryParse(values.GetValueOrDefault("UseAlphaDefect"), out bool oldGlobal);
        bool changed = values.Remove("UseAlphaDefect");
        // These roles previously offered only AlphaDefect. Migrate that forced default once.
        if (!values.ContainsKey(nameof(SixRoleDefaults))) {
            foreach (string name in new[] { nameof(Regent), nameof(Necrobinder) })
                if (!oldGlobal && string.IsNullOrEmpty(values.GetValueOrDefault(name)))
                    values[name + "Model"] = "SpireNet";
            values[nameof(SixRoleDefaults)] = "True";
            changed = true;
        }
        foreach (var role in RoleConfigs.Values) {
            bool useLegacy = !role.SupportsSpireNet ||
                (hasGlobal ? oldGlobal : !string.IsNullOrEmpty(values.GetValueOrDefault(role.Name)));
            changed |= values.TryAdd(role.Name + "Model", useLegacy ? "AlphaDefect" : "SpireNet");
        }
        if (!changed) return;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try {
            File.WriteAllText(temp, JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        } finally { File.Delete(temp); }
    }

    internal static bool SpireNetSupports(string role) => RoleConfigs.TryGetValue(role, out var cfg) && cfg.SupportsSpireNet;

    internal static string SelectedFamily(string role) =>
        SpireNetSupports(role) && RoleConfigs[role].Get() == ModelFamily.SpireNet ? "spirenet" : "alphadefect";

    internal static string? LegacyPath(string role)
    {
        if (!RoleConfigs.TryGetValue(role, out var config)) return null;
        string custom = config.CustomPath();
        return custom.Length > 0 && File.Exists(custom) ? custom : LegacyModels.TryPath(role);
    }

    internal static InferenceOptions? Options(string role)
    {
        if (!RoleConfigs.ContainsKey(role)) return null;
        int threads = Math.Clamp(Threads, 0, 32);
        if (SelectedFamily(role) == "spirenet") return new(threads, "spirenet", "");
        return LegacyPath(role) is { } path ? new(threads, "alphadefect", path) : null;
    }

    sealed class Transfer
    {
        public readonly CancellationTokenSource Cancellation = new();
        public int Percent;
    }
    static readonly Dictionary<string, Transfer> Transfers = new();
    static readonly Dictionary<string, string> Errors = new();
    internal static int? DownloadProgress(string role) => Transfers.GetValueOrDefault(role)?.Percent;
    internal static string? DownloadError(string role) => Errors.GetValueOrDefault(role);
    internal static bool Scanning { get; private set; } = true;
    static event Action? AvailabilityChanged;

    internal static async void CheckInstalled()
    {
        try { await LegacyModels.InitializeAsync(); }
        catch (Exception ex) { RecentErrors.Record("可选模型扫描","可先使用 SpireNet。检查模型目录和磁盘空间后重启。",ex); }
        finally { Scanning = false; AvailabilityChanged?.Invoke(); }
    }

    internal void ChooseFamily(string role, string family)
    {
        if (!RoleConfigs.TryGetValue(role, out var config)) return;
        if (family == "spirenet" && config.SupportsSpireNet) {
            if (Transfers.Remove(role, out var pending)) pending.Cancellation.Cancel();
            Errors.Remove(role);
            SetSelection(config, ModelFamily.SpireNet);
        } else if (family == "alphadefect") {
            if (Transfers.ContainsKey(role)) return;
            Errors.Remove(role);
            if (LegacyPath(role) != null) {
                SetSelection(config, ModelFamily.AlphaDefect);
                return;
            }
            var transfer = new Transfer();
            Transfers.Add(role, transfer);
            AvailabilityChanged?.Invoke();
            _ = DownloadForRole(role, config, transfer);
        }
    }

    void SetSelection(RoleConfig config, ModelFamily family)
    {
        if (config.Get() != family) {
            config.Set(family);
            Save();
        }
        ConfigReloaded();
    }

    // This method starts on Godot's main thread. Its continuations and the Progress
    // callbacks use the same context even if the settings menu was closed meanwhile.
    async Task DownloadForRole(string role, RoleConfig config, Transfer transfer)
    {
        bool Current() => Transfers.GetValueOrDefault(role) == transfer;
        var progress = new Progress<int>(value => {
            if (Current() && transfer.Percent != value) {
                transfer.Percent = value;
                AvailabilityChanged?.Invoke();
            }
        });
        try {
            await LegacyModels.DownloadAsync(role, progress, transfer.Cancellation.Token);
            if (Current()) SetSelection(config, ModelFamily.AlphaDefect);
        } catch (OperationCanceledException) when (transfer.Cancellation.IsCancellationRequested) {
        } catch (Exception ex) {
            if (Current()) {
                RecentErrors.Record(role+" 可选模型下载","检查网络、磁盘空间后重新选择该模型，也可以切回 SpireNet。",ex);
                Errors[role] = Ui.T("请检查网络和磁盘后重试，或切回 SpireNet。仍失败请反馈设置中的「最近报错」。","Check network and disk space, or use SpireNet. See Recent errors.");
            }
        } finally {
            if (Current()) Transfers.Remove(role);
            transfer.Cancellation.Dispose();
            AvailabilityChanged?.Invoke();
        }
    }

    protected override void RestoreDefaultsNoConfirm()
    {
        foreach (var transfer in Transfers.Values) transfer.Cancellation.Cancel();
        Transfers.Clear();
        Errors.Clear();
        base.RestoreDefaultsNoConfirm();
    }
}
