using System.Collections.ObjectModel;
using ClickZen.Core.Automation;
using ClickZen.Core.Devices;
using ClickZen.Core.Emulators;
using ClickZen.Core.Geometry;
using ClickZen.Core.Settings;
using ClickZen.Device;
using ClickZen.Device.Adb;
using ClickZen.Device.Adb.Parsing;
using ClickZen.Device.Decoding;
using ClickZen.Device.Scrcpy;
using ClickZen.Platform.Capture;
using ClickZen.Platform.Emulators;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;

namespace ClickZen.App.Services;

/// <summary>
/// UI-facing model of one device: an adb device with its (optional) scrcpy session, or a bound emulator
/// window (<see cref="Profile"/> set) with its window capture. Pages use <see cref="Frames"/>,
/// <see cref="ScreenSize"/> and <see cref="CreateMirrorInput"/> so both kinds work the same way.
/// All property changes are raised on the UI thread.
/// </summary>
public sealed partial class DeviceEntry : ObservableObject
{
    public DeviceEntry(DeviceInfo info) => Info = info;

    [ObservableProperty]
    public partial DeviceInfo Info { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Frames), nameof(IsActive))]
    public partial ScrcpySession? Session { get; set; }

    /// <summary>The emulator profile of a window device; null for adb devices.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWindow), nameof(AdbSerial))]
    public partial EmulatorProfile? Profile { get; set; }

    /// <summary>Running window capture of a window device (null when stopped or the window is gone).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Frames), nameof(IsActive))]
    public partial WindowFrameSource? WindowSource { get; set; }

    [ObservableProperty]
    public partial SessionState SessionState { get; set; } = SessionState.Disconnected;

    [ObservableProperty]
    public partial string? SessionError { get; set; }

    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>Active Android display id (0 = primary; &gt; 0 = secondary virtual display, e.g. MuMu 12 game tab).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectivePhysicalSize), nameof(ScreenSize))]
    public partial int ActiveDisplayId { get; set; }

    /// <summary>Resolution of <see cref="ActiveDisplayId"/> when &gt; 0, if reported by <c>dumpsys window</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectivePhysicalSize), nameof(ScreenSize))]
    public partial SizeI ActiveDisplaySize { get; set; }

    /// <summary>Currently focused non-launcher (or launcher) Android package name, if known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForegroundComponent))]
    public partial string? ForegroundPackage { get; set; }

    /// <summary>Currently focused Android activity name, if known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForegroundComponent))]
    public partial string? ForegroundActivity { get; set; }

    public string? ForegroundComponent =>
        string.IsNullOrEmpty(ForegroundPackage) ? null
        : string.IsNullOrEmpty(ForegroundActivity) ? ForegroundPackage
        : $"{ForegroundPackage}/{ForegroundActivity}";

    /// <summary>Physical size of the active display (prefers secondary virtual display geometry when active).</summary>
    public SizeI EffectivePhysicalSize =>
        ActiveDisplayId > 0 && !ActiveDisplaySize.IsEmpty ? ActiveDisplaySize : Info.PhysicalSize;

    public string Serial => Info.Serial;

    public bool IsWindow => Profile is not null;

    /// <summary>The live picture: the scrcpy video or the window capture. Null when neither runs.</summary>
    public ILiveFrameSource? Frames => (ILiveFrameSource?)Session ?? WindowSource;

    /// <summary>True when <see cref="Frames"/> is running.</summary>
    public bool IsActive => Frames is not null;

    /// <summary>adb serial for shell commands and input: the device itself, or a window device's linked device (null = none).</summary>
    public string? AdbSerial => Profile is null ? Serial : string.IsNullOrWhiteSpace(Profile.AdbSerial) ? null : Profile.AdbSerial.Trim();

    /// <summary>
    /// Device screen size in the current orientation (the space of all device coordinates).
    /// Window devices: the profile's reference resolution (transposed when the captured picture has the other
    /// orientation), or the frame size when none is set.
    /// </summary>
    public SizeI ScreenSize
    {
        get
        {
            if (Profile is { } p)
            {
                var frame = WindowSource?.Latest?.Size ?? default;
                var r = p.ReferenceSize;
                if (r.IsEmpty)
                {
                    return frame;
                }

                return !frame.IsEmpty && frame.Width != frame.Height && frame.IsLandscape != r.IsLandscape ? r.Transposed : r;
            }

            return Session is { } s && !s.DeviceSize.IsEmpty ? s.DeviceSize : EffectivePhysicalSize;
        }
    }

    /// <summary>Creates the mirror input of a window device (set by <see cref="DeviceHub"/>).</summary>
    internal Func<IMirrorInput>? WindowInputFactory { get; set; }

    /// <summary>Window devices: the user wants the capture running (it is restarted when the window reappears).</summary>
    internal bool WindowWanted { get; set; }

    internal bool WindowStarting { get; set; }

    /// <summary>Handle of the window captured last (preferred when matching again).</summary>
    internal nint LastWindowHandle { get; set; }

    /// <summary>Live input for a mirror view showing this device; null when it cannot take input yet.</summary>
    public IMirrorInput? CreateMirrorInput() =>
        Session is { } s ? new ScrcpyMirrorInput(s.Injector)
        : IsWindow && WindowInputFactory is { } create ? create()
        : null;

    partial void OnInfoChanged(DeviceInfo value)
    {
        OnPropertyChanged(nameof(Serial));
        OnPropertyChanged(nameof(EffectivePhysicalSize));
        OnPropertyChanged(nameof(ScreenSize));
        if (Session is not null)
        {
            Session.DeviceSizeOverride = EffectivePhysicalSize;
        }
    }

    partial void OnActiveDisplayIdChanged(int value)
    {
        if (Session is not null)
        {
            Session.DeviceSizeOverride = EffectivePhysicalSize;
        }
    }

    partial void OnActiveDisplaySizeChanged(SizeI value)
    {
        if (Session is not null)
        {
            Session.DeviceSizeOverride = EffectivePhysicalSize;
        }
    }
}

