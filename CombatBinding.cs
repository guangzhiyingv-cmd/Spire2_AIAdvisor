using BaseLib.Config.UI;
using Godot;
using Godot.NativeInterop;

namespace AlphaDefectAdvisor;

internal sealed partial class AdvisorSettings
{
    void AddHotkey(Control container, bool fullRun)
    {
        string id = fullRun ? "FullRunHotkey" : "CombatHotkey";
        int defaultKey = fullRun ? CombatBinding.DefaultFullKey : CombatBinding.DefaultKey;
        string caption = fullRun ? MegaCrit.Sts2.Core.Localization.LocManager.Instance?.Language switch {
            "zhs" => "全程接管快捷键", "zht" => "全程接管快捷鍵", _ => "Full-run autopilot shortcut"
        } : GetLabelText("CombatHotkey");
        var row = new CombatBinding { Name = id+"Row", CustomMinimumSize = new(0, 66) };
        row.AddThemeConstantOverride("separation", 12);
        var title = CreateRawLabelControl(caption, 28);
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(title);
        var record = CreateRawButtonControl(CombatBinding.DisplayName(fullRun), row.ToggleCapture);
        record.Name = id+"Record";
        record.CustomMinimumSize = new(350, 58);
        record.GetNode<Label>("Label").AddThemeFontSizeOverride("font_size", 24);
        row.AddChild(record);
        var reset = CreateRawButtonControl(GetLabelText("CombatHotkeyReset").Replace("F8", OS.GetKeycodeString((Key)defaultKey)), () => row.SetBinding(defaultKey));
        reset.Name = id+"Reset";
        reset.CustomMinimumSize = new(200, 58);
        reset.GetNode<Label>("Label").AddThemeFontSizeOverride("font_size", 24);
        row.AddChild(reset);
        row.Configure(record, reset, fullRun, GetLabelText("CombatHotkeyCapture"), code => {
            int oldKey = CombatBinding.KeyFor(fullRun);
            // Swap when a player assigns the other mode's shortcut, including on reset.
            if (fullRun) {
                if (code == CombatHotkey) CombatHotkey = oldKey;
                FullRunHotkey = code;
            } else {
                int otherKey = FullRunHotkey;
                CombatHotkey = code;
                FullRunHotkey = code == otherKey ? oldKey : otherKey;
            }
            Save();
            ConfigReloaded();
        });
        OnConfigReloaded += row.Refresh;
        row.TreeExiting += () => OnConfigReloaded -= row.Refresh;
        container.AddChild(row);
    }
}

internal sealed partial class CombatBinding : HBoxContainer
{
    // The mod is built against the game's managed assemblies. Node's native event
    // dispatcher queries these C# callback names before invoking the overrides.
    static readonly StringName ReadyCallback = nameof(_Ready), ExitCallback = nameof(_ExitTree), InputCallback = nameof(_Input);
    protected override bool HasGodotClassMethod(in godot_string_name method) =>
        method == ReadyCallback || method == ExitCallback || method == InputCallback || base.HasGodotClassMethod(in method);

    internal const int DefaultFullKey = (int)Key.F7;
    internal const int DefaultKey = (int)Key.F8;
    const int CodeMask = (int)KeyModifierMask.CodeMask;
    const int Modifiers = (int)(KeyModifierMask.MaskCtrl | KeyModifierMask.MaskShift |
        KeyModifierMask.MaskAlt | KeyModifierMask.MaskMeta);
    static readonly HashSet<CombatBinding> Rows = [];
    static CombatBinding? recording;
    static ulong consumedEvent;
    NConfigButton recordButton = null!, resetButton = null!;
    bool fullBinding;
    string prompt = "";
    Action<int> save = null!;
    Key awaitRelease;

