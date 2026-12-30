using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using FastAsk.Localization;
using FastAsk.Models;
using FastAsk.Services;

namespace FastAsk;

/// <summary>
/// Incognito-like quick chat window that creates a conversation on the first message,
/// streams replies with expandable tool call details and end-of-message metrics,
/// and archives on close unless closed via the keep button.
/// </summary>
public partial class ChatWindow : Window
{
    const bool IsLogEnabled = true;

    readonly AntigravityClient _client;
    readonly QuotaMetricsService _quotaMetrics;
    readonly Action _openSettings;
    readonly Action<string, bool> _scheduleArchive;
    readonly Action<ChatWindow> _onRemoved;
    readonly ObservableCollection<ChatMessageViewModel> _messages = [];

    ModelCatalogSnapshot? _catalog;
    string? _conversationId;
    CancellationTokenSource? _activeTurnCts;
    CancellationTokenSource? _quotaPollCts;
    bool _isBusy;
    bool _isClosingOrDisposed;
    bool _suppressArchive;
    bool _isLoadingModels;
    bool _wasRevealed;

    internal ChatWindow(
        AntigravityClient client,
        QuotaMetricsService quotaMetrics,
        Action openSettings,
        Action<string, bool> scheduleArchive,
        Action<ChatWindow> onRemoved)
    {
        InitializeComponent();
        _client = client;
        _quotaMetrics = quotaMetrics;
        _openSettings = openSettings;
        _scheduleArchive = scheduleArchive;
        _onRemoved = onRemoved;

        MessagesItemsControl.ItemsSource = _messages;
        ApplySavedBoundsOrCenter();
        Topmost = Settings.AlwaysOnTop.Value;

        ApplyLocalization();
        PopulateModelsFromCacheOrDefault();

        LocManager.LanguageChanged += OnLanguageChanged;
        SettingsManager.SettingsSaved += OnSettingsSaved;
        Closed += ChatWindow_Closed;
        Closing += ChatWindow_Closing;
    }

    /// <summary>Initializes the native HWND and layout in RAM while staying hidden.</summary>
    internal void Prewarm()
    {
        new WindowInteropHelper(this).EnsureHandle();
        Measure(new System.Windows.Size(Width, Height));
        Arrange(new Rect(0, 0, Width, Height));
        UpdateLayout();
        Hide();
    }

    /// <summary>Displays the pre-warmed window immediately, focuses input, and refreshes models asynchronously.</summary>
    internal void RevealAndFocus()
    {
        _wasRevealed = true;
        Topmost = Settings.AlwaysOnTop.Value;
        ApplySavedBoundsOrCenter();
        Show();
        Activate();

        var hwnd = new WindowInteropHelper(this).Handle;
        GlobalHotkeyService.ForceForeground(hwnd);
        InputTextBox.Focus();
        Keyboard.Focus(InputTextBox);

        _ = LoadModelsAsync();
    }

    /// <summary>Disposes an unused pre-warmed window during application exit without archiving.</summary>
    internal void ForceDisposeWithoutArchive()
    {
        _suppressArchive = true;
        _isClosingOrDisposed = true;
        Close();
    }

    void ApplySavedBoundsOrCenter()
    {
        if (Settings.RememberWindowBounds.Value)
        {
            Width = Math.Clamp(Settings.WindowWidth.Value, MinWidth, 1600);
            Height = Math.Clamp(Settings.WindowHeight.Value, MinHeight, 1200);

            double left = Settings.WindowLeft.Value;
            double top = Settings.WindowTop.Value;
            if (double.IsFinite(left) && double.IsFinite(top))
            {
                double minLeft = SystemParameters.VirtualScreenLeft;
                double minTop = SystemParameters.VirtualScreenTop;
                double maxLeft = minLeft + SystemParameters.VirtualScreenWidth - 100;
                double maxTop = minTop + SystemParameters.VirtualScreenHeight - 80;
                Left = Math.Clamp(left, minLeft, Math.Max(minLeft, maxLeft));
                Top = Math.Clamp(top, minTop, Math.Max(minTop, maxTop));
                return;
            }
        }
        else
        {
            Width = 660;
            Height = 560;
        }

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + (workArea.Height - Height) / 2.2;
    }

    void PersistBoundsIfEnabled()
    {
        if (!_wasRevealed || !Settings.RememberWindowBounds.Value || WindowState != WindowState.Normal)
            return;

        Settings.WindowWidth.Value = Math.Round(ActualWidth > 0 ? ActualWidth : Width);
        Settings.WindowHeight.Value = Math.Round(ActualHeight > 0 ? ActualHeight : Height);
        Settings.WindowLeft.Value = Math.Round(Left);
        Settings.WindowTop.Value = Math.Round(Top);
        ApplicationServices.SaveSettings();
    }

