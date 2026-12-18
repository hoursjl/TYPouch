using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace TYPouch.App.FlyingMouse;

internal enum FlyingMouseEvent
{
    Started, Stopped, Preferences, PairRequested, PairAccepted, PairFailed, Connected, Disconnected,
    LayoutPublished, LayoutReceived, LayoutAcknowledged, LayoutResyncSent, SharingStarted, Suspended, MemberResumed, Revoked,
    SwitchRequested, SwitchBlocked, SwitchCompleted, SwitchFailed, GrantAcknowledged, ReleaseAcknowledged,
    HeartbeatTimeout, NetworkFailed, InputStarted, InputStopped, InputFailed, InputReleaseFailed, InputSummary, DisplayTopology,
    ControlGranted, FirstInputReceived, EdgeSwitchRequested, EdgeSwitchRejected,
    ClipboardState, ClipboardOffered, ClipboardRequested, ClipboardSending, ClipboardSent,
    ClipboardReceiving, ClipboardVerified, ClipboardApplied, ClipboardBusy, ClipboardCancelled, ClipboardFailed,
    DragArmed, DragActivated, DragDestination, DragCopied, DragCancelled, DragFailed, DragRetry, DragVerified,
    ClipboardPasteQueued, ClipboardPasteCopied, ClipboardPasteFailed, ClipboardPasteDispatched,
    InputStateReconciled, InputCaptureRestarted, InputCaptureDrift, ClipboardPasteSkipped, InputPermissionChanged,
    ClipboardMarkerPublished, ClipboardMarkerReceived, ClipboardDemandSent, ClipboardDemandReceived, ClipboardDemandRejected, ClipboardPastePublished,
    AdministratorPipeConnected, AdministratorPipeConnectFailed, AdministratorPipeReady, AdministratorProofRejected, AdministratorPipeDeliveryFailed,
    AdministratorEnrollmentCompleted, AdministratorEnrollmentFailed, HostEdgeSettingsReceived, RemoteEdgeBlocked, EdgeReleaseDeferred,
    InputConfinementRestored, InputInjectedMouseBlocked, InputButtonAuthorized, InputButtonReceived,
    InputRawMouseButtons, InputHookMouseButton, InputMouseCaptureSummary, InputMouseHookRefreshed, AdministratorEnrollmentRequested
}
public enum FlyingMouseReason
{
    None, User, NotReady, Boundary, Cancelled, Timeout, HookUnavailable, HookStopped, QueueFull,
    QueueTimeout, LocalInput, Recovery, DesktopChanged, SessionChanged, PowerChanged, DisplayChanged,
    RouteFailed, Stale, Busy, PermissionChanged, Network, LayoutChanged, Peer, Settings, Screenshot, ReleaseFailed, PointerUnconfirmed,
    PointerEscaped, PointerConfinementFailed, MouseButtonUncaptured
}