    internal static bool Capturing => recording != null;
    internal static int KeyFor(bool fullRun) => fullRun ? AdvisorSettings.FullRunHotkey : AdvisorSettings.CombatHotkey;
    internal static string DisplayName(bool fullRun) => OS.GetKeycodeString((Key)KeyFor(fullRun));
    internal static bool IsValid(int chord)
    {
        var key = (Key)(chord & CodeMask);
        return (chord & ~(Modifiers | CodeMask)) == 0 && Enum.IsDefined(key) &&
            key is not (Key.None or Key.Unknown or Key.Escape or Key.Ctrl or Key.Shift or Key.Alt or Key.Meta or Key.Hyper);
    }

    static int Chord(InputEventKey key) => (int)(key.Keycode != Key.None
        ? key.GetKeycodeWithModifiers() : key.GetPhysicalKeycodeWithModifiers());

    internal static bool Matches(InputEventKey key, bool fullRun = false) => key.Pressed && !key.Echo && !Capturing &&
        Chord(key) == KeyFor(fullRun) && key.GetInstanceId() != consumedEvent &&
        !Rows.Any(row => row.IsVisibleInTree());

    internal void Configure(NConfigButton record, NConfigButton reset, bool fullRun, string capturePrompt, Action<int> store)
    {
        fullBinding = fullRun;
        recordButton = record;
        resetButton = reset;
        prompt = capturePrompt;
        save = store;
    }

    public override void _Ready()
    {
        Rows.Add(this);
        SetProcessInput(false);
        recordButton.FocusExited += OnFocusLost;
        GetWindow().FocusExited += OnFocusLost;
        VisibilityChanged += OnVisibilityChanged;
        Refresh();
    }

    public override void _ExitTree()
    {
        recordButton.FocusExited -= OnFocusLost;
        GetWindow().FocusExited -= OnFocusLost;
        VisibilityChanged -= OnVisibilityChanged;
        if (recording == this) recording = null;
        Rows.Remove(this);
    }

    void OnVisibilityChanged()
    {
        if (!IsVisibleInTree()) OnFocusLost();
    }

    void OnFocusLost()
    {
        awaitRelease = Key.None;
        Cancel();
        SetProcessInput(false);
    }

    internal void ToggleCapture()
    {
        if (recording == this) { Cancel(); return; }
        recording?.Cancel();
        recording = this;
        recordButton.GrabFocus();
        SetProcessInput(true);
        Refresh();
    }

    void Cancel()
    {
        if (recording != this) return;
        recording = null;
        SetProcessInput(awaitRelease != Key.None);
        Refresh();
    }

    internal void SetBinding(int code)
    {
        Cancel();
        save(code);
    }

    internal void Refresh()
    {
        string text = recording == this ? prompt : DisplayName(fullBinding);
        recordButton.GetNode<Label>("Label").Text = text;
        recordButton.TooltipText = text;
        if (KeyFor(fullBinding) != (fullBinding ? DefaultFullKey : DefaultKey) || recording == this) resetButton.Enable();
        else resetButton.Disable();
    }

    public override void _Input(InputEvent input)
    {
        if (input is InputEventMouseButton { Pressed: true } mouse && recording == this) {
            var local = recordButton.GetGlobalTransformWithCanvas().AffineInverse() * mouse.Position;
            if (!new Rect2(Vector2.Zero, recordButton.Size).HasPoint(local)) Cancel();
            return;
        }
        if (input is not InputEventKey key) return;
        var baseKey = (Key)(Chord(key) & CodeMask);
        if (awaitRelease != Key.None && baseKey == awaitRelease) {
            GetViewport().SetInputAsHandled();
            if (!key.Pressed) { awaitRelease = Key.None; SetProcessInput(recording == this); }
            return;
        }
        if (recording != this || !IsVisibleInTree()) return;
        GetViewport().SetInputAsHandled();
        if (!key.Pressed || key.Echo) return;
        int chord = Chord(key);
        if (baseKey != Key.Escape && !IsValid(chord)) return;
        // The window signal and control input can run in either order. Consume the
        // accepted press and its release, including Escape used to cancel recording.
        consumedEvent = key.GetInstanceId();
        awaitRelease = baseKey;
        if (baseKey == Key.Escape) Cancel(); else SetBinding(chord);
    }
}
