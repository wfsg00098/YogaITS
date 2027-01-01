using YogaITS.Tray.UI.Features;
using YogaITS.Tray.UI.Shell;
using Microsoft.UI.Xaml;
using YogaITS.Tray.Services;
using YogaITS.Tray.Services.Hpd;
using YogaITS.Tray.Services.Color;
using YogaITS.Tray.Services.Elevoc;
using YogaITS.Tray.Services.Updates;
using YogaITS.Tray.Services.KeyboardBacklight;
using YogaITS.Tray.Services.QuickSettings;
using YogaITS.Tray.Services.AlwaysOnUsb;
using YogaITS.Tray.Services.Touch;
using YogaITS.Tray.Services.Projection;

namespace YogaITS.Tray;

public sealed partial class MainWindow : Window
{
    private readonly List<Window> _childWindows = [];
    private readonly AppStateCache _stateCache;

    private NativeTrayIcon? _trayIcon;
    private QuickSettingsHost? _quickSettings;
    private IconPlacement _iconPlacement;
    private TrayMenuWindow? _trayMenuWindow;
    private TrayMenuWindow? _controlCenterWindow;
    private readonly LenovoGpuWorkingModeService _gpu = new();
    private readonly HpdService _hpd = new();
    private readonly ColorGamutService _color = new();
    private readonly ElevocService _audio = new();
    private readonly KeyboardBacklightService _keyboardBacklight = new();
    private readonly ProjectionService _projection = new();
    private TouchpadWatcher? _touchpadWatcher;
    private readonly TouchControl _pad = new(TouchKind.Pad);
    private readonly TouchControl _screen = new(TouchKind.Screen);
    private readonly AlwaysOnUsbService _alwaysOnUsb = new();
    private readonly GpuKeepAwakeService _keepAwake = new();
    private bool _gpuInitializationComplete;
    private readonly AppUpdateService _updates = new();
    private bool _updateRequested;
    private bool _gpuRestartRequested;
    private SystemEventMonitor? _systemEvents;
    private FeaturePanels? _featurePanels;
    private readonly AsyncOperationQueue _coreRefreshQueue = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SerializedActionService _itsActions = new(), _chargeActions = new(), _flipActions = new(), _startupActions = new();
    private bool _exiting;
    private bool _controlCenterRefreshing;
    private CancellationTokenSource? _colorRefreshDebounce;

    private nint _mainHwnd;