// Only typed metadata enters the bounded queue; hooks never perform file I/O.
internal sealed class FlyingMouseDiagnostics : IDisposable
{
    internal const FlyingMouseLogProfile BuildProfile = FlyingMouseLogProfile.Release;
    private sealed record Settings(FlyingMouseLogProfile Profile, int Limit, int Retained);
    private sealed record TrimRequest(TaskCompletionSource Completion);
    private sealed record Entry(DateTimeOffset Utc, long Milliseconds, long Sequence, FlyingMouseEvent Kind,
        FlyingMouseDiagnosticContext Context, FlyingMouseReason Reason, string Failure, int HResult, int NativeCode, bool HasError);
    private readonly Channel<object> _queue = Channel.CreateBounded<object>(new BoundedChannelOptions(1024)
    { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task _writer;
    private readonly string _directory;
    private readonly int _customLimit, _customRetained;
    private Settings _settings;
    private volatile bool _onlineDebugMode;
    private readonly Guid _run = Guid.NewGuid();
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _sequence, _failures, _dropped;
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private static readonly string Version = typeof(FlyingMouseDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    internal FlyingMouseLogProfile Profile => _onlineDebugMode ? FlyingMouseLogProfile.Test : Volatile.Read(ref _settings).Profile;
    internal string DirectoryPath => _directory;
    internal long Failures => Interlocked.Read(ref _failures);
    internal long Dropped => Interlocked.Read(ref _dropped);

    internal FlyingMouseDiagnostics(string directory, int maxBytes = 0, int retained = 0, FlyingMouseLogProfile profile = BuildProfile)
    {
        _directory = directory;
        _customLimit = maxBytes > 0 ? Math.Clamp(maxBytes, 2048, 1048576) : 0;
        _customRetained = retained > 0 ? Math.Clamp(retained, 1, 4) : 0;
        _settings = ForProfile(profile);
        _writer = Task.Run(DrainAsync);
    }
    private Settings ForProfile(FlyingMouseLogProfile profile) => new(profile,
        _customLimit > 0 ? _customLimit : profile == FlyingMouseLogProfile.Test ? 1048576 : 262144,
        _customRetained > 0 ? _customRetained : profile == FlyingMouseLogProfile.Test ? 4 : 3);
    internal async Task SetDetailedAsync(bool enabled)
    {
        Volatile.Write(ref _settings, ForProfile(enabled ? FlyingMouseLogProfile.Test : FlyingMouseLogProfile.Release));
        // A writer barrier applies the tighter cap even when no subsequent event arrives.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _queue.Writer.WriteAsync(new TrimRequest(completion));
        await completion.Task;
    }
    internal void SetOnlineDebugMode(bool enabled) => _onlineDebugMode = enabled;
    internal bool Write(FlyingMouseEvent kind, FlyingMouseDiagnosticContext? context = null, FlyingMouseReason reason = FlyingMouseReason.None, Exception? error = null)
    {
        if (!Enum.IsDefined(kind) || !Enum.IsDefined(reason)) return false;
        if (Profile == FlyingMouseLogProfile.Release && error is null && !Essential(kind)) return false;
        context ??= new();
        // Queue safe metadata only; recheck the live profile before writing pending entries.
        var entry = new Entry(DateTimeOffset.UtcNow, (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
            Interlocked.Increment(ref _sequence), kind,
            context with { Local = ShortId(context.Local), Peer = ShortId(context.Peer), Target = ShortId(context.Target) },
            reason, Failure(error), error?.HResult ?? 0,
            error is FlyingMouseNativeFailure native ? native.NativeCode : error is SocketException socket ? socket.ErrorCode : error is Win32Exception win32 ? win32.NativeErrorCode : 0,
            error is not null);
        if (_queue.Writer.TryWrite(entry)) return true;
        Interlocked.Increment(ref _dropped); return false;
    }
    private byte[] Serialize(Entry entry, FlyingMouseLogProfile profile)
    {
        var context = entry.Context;
        var row = new
        {
            entry.Utc, entry.Milliseconds,
            Run = _run, entry.Sequence, Version, Pid = Environment.ProcessId,
            Profile = profile, Event = entry.Kind, entry.Reason, context.Local, context.Peer,
            context.Target, context.Session, context.Operation, context.Generation, context.Layout,
            Value = profile == FlyingMouseLogProfile.Test ? context.Value : 0,
            Count = profile == FlyingMouseLogProfile.Test ? context.Count : 0,
            context.Elapsed, context.Flags,
            QueueSamples = profile == FlyingMouseLogProfile.Test ? context.QueueSamples : 0,
            QueueP50Microseconds = profile == FlyingMouseLogProfile.Test ? context.QueueP50Microseconds : 0,
            QueueP95Microseconds = profile == FlyingMouseLogProfile.Test ? context.QueueP95Microseconds : 0,
            QueueP99Microseconds = profile == FlyingMouseLogProfile.Test ? context.QueueP99Microseconds : 0,
            QueueMaxMicroseconds = profile == FlyingMouseLogProfile.Test ? context.QueueMaxMicroseconds : 0,
            QueuePeak = profile == FlyingMouseLogProfile.Test ? context.QueuePeak : 0,
            X = profile == FlyingMouseLogProfile.Test ? context.X : 0, Y = profile == FlyingMouseLogProfile.Test ? context.Y : 0,
            Width = profile == FlyingMouseLogProfile.Test ? context.Width : 0, Height = profile == FlyingMouseLogProfile.Test ? context.Height : 0,
            entry.Failure, entry.HResult, entry.NativeCode,
            Dropped, Failures
        };
        return JsonSerializer.SerializeToUtf8Bytes(row, Json);
    }
    private static bool Essential(FlyingMouseEvent kind) => kind is FlyingMouseEvent.Started or FlyingMouseEvent.Stopped or
        FlyingMouseEvent.Connected or FlyingMouseEvent.Disconnected or FlyingMouseEvent.PairFailed or FlyingMouseEvent.SharingStarted or
        FlyingMouseEvent.Suspended or FlyingMouseEvent.Revoked or FlyingMouseEvent.SwitchFailed or FlyingMouseEvent.HeartbeatTimeout or
        FlyingMouseEvent.InputFailed or FlyingMouseEvent.InputReleaseFailed or FlyingMouseEvent.InputPermissionChanged or FlyingMouseEvent.NetworkFailed or FlyingMouseEvent.ClipboardFailed or FlyingMouseEvent.ClipboardPasteCopied or FlyingMouseEvent.ClipboardPasteFailed or
        FlyingMouseEvent.DragActivated or FlyingMouseEvent.DragCopied or FlyingMouseEvent.DragCancelled or FlyingMouseEvent.DragFailed or FlyingMouseEvent.DragRetry or FlyingMouseEvent.DragVerified or
        FlyingMouseEvent.ControlGranted or FlyingMouseEvent.SwitchCompleted or FlyingMouseEvent.GrantAcknowledged or FlyingMouseEvent.ReleaseAcknowledged or FlyingMouseEvent.LayoutResyncSent or
        FlyingMouseEvent.InputStateReconciled or FlyingMouseEvent.InputCaptureRestarted or FlyingMouseEvent.InputCaptureDrift or
        FlyingMouseEvent.InputConfinementRestored or FlyingMouseEvent.InputInjectedMouseBlocked or FlyingMouseEvent.InputMouseHookRefreshed or FlyingMouseEvent.MemberResumed or
        FlyingMouseEvent.AdministratorPipeConnected or FlyingMouseEvent.AdministratorPipeConnectFailed or FlyingMouseEvent.AdministratorPipeReady or
        FlyingMouseEvent.AdministratorProofRejected or FlyingMouseEvent.AdministratorPipeDeliveryFailed or
        FlyingMouseEvent.AdministratorEnrollmentRequested or FlyingMouseEvent.AdministratorEnrollmentCompleted or FlyingMouseEvent.AdministratorEnrollmentFailed or
        FlyingMouseEvent.EdgeSwitchRequested or FlyingMouseEvent.EdgeSwitchRejected or
        FlyingMouseEvent.HostEdgeSettingsReceived or FlyingMouseEvent.RemoteEdgeBlocked or FlyingMouseEvent.EdgeReleaseDeferred;
    private static string ShortId(string value) => value.Length == 64 && value.All(Uri.IsHexDigit) ? value[..12] : "";
    private static string Failure(Exception? error) => error switch
    {
        null => "None", FlyingMouseNativeFailure => "Native", SocketException => "Socket", IOException => "IO", OperationCanceledException => "Cancelled",
        AuthenticationException => "Authentication", CryptographicException => "Cryptography", JsonException => "Json",
        Win32Exception => "Win32", UnauthorizedAccessException => "Access", TimeoutException => "Timeout",
        InvalidDataException => "Data", ObjectDisposedException => "Disposed", ArgumentException => "Argument",
        InvalidOperationException => "State", System.Runtime.InteropServices.ExternalException => "Native", _ => "Other"
    };
    private async Task DrainAsync()
    {
        await foreach (var item in _queue.Reader.ReadAllAsync())
        {
            try
            {
                var settings = Volatile.Read(ref _settings);
                int limit = settings.Limit, retained = settings.Retained;
                var profile = _onlineDebugMode ? FlyingMouseLogProfile.Test : settings.Profile;
                System.IO.Directory.CreateDirectory(_directory);
                string path = Path.Combine(_directory, "flying-mouse.log");
                // Shrink old detailed logs on the background writer without blocking input hooks.
                foreach (string old in System.IO.Directory.GetFiles(_directory, "flying-mouse*.log"))
                {
                    string name = Path.GetFileName(old);
                    int index = -1;
                    bool archive = name.Length > 17 && name.StartsWith("flying-mouse.", StringComparison.Ordinal) && int.TryParse(name[13..^4], out index);
                    if ((archive || name == "flying-mouse.log") &&
                        (archive && index >= retained || new FileInfo(old).Length > limit)) File.Delete(old);
                }
                if (item is not Entry entry) continue;
                if (profile == FlyingMouseLogProfile.Release && !entry.HasError && !Essential(entry.Kind)) continue;
                byte[] line = Serialize(entry, profile);
                if (line.Length + 1 > limit) { Interlocked.Increment(ref _dropped); continue; }
                if (File.Exists(path) && new FileInfo(path).Length + line.Length + 1 > limit)
                {
                    for (int i = retained - 1; i >= 1; i--)
                    {
                        string source = i == 1 ? path : Path.Combine(_directory, $"flying-mouse.{i - 1}.log");
                        string destination = Path.Combine(_directory, $"flying-mouse.{i}.log");
                        if (File.Exists(destination)) File.Delete(destination);
                        if (File.Exists(source) && new FileInfo(source).Length <= limit) File.Move(source, destination);
                    }
                    if (File.Exists(path)) File.Delete(path);
                }
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                await stream.WriteAsync(line); await stream.WriteAsync(new byte[] { 10 });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            { Interlocked.Increment(ref _failures); }
            finally { if (item is TrimRequest request) request.Completion.TrySetResult(); }
        }
    }
    internal Task CompleteAsync() { _queue.Writer.TryComplete(); return _writer; }
    public void Dispose() { CompleteAsync().Wait(TimeSpan.FromSeconds(2)); }
}