/// <summary>
/// Owns the adb server, the device list and one scrcpy session per connected device, plus one window
/// device per saved emulator profile (see DeviceHub.Windows.cs); tracks the "current" device shown in the
/// title bar. Singleton.
/// </summary>
public sealed partial class DeviceHub : ObservableObject, IAsyncDisposable
{
    private readonly AdbServerHost _server;
    private readonly AdbService _adb;
    private readonly DeviceWatcher _watcher;
    private readonly AutoConnector _autoConnector;
    private readonly SettingsService _settings;
    private readonly BundledTools _tools;
    private readonly IScrcpyTransport _transport;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger<DeviceHub> _log;
    private readonly EmulatorProfileStore _profiles;
    private readonly ILocalizer _loc;
    private DispatcherQueue? _ui;
    private bool _ffmpegReady;
    private volatile string? _mumuInstallHint;
    private CancellationTokenSource? _displayMonitor;

    internal void SetMuMuInstallHint(string? installDir)
    {
        if (!string.IsNullOrWhiteSpace(installDir))
        {
            _mumuInstallHint = installDir;
        }
    }

    public DeviceHub(AdbServerHost server, AdbService adb, DeviceWatcher watcher, AutoConnector autoConnector,
        SettingsService settings, BundledTools tools, IScrcpyTransport transport, ILoggerFactory loggers,
        EmulatorProfileStore profiles, ILocalizer loc)
    {
        _profiles = profiles;
        _loc = loc;
        _server = server;
        _adb = adb;
        _watcher = watcher;
        _autoConnector = autoConnector;
        _settings = settings;
        _tools = tools;
        _transport = transport;
        _loggers = loggers;
        _log = loggers.CreateLogger<DeviceHub>();
        _watcher.DevicesChanged += OnDevicesChanged;
        _watcher.TrackingChanged += (_, tracking) => Ui(() => IsAdbAvailable = tracking);
        _profiles.Changed += (_, _) => Ui(SyncProfiles);
        _settings.Changed += OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, ClickZen.Core.Settings.AppSettings settings)
    {
        var suppress = settings.Devices.SuppressSoftKeyboard;
        foreach (var entry in Devices.ToArray())
        {
            if (entry.Session is { } session)
            {
                _ = IgnoreFaultsAsync(session.SetSuppressSoftKeyboardAsync(suppress));
            }
        }
    }