    public MainWindow()
    {
        InitializeComponent();

        // Establish the hidden message host and tray before background probes.
        // Opening a window always uses a cache, never synchronous hardware I/O.
        _stateCache = AppStateCache.Initialize();
        _stateCache.Changed += () => DispatcherQueue.TryEnqueue(ApplyCoreState);
        foreach (var actions in new[] { _itsActions, _chargeActions, _flipActions, _startupActions })
            actions.Changed += () => DispatcherQueue.TryEnqueue(ApplyCoreState);
        _keepAwake.Changed += () => DispatcherQueue.TryEnqueue(RefreshKeepAwakeCards);
        _gpu.SuspendKeepAwake = () => _keepAwake.SuspendForGpuModeAsync(_gpu.StateRevision);
        _gpu.CompleteKeepAwake = actual => _keepAwake.CompleteGpuModeAsync(
            actual == 0 ? NvidiaGpuHelper.HasNvidiaDisplayDevice() : _stateCache.Snapshot.NvidiaGpuSupported, actual, _gpu.StateRevision);

        Closed += MainWindow_Closed;
        InitializeHiddenTrayHost();
        try { _systemEvents = new SystemEventMonitor(_mainHwnd); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("System event registration failed: " + ex.Message);
            ShowChild(new InfoWindow("系统事件监听不可用", "无法监听电源及显示变化，智能显卡模式不可用。请重新启动应用。"));
        }
        if (_systemEvents is not null)
        {
            // Color management needs AC/DC events even on machines without GPU modes.
            _systemEvents.EnablePowerNotifications();
            _systemEvents.PowerChanged += () => _ = RefreshKeepAwakeForSystemChangeAsync();
            _systemEvents.DisplayChanged += () => _ = RefreshKeepAwakeForSystemChangeAsync();
            _systemEvents.SleepStateChanged += suspended => _ = RefreshKeepAwakeForSystemChangeAsync(suspended);
            _systemEvents.DisplayPowerChanged += displayOn => _ = RefreshKeepAwakeForSystemChangeAsync(displayOn: displayOn);
            _systemEvents.EnableDisplayPowerNotifications();
            _systemEvents.PowerChanged += () => _ = RefreshGpuForSystemChangeAsync("电源事件");
            _systemEvents.DisplayChanged += () => _ = RefreshGpuForSystemChangeAsync("屏幕事件", displayChanged: true);
            _systemEvents.PowerChanged += () => DispatcherQueue.TryEnqueue(ScheduleColorRefresh);
            _systemEvents.PowerChanged += () => DispatcherQueue.TryEnqueue(() =>
            {
                _trayMenuWindow?.RefreshPowerSource();
                _controlCenterWindow?.RefreshPowerSource();
            });
            _systemEvents.DisplayChanged += () => _ = _projection.RefreshAsync();
            // DisplayChanged also covers resume and DBT_DEVNODES_CHANGED.
            _systemEvents.DisplayChanged += () =>
            {
                _ = _pad.RefreshAsync();
                _ = _screen.RefreshAsync();
            };
            _systemEvents.DisplayChanged += () => DispatcherQueue.TryEnqueue(ScheduleColorRefresh);
            _systemEvents.AppearanceChanged += () => DispatcherQueue.TryEnqueue(() =>
            {
                _ = _pad.RefreshAsync();
                _trayMenuWindow?.RefreshAppearance();
                _controlCenterWindow?.RefreshAppearance();
            });
        }
        _gpu.Changed += () => DispatcherQueue.TryEnqueue(() =>
        {
            if (_exiting) return;
            if (_gpu.Snapshot.Supported && _gpu.Snapshot.Available)
            {
                _gpu.AutoEventsAvailable = _systemEvents?.EnablePowerNotifications() ?? false;
                // Publish the completed GPU read directly, including Auto retries.
                // Never defer this behind window activation or a full-window refresh.
                _stateCache.UpdateNvidiaPresence(_gpu.Snapshot.NvidiaPresent);
            }
            _featurePanels?.Render();
            // The mode may change before PnP removes the NVIDIA device. Update
            // visibility even when UpdateNvidiaPresence did not raise Changed.
            ApplyCoreState();
        });
        _ = InitializeGpuAndKeepAwakeAsync();
        _hpd.Changed += () => DispatcherQueue.TryEnqueue(() => _featurePanels?.Render());
        _ = _hpd.RefreshAsync();
        _color.Changed += () => DispatcherQueue.TryEnqueue(() => _featurePanels?.Render());
        _ = _color.RefreshAsync();
        _audio.Changed += () => DispatcherQueue.TryEnqueue(() => _featurePanels?.Render());
        _ = _audio.RefreshAsync();
        _keyboardBacklight.Changed += () => DispatcherQueue.TryEnqueue(() => _featurePanels?.Render());
        _ = _keyboardBacklight.RefreshAsync();
        _projection.Changed += () => DispatcherQueue.TryEnqueue(() =>
        {
            _trayMenuWindow?.RefreshProjection();
            _featurePanels?.RenderProjection();
        });
        _ = _projection.RefreshAsync();
        _alwaysOnUsb.Changed += () => DispatcherQueue.TryEnqueue(() => _featurePanels?.Render());
        _ = _alwaysOnUsb.RefreshAsync();
        foreach (var control in new[] { _pad, _screen })
        {
            control.Changed += () => DispatcherQueue.TryEnqueue(() => _featurePanels?.RenderTouch());
            _ = control.RefreshAsync();
        }
        _updates.Changed += () => DispatcherQueue.TryEnqueue(RefreshUpdateCard);
        _ = InitializeCoreAsync();
    }

