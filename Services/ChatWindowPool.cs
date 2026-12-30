using System.Windows;
using System.Windows.Threading;

namespace FastAsk.Services;

/// <summary>
/// Keeps one unused empty ChatWindow pre-warmed in RAM so pressing the global hotkey
/// displays a ready window immediately without construction lag.
/// </summary>
internal sealed class ChatWindowPool
{
    const bool IsLogEnabled = true;

    readonly AntigravityClient _client;
    readonly Action _openSettings;
    readonly List<ChatWindow> _openWindows = [];
    readonly List<Task> _pendingArchiveTasks = [];
    ChatWindow? _prewarmedWindow;
    bool _isShuttingDown;

    /// <summary>Creates a pool bound to the shared Antigravity client.</summary>
    /// <param name="client">Shared API client instance.</param>
    /// <param name="openSettings">Callback invoked when any chat window opens Settings.</param>
    public ChatWindowPool(AntigravityClient client, Action openSettings)
    {
        _client = client;
        _openSettings = openSettings;
    }

    /// <summary>Ensures one empty hidden window is already created and initialized in RAM.</summary>
    public void EnsurePrewarmed()
    {
        if (_isShuttingDown || _prewarmedWindow is not null)
            return;

        var sw = Stopwatch.StartNew();
        var window = new ChatWindow(_client, _openSettings, OnWindowArchiveStarted, OnWindowRemoved);
        window.Prewarm();
        _prewarmedWindow = window;
        sw.Stop();
        Log($"Pre-warmed empty chat window in RAM; elapsedMs={sw.Elapsed.TotalMilliseconds:F1}", isRun: IsLogEnabled);
    }

    /// <summary>Shows the pre-warmed chat window immediately and replenishes the standby window.</summary>
    public void ShowNextWindow()
    {
        if (_isShuttingDown)
            return;

        var sw = Stopwatch.StartNew();
        ChatWindow window = _prewarmedWindow ?? new ChatWindow(_client, _openSettings, OnWindowArchiveStarted, OnWindowRemoved);
        _prewarmedWindow = null;

        _openWindows.Add(window);
        window.RevealAndFocus();
        sw.Stop();
        Log($"Revealed pre-warmed chat window; elapsedMs={sw.Elapsed.TotalMilliseconds:F1}; openCount={_openWindows.Count}", isRun: IsLogEnabled);

        // Create the next empty standby window on the UI dispatcher so it is always ready in RAM.
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(EnsurePrewarmed, DispatcherPriority.Background);
    }

    /// <summary>Closes all open windows, destroys the standby window, and waits briefly for archiving tasks.</summary>
    public void ShutdownAndArchiveAll()
    {
        _isShuttingDown = true;

        if (_prewarmedWindow is not null)
        {
            var standby = _prewarmedWindow;
            _prewarmedWindow = null;
            standby.ForceDisposeWithoutArchive();
        }

        foreach (var window in _openWindows.ToArray())
            window.Close();

        Task[] tasks;
        lock (_pendingArchiveTasks)
            tasks = [.. _pendingArchiveTasks.Where(t => !t.IsCompleted)];

        if (tasks.Length > 0)
        {
            Log($"Waiting for {tasks.Length} archive task(s) before exit.", isRun: IsLogEnabled);
            try
            {
                Task.WaitAll(tasks, TimeSpan.FromSeconds(4));
            }
            catch (Exception ex)
            {
                Log($"Shutdown archive wait finished with error; err={ex.Message}", isRun: IsLogEnabled);
            }
        }
    }

    void OnWindowArchiveStarted(Task archiveTask)
    {
        lock (_pendingArchiveTasks)
        {
            _pendingArchiveTasks.RemoveAll(t => t.IsCompleted);
            _pendingArchiveTasks.Add(archiveTask);
        }
    }

    void OnWindowRemoved(ChatWindow window) => _openWindows.Remove(window);
}
