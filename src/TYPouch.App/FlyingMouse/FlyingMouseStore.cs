using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using TYPouch.FlyingMouse;

namespace TYPouch.App.FlyingMouse;

public sealed class FlyingMousePreferences
{
    public bool Enabled { get; set; }
    public bool Host { get; set; } = true;
    public string AdapterId { get; set; } = "";
    public string AdapterAddress { get; set; } = "";
    public bool Keyboard { get; set; } = true;
    public bool ClipboardContent { get; set; } = true;
    public bool ClipboardFiles { get; set; } = true;
    public string CacheDirectory { get; set; } = "";
    public string[] PreviousCacheDirectories { get; set; } = [];
    public bool ConfirmEachConnection { get; set; }
    public bool ExperimentalGestures { get; set; } = true;
    public bool ShowControlIndicator { get; set; } = true;
    // Older preferences omit this opt-in, so upgrades also start with concise logs.
    // Explicit saved choices override the default during deserialization.
    public bool AutomaticEdgeSwitch { get; set; } = true;
    public Dictionary<string, string> DeviceRemarks { get; set; } = [];
    public bool ShowGroupIndicator { get; set; } = true;
    public int EdgeSwitchThreshold { get; set; } = 40;
    public int? ControlIndicatorX { get; set; }
    public int? ControlIndicatorY { get; set; }
    public int GestureButton { get; set; } = 3;
    public string RecoveryShortcut { get; set; } = "Ctrl+Alt+Home";
    public string SwitchLeftShortcut { get; set; } = "Ctrl+Alt+Left";
    public string SwitchRightShortcut { get; set; } = "Ctrl+Alt+Right";
    public GestureTemplate[] Left { get; set; } = [];
    public GestureTemplate[] Right { get; set; } = [];
}
public sealed record FlyingMouseTrust(string Fingerprint, string Name, string Certificate);
public sealed class FlyingMouseSavedState
{
    public List<FlyingMouseTrust> Peers { get; set; } = [];
    public SignedLayout? Layout { get; set; }
    public SignedLayout? Pending { get; set; }
    public bool LayoutEffective { get; set; }
    public long LastLayoutVersion { get; set; }
    public List<string[]> Groups { get; set; } = [];
    public int ActiveGroup { get; set; }
}

// Trust and layout state are OS-user protected, independently of ordinary preferences.
public sealed class FlyingMouseStore
{
    public string DirectoryPath { get; }
    public FlyingMousePreferences Preferences { get; }
    public FlyingMouseSavedState State { get; }
    public FlyingMouseStore(string configDirectory)
    {
        DirectoryPath = Path.Combine(configDirectory, "flying-mouse");
        Directory.CreateDirectory(DirectoryPath);
        string config = Path.Combine(DirectoryPath, "preferences.json"), trust = Path.Combine(DirectoryPath, "trust.dat");
        Preferences = File.Exists(config) ? JsonSerializer.Deserialize<FlyingMousePreferences>(File.ReadAllBytes(config)) ?? new() : new();
        State = File.Exists(trust) ? JsonSerializer.Deserialize<FlyingMouseSavedState>(UserProtection.Unprotect(File.ReadAllBytes(trust))) ?? new() : new();
        Preferences.DeviceRemarks ??= [];
        State.Groups ??= [];
        if (State.Groups.Count > 4 || State.Groups.Any(g => g is null || g.Length > 8 || g.Any(id => id is not { Length: 64 }) || g.Distinct().Count() != g.Length) ||
            State.ActiveGroup < 0 || State.ActiveGroup >= Math.Max(1, State.Groups.Count)) throw new InvalidDataException("飞鼠分组配置无效。");
        if (State.Peers is null || State.Peers.Count > 28 || State.Peers.Any(p => p is null || p.Fingerprint is not { Length: 64 }) ||
            State.Peers.Select(p => p.Fingerprint).Distinct().Count() != State.Peers.Count) throw new CryptographicException("飞鼠信任记录无效。");
#if FLYING_MOUSE_GESTURES
        if (Preferences.Left is null || Preferences.Right is null || Preferences.Left.Length > 3 || Preferences.Right.Length > 3 ||
            Preferences.Left.Concat(Preferences.Right).Any(t => t?.Points is not { Length: 64 } || t.Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))))
            throw new InvalidDataException("飞鼠手势配置无效，请保留配置并重新录制。");
#endif
        // Enabled paired devices reconcile their session after the input worker is ready.
    }
    public void SavePreferences() => FlyingMouseIdentity.AtomicWrite(Path.Combine(DirectoryPath, "preferences.json"), JsonSerializer.SerializeToUtf8Bytes(Preferences));
    public void SaveState() => FlyingMouseIdentity.AtomicWrite(Path.Combine(DirectoryPath, "trust.dat"), UserProtection.Protect(JsonSerializer.SerializeToUtf8Bytes(State)));
}