    private void InitializeHiddenTrayHost()
    {
        _mainHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Title = QuickSettingsHost.OwnerWindowTitle;
        ApplyIconPlacement(UserSettingsStore.Get("IconPlacement", IconPlacement.Tray));

        // Keep the HWND/message pump alive, but never present this host
        // window to the user. Because App.OnLaunched no longer calls Activate(),
        // this window is never shown even for a single frame.
        try
        {
            AppWindow.IsShownInSwitchers = false;
        }
        catch
        {
        }

        AppWindow.Hide();
        _ = ShowWindow(_mainHwnd, SW_HIDE);
    }

    private void SelectIconPlacement(IconPlacement placement)
    {
        if (_iconPlacement != placement)
        {
            UserSettingsStore.Set("IconPlacement", placement);
            ApplyIconPlacement(placement);
        }
        RefreshIconOptions();
    }

    private void ApplyIconPlacement(IconPlacement placement)
    {
        _iconPlacement = Enum.IsDefined(placement) ? placement : IconPlacement.Tray;
        bool quick = _iconPlacement == IconPlacement.QuickSettings && QuickSettingsHost.Supported;
        if (quick && _quickSettings is null)
        {
            try
            {
                _quickSettings = new QuickSettingsHost(
                    _mainHwnd,
                    (revision, showTray) => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_exiting || _iconPlacement != IconPlacement.QuickSettings || _quickSettings?.Revision != revision) return;
                        UpdateTrayIcon(showTray);
                    }),
                    right => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_exiting || _iconPlacement != IconPlacement.QuickSettings) return;
                        if (right) ShowTrayMenu(fromQuickSettings: true);
                        else ToggleControlCenter(fromQuickSettings: true);
                    }));
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Quick Settings initialization failed: " + ex.Message); }
        }
        _quickSettings?.SetEnabled(quick);
        UpdateTrayIcon(!quick || _quickSettings is null);
    }

    private void UpdateTrayIcon(bool visible)
    {
        if (!visible)
        {
            _trayIcon?.Dispose();
            _trayIcon = null;
        }
        else if (_trayIcon is null)
        {
            _trayIcon = new NativeTrayIcon(_mainHwnd, BuildTooltip(_stateCache.Snapshot));
            _trayIcon.LeftClick += () => DispatcherQueue.TryEnqueue(() => ToggleControlCenter());
            _trayIcon.RightClick += TrayIcon_Click;
        }
    }

    private void RefreshIconOptions() => _controlCenterWindow?.SetIconOptions(
        _iconPlacement, QuickSettingsHost.Supported, SelectIconPlacement);

    private void TrayIcon_Click()
    {
        DispatcherQueue.TryEnqueue(() => ShowTrayMenu());
    }

    private void ShowTrayMenu(bool fromQuickSettings = false)
    {
        if (!_exiting) ShowSettingsWindow(false, fromQuickSettings);
    }

    private void ShowControlCenter(bool fromQuickSettings = false)
    {
        if (_controlCenterWindow is not null)
        {
            _controlCenterWindow.ShowInForeground(fromQuickSettings);
            return;
        }
        ShowSettingsWindow(true, fromQuickSettings);
    }

    private void ToggleControlCenter(bool fromQuickSettings = false)
    {
        if (_exiting) return;
        if (_controlCenterWindow is { } window)
            window.Close(); // Closed releases panels and clears the window reference.
        else
            ShowControlCenter(fromQuickSettings);
    }

    internal void RequestOpenControlCenter() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_exiting) ShowControlCenter();
    });

    internal void RequestOpenMiniWindow() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_exiting) ShowTrayMenu();
    });

    private void ShowSettingsWindow(bool fullWindow, bool fromQuickSettings = false)
    {
        // Critical path: cache only. No WMI, EnergyDrv, registry/service state
        // probing, or schtasks query is performed before the window is shown.
        AppRuntimeSnapshot state = GetWindowState();
        _trayIcon?.SetTooltip(BuildTooltip(state));

        try
        {
            try
            {
                if (!fullWindow)
                    _trayMenuWindow?.Close();
            }
            catch
            {
            }

            var menu = new TrayMenuWindow(
                ownerHwnd: _mainHwnd,
                modelName: state.MachineInfo.DisplayModel,
                itsCapabilities: state.ItsCapabilities,
                snapshot: state.ItsMode,
                batterySnapshot: state.BatteryCharge,
                nightChargeSnapshot: state.NightCharge,
                flipToStartSnapshot: state.FlipToStart,
                nvidiaGpuSupported: state.NvidiaGpuSupported,
                startupEnabled: state.StartupEnabled,
                setMode: SetModeAsync,
                setChargeOption: SetChargeOptionAsync,
                setFlipToStart: SetFlipToStartAsync,
                killGpuApps: KillGpuAppsDirectAsync,
                restartGpu: () => RestartGpuDirectAsync(fullWindow),
                setStartup: SetStartupAsync,
                showInfo: (title, message) =>
                    ShowChild(new InfoWindow(title, message)),
                exitApp: ExitApplication,
                restartHotkeys: LenovoHotkeyService.RestartAsync,
                projection: _projection,
                fullWindow: fullWindow,
                keepAwake: _keepAwake.Snapshot,
                setKeepAwake: enabled => _gpuRestartRequested || _exiting
                    ? Task.FromResult(_keepAwake.Snapshot) : _keepAwake.SetEnabledAsync(enabled));
            menu.ApplyRefreshedState(state);

            if (fullWindow)
            {
                _controlCenterWindow = menu;
                _touchpadWatcher = new(() => _ = _pad.RefreshAsync());
                RefreshIconOptions();
                RefreshUpdateCard();
                _featurePanels = new FeaturePanels(menu, _gpu, _hpd, _color, _audio, _keyboardBacklight, _alwaysOnUsb, _pad, _screen);
                bool active = false;
                menu.Activated += (_, args) =>
                {
                    bool nowActive = args.WindowActivationState != WindowActivationState.Deactivated;
                    if (nowActive && !active && ReferenceEquals(_controlCenterWindow, menu))
                        _ = RefreshControlCenterAsync();
                    active = nowActive;
                };
            }
            else
                _trayMenuWindow = menu;

            menu.Closed += (_, _) =>
            {
                if (ReferenceEquals(_trayMenuWindow, menu))
                    _trayMenuWindow = null;
                if (ReferenceEquals(_controlCenterWindow, menu))
                {
                    _controlCenterWindow = null;
                    _touchpadWatcher?.Dispose();
                    _touchpadWatcher = null;
                    _featurePanels?.Dispose();
                    _featurePanels = null;
                    _audio.CancelRegistration();
                }
            };

            if (fullWindow)
                menu.ShowControlCenter(fromQuickSettings);
            else
                menu.ShowAtCursor(fromQuickSettings);

            // Once the cached UI is already visible, read the dynamic states as
            // one background refresh batch. When complete, apply them to the
            // still-open menu in place.
            if (!fullWindow)
            {
                _ = _projection.RefreshAsync();
                _ = RefreshCoreAsync();
            }
        }
        catch (Exception ex)
        {
            // Also cover TrayMenuWindow construction itself. A visual/control
            // creation failure must not terminate the resident tray process.
            ShowChild(new InfoWindow("托盘菜单显示失败", ex.ToString()));
        }
    }

    private async Task RefreshControlCenterAsync()
    {
        if (_exiting || _controlCenterRefreshing) return;
        _controlCenterRefreshing = true;
        try
        {
            await Task.WhenAll(RefreshCoreAsync(), _projection.RefreshAsync(), _gpu.RefreshAsync(), _hpd.RefreshAsync(),
                _color.RefreshAsync(), _audio.RefreshAsync(), _keyboardBacklight.RefreshAsync(), _alwaysOnUsb.RefreshAsync(),
                _pad.RefreshAsync(), _screen.RefreshAsync());
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Control center refresh failed: " + ex.GetType().Name);
        }
        finally { _controlCenterRefreshing = false; }
    }

    private void ScheduleColorRefresh()
    {
        if (_exiting) return;
        _colorRefreshDebounce?.Cancel();
        _colorRefreshDebounce?.Dispose();
        _colorRefreshDebounce = new CancellationTokenSource();
        _ = RefreshColorForSystemChangeAsync(_colorRefreshDebounce.Token);
    }

    private async Task RefreshColorForSystemChangeAsync(CancellationToken token)
    {
        try
        {
            // Windows applies battery HDR policy asynchronously. Two bounded,
            // coalesced reads cover settling without introducing periodic polling.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await Task.Delay(750, token);
                if (_exiting || token.IsCancellationRequested) return;
                await _color.RefreshAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Color event refresh failed: " + ex.Message);
        }
    }

    private async Task RefreshKeepAwakeForSystemChangeAsync(bool? suspended = null, bool? displayOn = null)
    {
        if (_exiting) return;
        try
        {
            if (suspended is { } sleeping) await _keepAwake.SetSuspendedAsync(sleeping);
            else if (displayOn is { } on) await _keepAwake.SetDisplayOnAsync(on);
            else await _keepAwake.RefreshEnvironmentAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Keep-awake event handling failed: " + ex.GetType().Name);
        }
    }

    private async Task RefreshGpuForSystemChangeAsync(string trigger, bool displayChanged = false)
    {
        if (_exiting) return;
        try
        {
            System.Diagnostics.Debug.WriteLine("GPU 后台刷新：" + trigger);
            // The hidden message host owns these subscriptions for the app lifetime.
            // The service reads in every mode; only Auto is allowed to apply policy.
            await _gpu.HandleSystemChangeAsync(displayChanged);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("GPU 事件处理失败：" + ex.Message);
        }
        finally
        {
            // Refresh both menus even when a focus-triggered batch is in flight.
            if (!_exiting) await RefreshCoreAsync();
        }
    }

    private AppRuntimeSnapshot GetWindowState()
    {
        var state = _stateCache.Snapshot;
        var mode = _gpu.Snapshot;
        // UI-only projection: leave actual presence and the persisted keep-awake
        // preference untouched so a paused preference can resume later.
        return state with { NvidiaGpuSupported = GpuKeepAwakePolicy.ShowGpuControls(
            state.NvidiaGpuSupported, mode.Supported, mode.ActualMode),
            ItsAvailable = state.ItsAvailable && _itsActions.IsResponsive,
            BatteryAvailable = state.BatteryAvailable && _chargeActions.IsResponsive,
            NightAvailable = state.NightAvailable && _chargeActions.IsResponsive,
            FlipAvailable = state.FlipAvailable && _flipActions.IsResponsive,
            StartupAvailable = state.StartupAvailable && _startupActions.IsResponsive };
    }

    private void ApplyCoreState()
    {
        if (_exiting) return;
        AppRuntimeSnapshot state = GetWindowState();
        _trayIcon?.SetTooltip(BuildTooltip(state));
        _trayMenuWindow?.ApplyRefreshedState(state);
        _controlCenterWindow?.ApplyRefreshedState(state);
        RefreshKeepAwakeCards();
        _ = ConfigureKeepAwakeAsync();
        RefreshUpdateCard();
    }

    private async Task InitializeGpuAndKeepAwakeAsync()
    {
        try { await _gpu.InitializeAsync(() => _systemEvents?.EnablePowerNotifications() ?? false); }
        finally { _gpuInitializationComplete = true; await ConfigureKeepAwakeAsync(); }
    }

    private async Task ConfigureKeepAwakeAsync()
    {
        if (_exiting || !_gpuInitializationComplete) return;
        try
        {
            var mode = _gpu.Snapshot;
            await _keepAwake.ConfigureAsync(_stateCache.Snapshot.NvidiaGpuSupported,
                mode with { Available = mode.Available && _gpu.IsResponsive });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Keep-awake setup failed: " + ex.GetType().Name); }
    }

    private void RefreshKeepAwakeCards()
    {
        if (_exiting) return;
        _trayMenuWindow?.ApplyKeepAwakeState(_keepAwake.Snapshot);
        _controlCenterWindow?.ApplyKeepAwakeState(_keepAwake.Snapshot);
    }

    private async Task InitializeCoreAsync()
    {
        try
        {
            foreach (int delay in new[] { 0, 5000, 15000 })
            {
                await Task.Delay(delay, _lifetime.Token);
                if (_exiting) return;
                await RefreshCoreAsync();
                if (_stateCache.Snapshot.ItsCapabilities.Supported) break;
            }
        }
        catch (OperationCanceledException) { }
    }

    private Task RefreshCoreAsync() => _coreRefreshQueue.Enqueue(async () =>
    {
        try
        {
            if (_exiting) return;
            await _stateCache.RefreshDynamicAsync().ConfigureAwait(false);
            DispatcherQueue.TryEnqueue(ApplyCoreState);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Core refresh: " + ex.GetType().Name); }
    }, refresh: true);

    private static string BuildTooltip(AppRuntimeSnapshot state)
    {
        return "Yoga控制中心";
    }

    private async Task<ItsSetResult> SetModeAsync(ItsMode mode)
    {
        try
        {
            ItsCapabilitySnapshot capabilities =
                _stateCache.Snapshot.ItsCapabilities;

            ItsSetResult result =
                await _itsActions.ExecuteAsync(async () =>
                {
                    var actual = await LenovoItsHelper.SetModeAsync(mode, capabilities);
                    _stateCache.UpdateItsMode(actual.Snapshot);
                    return actual;
                });
            _trayIcon?.SetTooltip(BuildTooltip(_stateCache.Snapshot));

            if (!result.Verified)
            {
                ShowChild(new InfoWindow(
                    "Yoga ITS",
                    $"切换命令已发送，但注册表当前显示：{result.Snapshot.DisplayName}。\n\n" +
                    "程序不会直接写 ITS 状态注册表；这里只用它确认联想性能服务的回读结果。"));
            }

            return result;
        }
        catch (Exception ex)
        {
            ShowChild(new InfoWindow(
                "切换失败",
                ex.Message));

            return new ItsSetResult(
                _stateCache.Snapshot.ItsMode,
                Verified: false);
        }
    }

    private Task<BatterySelectionResult> SetChargeOptionAsync(BatteryChargeMode mode, bool night) =>
        _chargeActions.ExecuteAsync(async () =>
        {
            var result = await BatteryChargeSelection.ApplyAsync(mode, night,
                LenovoBatteryHelper.ReadNightCharge, LenovoBatteryHelper.ReadChargeMode,
                LenovoBatteryHelper.SetNightChargeAsync, LenovoBatteryHelper.SetChargeModeAsync);
            _stateCache.UpdateBatterySelection(result.Charge, result.Night);
            return result;
        });

    private Task<FlipToStartResult> SetFlipToStartAsync(bool enabled) => _flipActions.ExecuteAsync(async () =>
    {
        FlipToStartResult result =
            await LenovoFlipToStartHelper.SetAsync(enabled);

        _stateCache.UpdateFlipToStart(result.Snapshot);
        return result;
    });

    private Task<StartupTaskResult> SetStartupAsync(bool enabled) => _startupActions.ExecuteAsync(async () =>
    {
        StartupTaskResult result =
            await StartupTaskHelper.SetEnabledAsync(enabled);

        if (result.Enabled is bool actual)
            _stateCache.UpdateStartup(actual);

        return result;
    });

    private async Task KillGpuAppsDirectAsync()
    {
        try
        {
            IReadOnlyList<GpuProcessInfo> all =
                NvidiaGpuHelper.QueryActiveApplications();

            IReadOnlyList<GpuProcessInfo> candidates =
                NvidiaGpuHelper.GetKillCandidates(all);

            if (candidates.Count == 0)
                return;

            GpuActionResult result =
                await NvidiaGpuHelper.KillProcessesAsync(
                    candidates);

            if (!result.Success)
            {
                ShowChild(new InfoWindow(
                    "独显休眠处理未完全成功",
                    result.Message));
            }
        }
        catch (Exception ex)
        {
            ShowChild(new InfoWindow(
                "结束独显占用进程失败",
                ex.Message));
        }
    }

    private async Task RestartGpuDirectAsync(bool fullWindow)
    {
        if (_gpuRestartRequested || _updateRequested || _exiting) return;
        _gpuRestartRequested = true;
        try
        {
            var window = fullWindow ? _controlCenterWindow : _trayMenuWindow;
            if (window is null || !await window.ConfirmGpuRestartAsync()) return;
            if (_exiting || _updateRequested) return;
            await GpuDeviceRestartClient.StartAsync(_controlCenterWindow is not null, _trayMenuWindow is not null);
            await ExitApplicationAsync();
        }
        catch (Exception ex)
        {
            ShowChild(new InfoWindow(
                "重启独显设备失败",
                ex.Message));
        }
        finally { _gpuRestartRequested = false; }
    }

    private void ShowChild(Window window)
    {
        _childWindows.Add(window);
        window.Closed += (_, _) =>
            _childWindows.Remove(window);
        window.Activate();
    }

    private void RefreshUpdateCard()
    {
        if (_exiting || _controlCenterWindow is not { } menu) return;
        menu.SetAvailableUpdate(_updates.Available, _updates.Busy, () => InstallUpdateAsync(menu));
    }

    private async Task InstallUpdateAsync(TrayMenuWindow menu)
    {
        if (_updateRequested || _gpuRestartRequested || _exiting || _updates.Available is not { } release) return;
        _updateRequested = true;
        try
        {
            if (!await menu.ConfirmUpdateAsync(release.Version)) return;
            await _updates.StartInstallerAsync(release);
            await ExitApplicationAsync();
        }
        catch (Exception ex)
        {
            if (!_exiting) ShowChild(new InfoWindow("更新失败", ex.Message + "\n现有程序未被替换，可以稍后重试。"));
        }
        finally { _updateRequested = false; }
    }

    private void ExitApplication()
        => _ = ExitApplicationAsync();

    private async Task ExitApplicationAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _lifetime.Cancel();
        _colorRefreshDebounce?.Cancel();
        _colorRefreshDebounce?.Dispose();
        _gpu.CancelPendingOperations();
        _audio.CancelRegistration();
        _color.CancelPendingOperations();
        _updates.Dispose();
        _touchpadWatcher?.Dispose();
        _touchpadWatcher = null;
        _systemEvents?.Dispose();
        _systemEvents = null;
        try
        {
            await Task.WhenAll(_keepAwake.DisposeAsync().AsTask(), _gpu.DisposeAsync().AsTask(), _hpd.DisposeAsync().AsTask(),
                _projection.DisposeAsync().AsTask(), _color.DisposeAsync().AsTask(), _audio.DisposeAsync().AsTask(), _keyboardBacklight.DisposeAsync().AsTask(), _alwaysOnUsb.DisposeAsync().AsTask(), _itsActions.DisposeAsync().AsTask(),
                _pad.DisposeAsync().AsTask(), _screen.DisposeAsync().AsTask(),
                _chargeActions.DisposeAsync().AsTask(), _flipActions.DisposeAsync().AsTask(),
                _startupActions.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Feature cleanup: " + ex.Message); }
        DisposeTray();
        Close();
        Environment.Exit(0);
    }

    private void MainWindow_Closed(
        object sender,
        WindowEventArgs args)
    {
        DisposeTray();
    }

    private void DisposeTray()
    {
        _quickSettings?.Dispose();
        _quickSettings = null;
        try
        {
            _trayMenuWindow?.Close();
            _controlCenterWindow?.Close();
            _trayIcon?.Dispose();
            _trayIcon = null;
        }
        catch
        {
        }
    }

    private const int SW_HIDE = 0;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(
        System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(
        nint hWnd,
        int nCmdShow);
}
