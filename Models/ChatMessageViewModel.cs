using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using FastAsk.Localization;
using FastAsk.Services;

namespace FastAsk.Models;

/// <summary>Represents a single tool call displayed inside an assistant message card.</summary>
internal sealed class ToolCallViewModel : INotifyPropertyChanged
{
    string _statusText;
    string _inputText;
    string _resultText;
    bool _isError;
    bool _isRunning;
    bool _isExpanded;

    public ToolCallViewModel(ToolUsageItem item)
    {
        Id = item.Id;
        ToolName = item.ToolName;
        _inputText = item.InputText;
        _resultText = item.ResultText;
        _statusText = item.StatusText;
        _isError = item.IsError;
        _isRunning = item.IsRunning;
    }

    public string Id { get; }
    public string ToolName { get; }

    public string InputText { get => _inputText; set => SetField(ref _inputText, value); }
    public string ResultText { get => _resultText; set => SetField(ref _resultText, value); }
    public string StatusText { get => _statusText; set => SetField(ref _statusText, value); }
    public bool IsError { get => _isError; set => SetField(ref _isError, value); }
    public bool IsRunning { get => _isRunning; set => SetField(ref _isRunning, value); }
    public bool IsExpanded { get => _isExpanded; set => SetField(ref _isExpanded, value); }

    public string InputLabel => Strings.ToolInputLabel;
    public string ResultLabel => Strings.ToolResultLabel;
    public string StatusLabel => Strings.ToolStatusLabel;

    public string ToolHeaderText => $"{ToolName} — {StatusText}";

    public void UpdateFrom(ToolUsageItem item)
    {
        InputText = item.InputText;
        ResultText = item.ResultText;
        StatusText = item.StatusText;
        IsError = item.IsError;
        IsRunning = item.IsRunning;
        OnPropertyChanged(nameof(ToolHeaderText));
    }

    public void NotifyLocalizationChanged()
    {
        OnPropertyChanged(nameof(InputLabel));
        OnPropertyChanged(nameof(ResultLabel));
        OnPropertyChanged(nameof(StatusLabel));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        OnPropertyChanged(name);
    }
}

/// <summary>Represents a user or assistant message bubble in the chat view.</summary>
internal sealed class ChatMessageViewModel : INotifyPropertyChanged
{
    string _text;
    string _modelBadge;
    string _costText = string.Empty;
    string _weeklyPctText = string.Empty;
    string _contextText = string.Empty;
    string _timestampText = string.Empty;
    bool _isStreaming;
    bool _isError;
    bool _toolsExpanded;
    bool _showMetrics;

    public ChatMessageViewModel(bool isUser, string text, string modelBadge = "")
    {
        IsUser = isUser;
        _text = text;
        _modelBadge = modelBadge;
        _toolsExpanded = Settings.ExpandToolsByDefault.Value;
        _showMetrics = Settings.ShowMessageMetrics.Value;
    }

    public bool IsUser { get; }
    public string RoleLabel => IsUser ? Strings.RoleUser : (HasModelBadge ? ModelBadge : Strings.RoleAssistant);
    public string Text { get => _text; set => SetField(ref _text, value); }
    public string ModelBadge { get => _modelBadge; set { if (SetField(ref _modelBadge, value)) { OnPropertyChanged(nameof(HasModelBadge)); OnPropertyChanged(nameof(RoleLabel)); } } }
    public bool HasModelBadge => !string.IsNullOrWhiteSpace(_modelBadge);
    public bool IsStreaming { get => _isStreaming; set => SetField(ref _isStreaming, value); }
    public bool IsError { get => _isError; set => SetField(ref _isError, value); }
    public bool ToolsExpanded { get => _toolsExpanded; set => SetField(ref _toolsExpanded, value); }
    public ObservableCollection<ToolCallViewModel> ToolCalls { get; } = [];
    public bool HasTools => ToolCalls.Count > 0;
    public string ToolsSummary => string.Format(Strings.ToolsCalledCount, ToolCalls.Count);

