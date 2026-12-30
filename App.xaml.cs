using System.Windows;
using FastAsk.Localization;
using FastAsk.Services;

namespace FastAsk;

/// <summary>Application entry point managing single-instance activation, hotkey, startup registration, tray icon, and pre-warmed window pool.</summary>
public partial class App : System.Windows.Application
{
    const bool IsLogEnabled = true;

    Mutex? _singleInstanceMutex;
    EventWaitHandle? _wakeEvent;
    CancellationTokenSource? _wakeListenerCts;
    AntigravityClient? _client;
    QuotaMetricsService? _quotaMetrics;
    GlobalHotkeyService? _hotkeyService;
    TrayIconService? _trayService;
    ChatWindowPool? _windowPool;
    SettingsWindow? _settingsWindow;

    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            TrySignalExistingInstance();
            Shutdown(0);
            return;
        }

        var init = ApplicationServices.Initialize();
        if (!init.Succeeded)
        {
            System.Windows.MessageBox.Show(
                init.Error?.Message ?? "Initialization failed.",
                AppTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log($"Unhandled dispatcher exception: {args.Exception}", isRun: true);
            args.Handled = true;
        };

        // Ensure standard Windows HKCU Run startup matches the persisted setting (enabled by default).
        RunSafely(() => StartupRegistrationService.Apply(Settings.StartWithWindows.Value));

        _client = new AntigravityClient();
        _quotaMetrics = new QuotaMetricsService(_client);
        _windowPool = new ChatWindowPool(_client, _quotaMetrics, OpenSettings);
        _trayService = new TrayIconService();
        _trayService.NewChatRequested += () => _windowPool.ShowNextWindow();
        _trayService.SettingsRequested += OpenSettings;
        _trayService.ExitRequested += ShutdownApp;

        _hotkeyService = new GlobalHotkeyService();
        _hotkeyService.HotkeyPressed += () => _windowPool.ShowNextWindow();
        bool hotkeyOk = RegisterConfiguredHotkey();
        if (!hotkeyOk)
        {
            _trayService.ShowBalloon(
                AppTitle,
                string.Format(Strings.StatusHotkeyFailed, Settings.HotkeyLabel.Value),
                isWarning: true);
        }

        StartSingleInstanceWakeListener();

        // Warm up the Antigravity connection and model list in the background without blocking startup.
        _ = RunSafelyAsync(async token =>
        {
            await _client.GetModelsAsync(cancellationToken: token);
        });

        // Pre-warm one empty window in RAM immediately.
        _windowPool.EnsurePrewarmed();

        bool startInBackground = e.Args.Any(arg =>
            string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase)
            || string.Equals(arg, "-b", StringComparison.OrdinalIgnoreCase));

        if (!startInBackground)
            _windowPool.ShowNextWindow();

        Log($"FastAsk started; hotkeyRegistered={hotkeyOk}; hotkey={Settings.HotkeyLabel.Value}; startWithWindows={Settings.StartWithWindows.Value}; background={startInBackground}", isRun: IsLogEnabled);
    }

    bool RegisterConfiguredHotkey()
    {
        if (_hotkeyService is null)
            return false;

        int vk = Settings.HotkeyVirtualKey.Value > 0 ? Settings.HotkeyVirtualKey.Value : DefaultHotkeyVirtualKeyOem102;
        string mods = string.IsNullOrWhiteSpace(Settings.HotkeyModifiers.Value) ? DefaultHotkeyModifiers : Settings.HotkeyModifiers.Value;
        return _hotkeyService.Register(mods, vk);
    }

    void StartSingleInstanceWakeListener()
    {
        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, SingleInstanceWakeEventName);
        _wakeListenerCts = new CancellationTokenSource();
        var token = _wakeListenerCts.Token;

        _ = Task.Run(() =>
        {
            WaitHandle[] handles = [_wakeEvent, token.WaitHandle];
            while (!token.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0)
                    Dispatcher.BeginInvoke(() => _windowPool?.ShowNextWindow());
                else
                    break;
            }
        }, token);
    }

    static void TrySignalExistingInstance()
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(SingleInstanceWakeEventName);
            existing.Set();
        }
        catch (Exception ex)
        {
            Log($"Failed to signal existing instance; err={ex.Message}", isRun: IsLogEnabled);
        }
    }

    void OpenSettings()
    {
        if (_client is null)
            return;

        if (_settingsWindow is not null)
        {
            _settingsWindow.Topmost = Settings.AlwaysOnTop.Value;
            _settingsWindow.Activate();
            GlobalHotkeyService.ForceForeground(new System.Windows.Interop.WindowInteropHelper(_settingsWindow).Handle);
            return;
        }

        _settingsWindow = new SettingsWindow(_client, RegisterConfiguredHotkey)
        {
            Topmost = Settings.AlwaysOnTop.Value
        };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
        GlobalHotkeyService.ForceForeground(new System.Windows.Interop.WindowInteropHelper(_settingsWindow).Handle);
    }

    void ShutdownApp()
    {
        Log("FastAsk shutdown requested.", isRun: IsLogEnabled);
        _wakeListenerCts?.Cancel();
        _hotkeyService?.Dispose();
        _trayService?.Dispose();
        _windowPool?.ShutdownAndArchiveAll();
        _client?.Dispose();
        _wakeEvent?.Dispose();
        _wakeListenerCts?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }
}