    void ApplyLocalization()
    {
        Title = Strings.AppTitle;
        TitleText.Text = Strings.AppTitle;
        IncognitoBadgeText.Text = Strings.IncognitoBadge;
        SettingsButton.ToolTip = Strings.ButtonSettings;
        CloseKeepButton.ToolTip = Strings.ButtonCloseWithoutArchive;
        CloseButton.ToolTip = Strings.ButtonClose;
        EmptyStateTitleText.Text = Strings.EmptyStateTitle;
        EmptyStateSubtitleText.Text = string.Format(Strings.EmptyStateSubtitle, CurrentHotkeyLabel());
        InputPlaceholderText.Text = Strings.InputPlaceholder;
        SendButton.Content = _isBusy ? Strings.ButtonStop : Strings.ButtonSend;

        if (!_isBusy && string.IsNullOrEmpty(_conversationId))
            StatusTextBlock.Text = Strings.StatusReady;

        foreach (var msg in _messages)
            msg.NotifyLocalizationChanged();
    }

    static string CurrentHotkeyLabel() =>
        string.IsNullOrWhiteSpace(Settings.HotkeyLabel.Value) ? DefaultHotkeyLabel : Settings.HotkeyLabel.Value;

    void OnLanguageChanged() => Dispatcher.BeginInvoke(ApplyLocalization);