    public string CostText { get => _costText; private set { if (SetField(ref _costText, value)) RaiseMetricsVisibility(); } }
    public string WeeklyPctText { get => _weeklyPctText; private set { if (SetField(ref _weeklyPctText, value)) RaiseMetricsVisibility(); } }
    public string ContextText { get => _contextText; private set { if (SetField(ref _contextText, value)) RaiseMetricsVisibility(); } }
    public string TimestampText { get => _timestampText; private set { if (SetField(ref _timestampText, value)) RaiseMetricsVisibility(); } }

    public bool HasCost => !string.IsNullOrEmpty(_costText);
    public bool HasWeeklyPct => !string.IsNullOrEmpty(_weeklyPctText);
    public bool HasContext => !string.IsNullOrEmpty(_contextText);
    public bool HasTimestamp => !string.IsNullOrEmpty(_timestampText);
    public bool HasAnyMetric => HasCost || HasWeeklyPct || HasContext || HasTimestamp;
    public bool ShowMetricsLine => !IsUser && _showMetrics && HasAnyMetric;
    public bool ShowDotAfterCost => HasCost && (HasWeeklyPct || HasContext || HasTimestamp);
    public bool ShowDotAfterWeekly => HasWeeklyPct && (HasContext || HasTimestamp);
    public bool ShowDotAfterContext => HasContext && HasTimestamp;
    public string MetricsVersion => $"{_costText}|{_weeklyPctText}|{_contextText}|{_timestampText}";

    public void UpdateToolCalls(ToolUsageItem[] items)
    {
        var existingById = ToolCalls.ToDictionary(t => t.Id, StringComparer.Ordinal);
        bool changed = false;

        foreach (var item in items)
        {
            if (existingById.TryGetValue(item.Id, out var existing))
            {
                existing.UpdateFrom(item);
            }
            else
            {
                ToolCalls.Add(new ToolCallViewModel(item));
                changed = true;
            }
        }

        if (changed)
        {
            OnPropertyChanged(nameof(HasTools));
            OnPropertyChanged(nameof(ToolsSummary));
        }
    }

    public void UpdateContextAndTimestamp(long inputTokens, long cacheReadTokens, int contextLimit, DateTimeOffset timestamp)
    {
        string ctx = QuotaMetricsService.FormatContext(inputTokens, cacheReadTokens, contextLimit);
        if (!string.IsNullOrEmpty(ctx))
            ContextText = ctx;
        TimestampText = QuotaMetricsService.FormatTimestamp(timestamp);
    }

    public void UpdateQuotaDelta(TurnQuotaDelta delta)
    {
        if (delta.CostTL > 0)
            CostText = QuotaMetricsService.FormatTL(delta.CostTL, delta.IsApprox);
        if (delta.WeekDropPct > 0)
            WeeklyPctText = QuotaMetricsService.FormatWeeklyPct(delta.WeekDropPct, delta.IsApprox);
    }

    public void RefreshSettingsVisibility()
    {
        _showMetrics = Settings.ShowMessageMetrics.Value;
        RaiseMetricsVisibility();
    }

    public void NotifyLocalizationChanged()
    {
        OnPropertyChanged(nameof(RoleLabel));
        OnPropertyChanged(nameof(ToolsSummary));
        foreach (var tool in ToolCalls)
            tool.NotifyLocalizationChanged();
    }

    void RaiseMetricsVisibility()
    {
        OnPropertyChanged(nameof(HasCost));
        OnPropertyChanged(nameof(HasWeeklyPct));
        OnPropertyChanged(nameof(HasContext));
        OnPropertyChanged(nameof(HasTimestamp));
        OnPropertyChanged(nameof(HasAnyMetric));
        OnPropertyChanged(nameof(ShowMetricsLine));
        OnPropertyChanged(nameof(ShowDotAfterCost));
        OnPropertyChanged(nameof(ShowDotAfterWeekly));
        OnPropertyChanged(nameof(ShowDotAfterContext));
        OnPropertyChanged(nameof(MetricsVersion));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