    public ObservableCollection<DeviceEntry> Devices { get; } = [];

    [ObservableProperty]
    public partial DeviceEntry? Current { get; set; }

    [ObservableProperty]
    public partial bool IsAdbAvailable { get; set; }

    [ObservableProperty]
    public partial string? StartupError { get; set; }

    public AdbService Adb => _adb;

    partial void OnCurrentChanged(DeviceEntry? oldValue, DeviceEntry? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsCurrent = false;
        }

        if (newValue is not null)
        {
            newValue.IsCurrent = true;
        }
    }

    /// <summary>Starts adb and device tracking. Call once from the UI thread after the window exists.</summary>
    public async Task StartAsync(DispatcherQueue ui, CancellationToken ct = default)
    {
        _ui = ui;
        try
        {
            var status = await _server.EnsureStartedAsync(ct);
            _log.LogInformation("adb server {Mode} (version {Version}) at {Path}", status.Mode, status.ServerVersion, status.AdbPath);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "adb server could not be started");
            StartupError = ex.Message;
        }

        await _watcher.StartAsync(ct);
        Sync(_watcher.Devices);
        SyncProfiles();
        StartWindowMonitor();
        StartDisplayMonitor();

        if (_settings.Current.Devices.AutoConnectSaved)
        {
            _ = IgnoreFaultsAsync(Task.Run(() => _autoConnector.ConnectSavedAsync(CancellationToken.None), CancellationToken.None));
        }
    }

    /// <summary>Forces a fresh device list (the list normally updates by itself).</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _watcher.RefreshAsync(ct);
        Ui(() => Sync(_watcher.Devices));
    }

    /// <summary>
    /// The input backend for a device, following the user's preference with automatic fallback:
    /// scrcpy control channel when connected, otherwise <c>adb shell input</c>; Root uses sendevent
    /// when a touchscreen was detected (falls back to adb input as root).
    /// </summary>
    public async Task<ClickZen.Core.Input.ITouchInjector> GetInjectorAsync(DeviceEntry entry, CancellationToken ct = default)
    {
        if (entry.IsWindow)
        {
            return await GetWindowInjectorAsync(entry, ct);
        }

        var pref = _settings.Current.Devices.InputMethod;
        if (pref == InputMethodPreference.Root)
        {
            return await GetRootInjectorCoreAsync(entry, ct);
        }

        if (pref == InputMethodPreference.Scrcpy && entry.Session is { } session)
        {
            if (session.IsControlAvailable)
            {
                return session.Injector;
            }

            if (session.IsInputRejected && await HasRootAccessCachedAsync(entry.Serial, ct))
            {
                _log.LogInformation("ROM blocked scrcpy INJECT_EVENTS on {Serial}; automatically routing input via persistent root", entry.Serial);
                return await GetRootInjectorCoreAsync(entry, ct);
            }
        }

        return ClickZen.Device.Input.AdbInputInjector.For(_adb, entry.Serial, entry.Info.SdkLevel, asRoot: false, () => entry.ActiveDisplayId);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<(ClickZen.Device.Input.InputDeviceInfo? Touch, bool Raw)>> _rootInput =
        new(StringComparer.Ordinal);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ClickZen.Device.Input.PersistentRootInjector> _persistentRoot =
        new(StringComparer.Ordinal);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<bool>> _rootAvailability =
        new(StringComparer.Ordinal);

    private async Task<ClickZen.Core.Input.ITouchInjector> GetRootInjectorCoreAsync(DeviceEntry entry, CancellationToken ct)
    {
        var (touch, raw) = await RootInputOfAsync(entry.Serial, ct);
        if (touch is not null)
        {
            return _persistentRoot.GetOrAdd(entry.Serial, s =>
            {
                var fallback = new ClickZen.Device.Input.RootSendeventInjector(
                    (cmd, c) => _adb.RootShellAsync(s, cmd, c), touch,
                    () => entry.EffectivePhysicalSize,
                    () => entry.Session is { } sess && !sess.VideoSize.IsEmpty && sess.VideoSize.IsLandscape != entry.EffectivePhysicalSize.IsLandscape
                        ? ClickZen.Core.Geometry.DisplayRotation.Rotation90
                        : ClickZen.Core.Geometry.DisplayRotation.Rotation0,
                    raw);
                return ClickZen.Device.Input.PersistentRootInjector.ForAdbSocket(
                    _server.EndPoint,
                    s,
                    fallback,
                    touch,
                    raw,
                    () => entry.ActiveDisplayId,
                    logger: _loggers.CreateLogger<ClickZen.Device.Input.PersistentRootInjector>());
            });
        }

        _log.LogWarning("No touchscreen found for root input on {Serial}; using adb input as root", entry.Serial);
        return ClickZen.Device.Input.AdbInputInjector.For(_adb, entry.Serial, entry.Info.SdkLevel, asRoot: true, () => entry.ActiveDisplayId);
    }

    private async Task<bool> HasRootAccessCachedAsync(string serial, CancellationToken ct)
    {
        var task = _rootAvailability.GetOrAdd(serial, async s =>
        {
            try
            {
                var check = await _adb.CheckRootAsync(s, TimeSpan.FromSeconds(4), CancellationToken.None);
                return check.IsRooted;
            }
            catch (Exception)
            {
                return false;
            }
        });
        return await task.WaitAsync(ct);
    }

    private async Task ResetDeviceInputCachesAsync(string serial)
    {
        _rootInput.TryRemove(serial, out _);
        _rootAvailability.TryRemove(serial, out _);
        if (_persistentRoot.TryRemove(serial, out var rootInj))
        {
            await rootInj.DisposeAsync();
        }
    }

    /// <summary>
    /// Touchscreen node and raw-event support of a rooted device, probed once per connection (getevent -p and the
    /// shell probe cost about a second, which every tap paid before). Failed probes are not cached.
    /// </summary>
    private async Task<(ClickZen.Device.Input.InputDeviceInfo? Touch, bool Raw)> RootInputOfAsync(string serial, CancellationToken ct)
    {
        var task = _rootInput.GetOrAdd(serial, s => ProbeRootInputAsync(s));
        try
        {
            return await task.WaitAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _rootInput.TryRemove(new KeyValuePair<string, Task<(ClickZen.Device.Input.InputDeviceInfo?, bool)>>(serial, task));
            throw;
        }
    }

    private async Task<(ClickZen.Device.Input.InputDeviceInfo? Touch, bool Raw)> ProbeRootInputAsync(string serial)
    {
        var touch = await ClickZen.Device.Input.RootSendeventInjector.DetectTouchscreenAsync(_adb, serial, CancellationToken.None);
        var raw = touch is not null && await ClickZen.Device.Input.RootSendeventInjector.SupportsRawEventsAsync(_adb, serial, CancellationToken.None);
        _log.LogInformation("Root input on {Serial}: touchscreen {Touch}, {Mode}", serial, touch?.Path ?? "none", raw ? "raw events" : "sendevent");
        return (touch, raw);
    }

    /// <summary>Starts the scrcpy session for a device (no-op if already running).</summary>
    public async Task ConnectAsync(DeviceEntry entry, CancellationToken ct = default)
    {
        if (entry.IsWindow)
        {
            await StartWindowAsync(entry, ct);
            return;
        }

        if (entry.Session is not null || entry.Info.State != DeviceAdbState.Online)
        {
            return;
        }

        EnsureFfmpeg();
        var initialDisplay = await ProbeActiveDisplayQuietlyAsync(entry.Serial, ct);
        ApplyActiveDisplay(entry, initialDisplay, switchSession: false);

        var d = _settings.Current.Devices;
        var m = _settings.Current.Mirror;
        var session = new ScrcpySession(entry.Serial, _transport, new ScrcpySessionOptions
        {
            DisplayId = initialDisplay.DisplayId,
            MaxSize = d.MaxSize,
            VideoBitRate = d.VideoBitRateMbps * 1_000_000,
            MaxFps = d.MaxFps,
            StayAwake = m.StayAwake,
            ShowTouches = m.ShowTouches,
            SuppressSoftKeyboard = d.SuppressSoftKeyboard,
            AutoReconnect = d.AutoReconnect,
        }, _loggers.CreateLogger<ScrcpySession>())
        {
            DeviceSizeOverride = entry.EffectivePhysicalSize,
        };
        session.StateChanged += (_, s) => Ui(() =>
        {
            entry.SessionState = s;
            entry.SessionError = session.LastError;
        });
        session.InputRejected += (_, _) => _ = IgnoreFaultsAsync(HandleInputRejectedAsync(entry));
        entry.Session = session;
        Current ??= entry;
        await session.StartAsync(ct);
        entry.SessionState = session.State;
        entry.SessionError = session.LastError;
    }

    internal int? TryGetMuMuPreferredDisplayId(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(_mumuInstallHint))
        {
            return null;
        }

        var colon = serial.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(serial[(colon + 1)..], out var port))
        {
            return null;
        }

        return EmulatorConfigParsers.MuMuPortToIndex(port) is int idx
            ? MuMuExternalRenderer.TryGetActiveDisplayId(_mumuInstallHint, idx)
            : null;
    }

    public async Task<ActiveDisplayInfo> RefreshActiveDisplayAsync(DeviceEntry entry, CancellationToken ct = default)
    {
        var serial = entry.AdbSerial;
        if (string.IsNullOrWhiteSpace(serial))
        {
            return ActiveDisplayInfo.Default;
        }

        var active = await _adb.GetActiveDisplayAsync(serial, TryGetMuMuPreferredDisplayId(serial), ct);
        Ui(() =>
        {
            var adbEntry = entry.IsWindow ? LinkedAdbDevice(entry) : entry;
            if (adbEntry is not null)
            {
                ApplyActiveDisplay(adbEntry, active, switchSession: true);
            }
            else
            {
                entry.ActiveDisplayId = active.DisplayId;
                entry.ActiveDisplaySize = active.Size;
                entry.ForegroundPackage = active.ForegroundPackage;
                entry.ForegroundActivity = active.ForegroundActivity;
            }
        });
        return active;
    }

    private async Task<ActiveDisplayInfo> ProbeActiveDisplayQuietlyAsync(string serial, CancellationToken ct)
    {
        try
        {
            return await _adb.GetActiveDisplayAsync(serial, TryGetMuMuPreferredDisplayId(serial), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "Could not query active display for {Serial}", serial);
            return ActiveDisplayInfo.Default;
        }
    }

    private void ApplyActiveDisplay(DeviceEntry adbEntry, ActiveDisplayInfo active, bool switchSession)
    {
        adbEntry.ActiveDisplayId = active.DisplayId;
        adbEntry.ActiveDisplaySize = active.Size;
        adbEntry.ForegroundPackage = active.ForegroundPackage;
        adbEntry.ForegroundActivity = active.ForegroundActivity;
        SyncLinkedWindowForeground(adbEntry);

        if (switchSession && adbEntry.Session is { } session && session.DisplayId != active.DisplayId)
        {
            _log.LogInformation("Active display for {Serial} changed {OldDisplay} -> {NewDisplay} ({Foreground}); switching scrcpy stream",
                adbEntry.Serial, session.DisplayId, active.DisplayId, active.ForegroundComponent ?? "launcher");
            session.SwitchDisplay(active.DisplayId);
        }
    }

    private void StartDisplayMonitor()
    {
        _displayMonitor?.Cancel();
        var cts = new CancellationTokenSource();
        _displayMonitor = cts;
        _ = Task.Run(() => RunDisplayMonitorAsync(cts.Token), CancellationToken.None);
    }

    private async Task RunDisplayMonitorAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(2500));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                List<DeviceEntry> snapshot;
                try
                {
                    snapshot = Devices.ToArray().Where(d => !d.IsWindow && d.Info.State == DeviceAdbState.Online).ToList();
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    continue;
                }

                foreach (var entry in snapshot)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        _ = await RefreshActiveDisplayAsync(entry, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _log.LogDebug(ex, "Active display monitor tick failed for {Serial}", entry.Serial);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task DisconnectAsync(DeviceEntry entry)
    {
        if (entry.IsWindow)
        {
            await StopWindowAsync(entry);
            return;
        }

        var session = entry.Session;
        if (session is null)
        {
            return;
        }

        entry.Session = null;
        await session.DisposeAsync();
        await ResetDeviceInputCachesAsync(entry.Serial);
        entry.SessionState = SessionState.Disconnected;
    }

    private async Task HandleInputRejectedAsync(DeviceEntry entry)
    {
        if (await HasRootAccessCachedAsync(entry.Serial, CancellationToken.None))
        {
            Ui(() => entry.SessionError = _loc["Devices_InputSwitchedToRoot"]);
        }
        else
        {
            Ui(() => entry.SessionError = _loc["Devices_InputPermissionHint"]);
        }
    }

    private void EnsureFfmpeg()
    {
        if (_ffmpegReady)
        {
            return;
        }

        FfmpegVideoDecoder.Initialize(_tools.FfmpegDirectory);
        _ffmpegReady = true;
    }

    private void OnDevicesChanged(object? sender, DeviceListChangedEventArgs e) => Ui(() => Sync(e.Devices));

    /// <summary>Reconciles <see cref="Devices"/> with the adb list (UI thread).</summary>
    private void Sync(IReadOnlyList<DeviceInfo> list)
    {
        var bySerial = list.ToDictionary(d => d.Serial, StringComparer.Ordinal);
        foreach (var gone in Devices.Where(e => !e.IsWindow && !bySerial.ContainsKey(e.Serial)).ToList())
        {
            Devices.Remove(gone);
            _rootInput.TryRemove(gone.Serial, out _);
            _ = IgnoreFaultsAsync(DisconnectAsync(gone));
            if (Current == gone)
            {
                Current = Devices.FirstOrDefault();
            }
        }

        foreach (var info in list)
        {
            var existing = Devices.FirstOrDefault(e => !e.IsWindow && e.Serial == info.Serial);
            if (existing is null)
            {
                var entry = new DeviceEntry(info);
                Devices.Add(entry);
                Current ??= entry;
                if (info.State == DeviceAdbState.Online)
                {
                    _ = RefreshActiveDisplayQuietlyAsync(entry);
                    if (_settings.Current.Mirror.OpenMirrorOnConnect)
                    {
                        _ = ConnectQuietlyAsync(entry);
                    }
                }
            }
            else if (existing.Info != info)
            {
                var cameOnline = existing.Info.State != DeviceAdbState.Online && info.State == DeviceAdbState.Online;
                if (cameOnline)
                {
                    _rootInput.TryRemove(existing.Serial, out _);
                }

                existing.Info = info;
                if (cameOnline)
                {
                    _ = RefreshActiveDisplayQuietlyAsync(existing);
                    if (_settings.Current.Mirror.OpenMirrorOnConnect)
                    {
                        _ = ConnectQuietlyAsync(existing);
                    }
                }
            }
        }

        RefreshWindowInfos();
    }

    private async Task RefreshActiveDisplayQuietlyAsync(DeviceEntry entry)
    {
        try
        {
            _ = await RefreshActiveDisplayAsync(entry);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Initial active display query failed for {Serial}", entry.Serial);
        }
    }

    private static async Task IgnoreFaultsAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // Fire-and-forget: never leave a faulted task unobserved.
        }
    }

    private async Task ConnectQuietlyAsync(DeviceEntry entry)
    {
        try
        {
            await ConnectAsync(entry);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not start mirroring for {Serial}", entry.Serial);
            entry.SessionError = ex.Message;
        }
    }

    private void Ui(Action action)
    {
        if (_ui is null || _ui.HasThreadAccess)
        {
            action();
        }
        else
        {
            _ui.TryEnqueue(() => action());
        }
    }

    public async ValueTask DisposeAsync()
    {
        _settings.Changed -= OnSettingsChanged;
        _windowMonitor?.Cancel();
        _displayMonitor?.Cancel();
        foreach (var e in Devices.ToList())
        {
            await DisconnectAsync(e);
        }

        foreach (var kv in _persistentRoot)
        {
            await kv.Value.DisposeAsync();
        }

        _persistentRoot.Clear();
        await _watcher.DisposeAsync();
    }
}