    void OnSettingsSaved()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosingOrDisposed)
                return;
            Topmost = Settings.AlwaysOnTop.Value;
            EmptyStateSubtitleText.Text = string.Format(Strings.EmptyStateSubtitle, CurrentHotkeyLabel());
            if (_conversationId is null)
                ApplyModelSelection(Settings.DefaultModel.Value, Settings.DefaultEffort.Value);

            foreach (var msg in _messages)
                msg.RefreshSettingsVisibility();
        });
    }

    void PopulateModelsFromCacheOrDefault()
    {
        if (_client.CachedModels is { } cached)
        {
            BindCatalog(cached);
        }
        else
        {
            _isLoadingModels = true;
            try
            {
                ModelComboBox.ItemsSource = new[] { new ModelGroup(Settings.DefaultModel.Value, ["Low", "Medium", "High", "XHigh"]) };
                ModelComboBox.SelectedIndex = 0;
                EffortComboBox.ItemsSource = new[] { "Low", "Medium", "High", "XHigh" };
                EffortComboBox.SelectedItem = Settings.DefaultEffort.Value;
                if (EffortComboBox.SelectedItem is null)
                    EffortComboBox.SelectedIndex = 0;
            }
            finally
            {
                _isLoadingModels = false;
            }
        }
    }

    async Task LoadModelsAsync()
    {
        if (_catalog is not null)
            return;

        StatusTextBlock.Text = Strings.StatusConnecting;
        var result = await RunSafelyAsync(token => _client.GetModelsAsync(cancellationToken: token));
        if (_isClosingOrDisposed)
            return;

        if (result.Succeeded && result.Value is not null)
        {
            BindCatalog(result.Value);
            StatusTextBlock.Text = Strings.StatusConnected;
        }
        else
        {
            StatusTextBlock.Text = Strings.StatusOffline;
        }
    }

    void BindCatalog(ModelCatalogSnapshot catalog)
    {
        _catalog = catalog;
        _isLoadingModels = true;
        try
        {
            string desiredModel = ModelComboBox.SelectedItem is ModelGroup current && _conversationId is not null
                ? current.Name
                : Settings.DefaultModel.Value;
            string desiredEffort = EffortComboBox.SelectedItem as string is { Length: > 0 } currentEffort && _conversationId is not null
                ? currentEffort
                : Settings.DefaultEffort.Value;

            ModelComboBox.ItemsSource = catalog.Groups;
            ApplyModelSelection(desiredModel, desiredEffort);
        }
        finally
        {
            _isLoadingModels = false;
        }
    }

    void ApplyModelSelection(string? modelName, string? effort)
    {
        if (ModelComboBox.ItemsSource is not IEnumerable<ModelGroup> groups)
            return;

        var list = groups.ToList();
        if (list.Count == 0)
            return;

        var match = list.FirstOrDefault(g => string.Equals(g.Name, modelName, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(g => string.Equals(g.Name, DefaultModelName, StringComparison.OrdinalIgnoreCase))
            ?? list[0];

        bool prev = _isLoadingModels;
        _isLoadingModels = true;
        try
        {
            ModelComboBox.SelectedItem = match;
            UpdateEffortChoices(match, effort);
        }
        finally
        {
            _isLoadingModels = prev;
        }
    }

    void UpdateEffortChoices(ModelGroup group, string? preferredEffort)
    {
        if (group.Efforts.Length == 0)
        {
            EffortComboBox.ItemsSource = new[] { Strings.NoEffortOption };
            EffortComboBox.SelectedIndex = 0;
            EffortComboBox.IsEnabled = false;
            return;
        }

        EffortComboBox.IsEnabled = true;
        EffortComboBox.ItemsSource = group.Efforts;
        string? picked = group.Efforts.FirstOrDefault(e => string.Equals(e, preferredEffort, StringComparison.OrdinalIgnoreCase))
            ?? group.Efforts.FirstOrDefault(e => string.Equals(e, DefaultEffortName, StringComparison.OrdinalIgnoreCase))
            ?? group.Efforts[0];
        EffortComboBox.SelectedItem = picked;
    }

    void ModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingModels || ModelComboBox.SelectedItem is not ModelGroup group)
            return;

        string? currentEffort = EffortComboBox.IsEnabled ? EffortComboBox.SelectedItem as string : Settings.DefaultEffort.Value;
        UpdateEffortChoices(group, currentEffort);
    }

    void EffortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

    void InputTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        InputPlaceholderText.Visibility = string.IsNullOrEmpty(InputTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    void InputTextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            if (!_isBusy)
                _ = SendCurrentMessageAsync();
        }
    }

    void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    void SettingsButton_Click(object sender, RoutedEventArgs e) => _openSettings();

    void CloseKeepButton_Click(object sender, RoutedEventArgs e)
    {
        _suppressArchive = true;
        Log($"Closing window without archiving; id={_conversationId}", isRun: IsLogEnabled);
        Close();
    }

    void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    void SendButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            _ = CancelActiveTurnAsync();
            return;
        }
        _ = SendCurrentMessageAsync();
    }

    void CopyMessageButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string text && !string.IsNullOrEmpty(text))
        {
            System.Windows.Clipboard.SetText(text);
            StatusTextBlock.Text = Strings.ButtonCopied;
        }
    }

    async Task SendCurrentMessageAsync()
    {
        string text = InputTextBox.Text.Trim();
        if (string.IsNullOrEmpty(text))
            return;

        // Cancel any previous turn's lingering quota confirmation polling before starting a new message.
        _quotaPollCts?.Cancel();
        _quotaPollCts?.Dispose();
        _quotaPollCts = null;

        InputTextBox.Clear();
        EmptyStatePanel.Visibility = Visibility.Collapsed;

        string selectedModelName = (ModelComboBox.SelectedItem as ModelGroup)?.Name ?? Settings.DefaultModel.Value;
        string selectedEffort = EffortComboBox.IsEnabled ? (EffortComboBox.SelectedItem as string ?? Settings.DefaultEffort.Value) : string.Empty;
        string modelBadge = string.IsNullOrEmpty(selectedEffort) ? selectedModelName : $"{selectedModelName} ({selectedEffort})";
        string family = QuotaMetricsService.DetectFamily(selectedModelName);

        _messages.Add(new ChatMessageViewModel(true, text));
        var assistantMsg = new ChatMessageViewModel(false, string.Empty, modelBadge) { IsStreaming = true };
        _messages.Add(assistantMsg);
        ScrollToBottom();

        SetBusy(true);
        StatusTextBlock.Text = Strings.StatusWorking;
        _activeTurnCts = new CancellationTokenSource();
        var ct = _activeTurnCts.Token;
        var sw = Stopwatch.StartNew();
        double? quotaBaseline = null;

        var result = await RunSafelyAsync(async token =>
        {
            var catalog = _catalog ?? await _client.GetModelsAsync(cancellationToken: token);
            if (_catalog is null)
                BindCatalog(catalog);

            var modelEntry = AntigravityClient.ResolveModelEntry(catalog, selectedModelName, selectedEffort);
            assistantMsg.ModelBadge = modelEntry.Label;

            if (_conversationId is null)
            {
                _conversationId = await _client.StartConversationAsync(modelEntry, token);
                ConversationIdTextBlock.Text = _conversationId.Length > 8 ? _conversationId[..8] : _conversationId;
            }

            quotaBaseline = await _quotaMetrics.BeginTurnAsync(family, token);

            return await _client.SendMessageAndStreamAsync(
                _conversationId,
                text,
                modelEntry,
                Settings.ExtraAgentsInstructions.Value,
                snapshot => Dispatcher.BeginInvoke(() => ApplyStreamUpdate(assistantMsg, snapshot)),
                token);
        }, ct);

        sw.Stop();
        if (_isClosingOrDisposed)
        {
            _quotaMetrics.EndTurnWithoutPolling(family);
            return;
        }

        assistantMsg.IsStreaming = false;
        SetBusy(false);
        _activeTurnCts?.Dispose();
        _activeTurnCts = null;

        if (result.Status == OperationStatus.Canceled)
        {
            _quotaMetrics.EndTurnWithoutPolling(family);
            assistantMsg.Text = string.IsNullOrEmpty(assistantMsg.Text) ? Strings.StatusCanceled : assistantMsg.Text;
            StatusTextBlock.Text = Strings.StatusCanceled;
        }
        else if (!result.Succeeded)
        {
            _quotaMetrics.EndTurnWithoutPolling(family);
            assistantMsg.IsError = true;
            assistantMsg.Text = result.Error?.Message ?? Strings.StatusFailed;
            StatusTextBlock.Text = Strings.StatusFailed;
        }
        else if (result.Value is { } finalSnap)
        {
            ApplyStreamUpdate(assistantMsg, finalSnap);
            assistantMsg.UpdateContextAndTimestamp(
                finalSnap.InputTokens,
                finalSnap.CacheReadTokens,
                finalSnap.ContextLimit,
                finalSnap.CompletedAt ?? DateTimeOffset.Now);

            if (finalSnap.IsCanceled)
            {
                _quotaMetrics.EndTurnWithoutPolling(family);
                StatusTextBlock.Text = Strings.StatusCanceled;
            }
            else if (!string.IsNullOrEmpty(finalSnap.ErrorMessage))
            {
                _quotaMetrics.EndTurnWithoutPolling(family);
                assistantMsg.IsError = true;
                if (string.IsNullOrEmpty(assistantMsg.Text))
                    assistantMsg.Text = finalSnap.ErrorMessage;
                StatusTextBlock.Text = Strings.StatusFailed;
            }
            else
            {
                StatusTextBlock.Text = string.Format(Strings.StatusCompleted, sw.Elapsed.TotalSeconds);
                StartPostTurnQuotaPolling(family, quotaBaseline, assistantMsg);
            }
        }

        ScrollToBottom();
        InputTextBox.Focus();
    }

    void StartPostTurnQuotaPolling(string family, double? baseline, ChatMessageViewModel assistantMsg)
    {
        if (family != "Gemini")
            return;

        _quotaPollCts = new CancellationTokenSource();
        var pollToken = _quotaPollCts.Token;
        _ = _quotaMetrics.ObserveSettledDeltaAsync(
            family,
            baseline,
            delta => Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosingOrDisposed)
                    assistantMsg.UpdateQuotaDelta(delta);
            }),
            pollToken);
    }

    void ApplyStreamUpdate(ChatMessageViewModel assistantMsg, ChatTurnSnapshot snapshot)
    {
        if (_isClosingOrDisposed)
            return;

        if (!string.IsNullOrEmpty(snapshot.AssistantText))
        {
            assistantMsg.Text = snapshot.AssistantText;
            StatusTextBlock.Text = Strings.StatusGenerating;
        }

        if (snapshot.ToolUsages.Length > 0)
            assistantMsg.UpdateToolCalls(snapshot.ToolUsages);

        if (snapshot.InputTokens > 0 || snapshot.CacheReadTokens > 0)
            assistantMsg.UpdateContextAndTimestamp(
                snapshot.InputTokens,
                snapshot.CacheReadTokens,
                snapshot.ContextLimit,
                snapshot.CompletedAt ?? DateTimeOffset.Now);

        ScrollToBottom();
    }

    async Task CancelActiveTurnAsync()
    {
        if (_conversationId is { Length: > 0 } id)
            await RunSafelyAsync(token => _client.CancelTurnAsync(id, token));

        _activeTurnCts?.Cancel();
        StatusTextBlock.Text = Strings.StatusCanceled;
    }

    void SetBusy(bool busy)
    {
        _isBusy = busy;
        SendButton.Style = (Style)FindResource(busy ? "StopButtonStyle" : "PrimaryButtonStyle");
        SendButton.Content = busy ? Strings.ButtonStop : Strings.ButtonSend;
    }

    void ScrollToBottom()
    {
        MessagesScrollViewer.ScrollToEnd();
    }

    void ChatWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        PersistBoundsIfEnabled();
        _isClosingOrDisposed = true;
        _activeTurnCts?.Cancel();
        _quotaPollCts?.Cancel();
        Hide();

        if (!_suppressArchive && _conversationId is { Length: > 0 } convId)
            _scheduleArchive(convId, _isBusy);
    }

    void ChatWindow_Closed(object? sender, EventArgs e)
    {
        LocManager.LanguageChanged -= OnLanguageChanged;
        SettingsManager.SettingsSaved -= OnSettingsSaved;
        _activeTurnCts?.Dispose();
        _activeTurnCts = null;
        _quotaPollCts?.Dispose();
        _quotaPollCts = null;
        _onRemoved(this);
    }
}
