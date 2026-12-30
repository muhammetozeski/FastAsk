using System.Windows.Threading;

namespace FastAsk.Services;

/// <summary>
/// Keeps one unused empty ChatWindow pre-warmed in RAM so pressing the global hotkey
/// displays a ready window immediately without construction lag, and manages delayed archiving.
/// </summary>
internal sealed class ChatWindowPool
{
    const bool IsLogEnabled = true;

    readonly AntigravityClient _client;
    readonly QuotaMetricsService _quotaMetrics;
    readonly Action _openSettings;
    readonly List<ChatWindow> _openWindows = [];
    readonly List<Task> _pendingArchiveTasks = [];
    readonly CancellationTokenSource _shutdownFlushCts = new();
    ChatWindow? _prewarmedWindow;
    bool _isShuttingDown;

    /// <summary>Creates a pool bound to the shared Antigravity client and metrics service.</summary>
    public ChatWindowPool(AntigravityClient client, QuotaMetricsService quotaMetrics, Action openSettings)
    {
        _client = client;
        _quotaMetrics = quotaMetrics;
        _openSettings = openSettings;
    }

    /// <summary>Ensures one empty hidden window is already created and initialized in RAM.</summary>
    public void EnsurePrewarmed()
    {
        if (_isShuttingDown || _prewarmedWindow is not null)
            return;

        var sw = Stopwatch.StartNew();
        var window = new ChatWindow(_client, _quotaMetrics, _openSettings, ScheduleArchive, OnWindowRemoved);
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
        ChatWindow window = _prewarmedWindow ?? new ChatWindow(_client, _quotaMetrics, _openSettings, ScheduleArchive, OnWindowRemoved);
        _prewarmedWindow = null;

        _openWindows.Add(window);
        window.RevealAndFocus();
        sw.Stop();
        Log($"Revealed pre-warmed chat window; elapsedMs={sw.Elapsed.TotalMilliseconds:F1}; openCount={_openWindows.Count}", isRun: IsLogEnabled);

        System.Windows.Application.Current?.Dispatcher.BeginInvoke(EnsurePrewarmed, DispatcherPriority.Background);
    }

    /// <summary>Schedules archiving immediately or after the configured delay seconds.</summary>
    /// <param name="conversationId">Conversation to archive.</param>
    /// <param name="cancelTurnFirst">Whether an active turn should be canceled before archiving.</param>
    void ScheduleArchive(string conversationId, bool cancelTurnFirst)
    {
        int delaySeconds = Math.Max(0, Settings.ArchiveDelaySeconds.Value);
        Log($"Scheduling archive; id={conversationId}; delaySeconds={delaySeconds}; cancelFirst={cancelTurnFirst}", isRun: IsLogEnabled);

        var archiveTask = RunSafelyAsync(async _ =>
        {
            if (cancelTurnFirst)
            {
                try
                {
                    await _client.CancelTurnAsync(conversationId);
                }
                catch (Exception ex)
                {
                    Log($"Cancel before archive failed; continuing archive; id={conversationId}; err={ex.Message}", isRun: IsLogEnabled);
                }
            }

            if (delaySeconds > 0 && !_isShuttingDown)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), _shutdownFlushCts.Token);
                }
                catch (OperationCanceledException)
                {
                    Log($"Archive delay flushed early for shutdown; id={conversationId}", isRun: IsLogEnabled);
                }
            }

            await _client.ArchiveConversationAsync(conversationId);
        });

        lock (_pendingArchiveTasks)
        {
            _pendingArchiveTasks.RemoveAll(t => t.IsCompleted);
            _pendingArchiveTasks.Add(archiveTask);
        }
    }

    /// <summary>Closes all open windows, flushes delayed archive timers, and waits briefly for archiving tasks.</summary>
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

        _shutdownFlushCts.Cancel();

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

        _shutdownFlushCts.Dispose();
    }

    void OnWindowRemoved(ChatWindow window) => _openWindows.Remove(window);
}
