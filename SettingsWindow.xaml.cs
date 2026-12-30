using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FastAsk.Localization;
using FastAsk.Services;

namespace FastAsk;

/// <summary>Compact settings window for default model, effort, hotkey, startup, metrics, archive delay, and FastAsk-only Agents instructions.</summary>
public partial class SettingsWindow : Window
{
    sealed record LanguageOption(string Code, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    readonly AntigravityClient _client;
    readonly Func<bool> _reapplyHotkey;
    bool _isPopulating;
    bool _isCapturingHotkey;
    string _pendingHotkeyModifiers = DefaultHotkeyModifiers;
    int _pendingHotkeyVirtualKey = DefaultHotkeyVirtualKeyOem102;
    string _pendingHotkeyLabel = DefaultHotkeyLabel;

    internal SettingsWindow(AntigravityClient client, Func<bool> reapplyHotkey)
    {
        InitializeComponent();
        _client = client;
        _reapplyHotkey = reapplyHotkey;
        Topmost = Settings.AlwaysOnTop.Value;

        ApplyLocalization();
        LoadCurrentValues();

        LocManager.LanguageChanged += OnLanguageChanged;
        SettingsManager.SettingsSaved += OnSettingsSaved;
        SourceInitialized += (_, _) => GlobalHotkeyService.ApplyRoundedCorners(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        Closed += (_, _) =>
        {
            LocManager.LanguageChanged -= OnLanguageChanged;
            SettingsManager.SettingsSaved -= OnSettingsSaved;
        };
        _ = RefreshModelsAsync();
    }

    void ApplyLocalization()
    {
        Title = Strings.SettingsTitle;
        TitleText.Text = Strings.SettingsTitle;
        DefaultModelLabel.Text = Strings.SettingDefaultModel;
        DefaultEffortLabel.Text = Strings.SettingDefaultEffort;
        LanguageLabel.Text = Strings.SettingLanguage;
        HotkeyLabelText.Text = Strings.SettingHotkeyLabel;
        HotkeyResetButton.Content = Strings.SettingHotkeyReset;
        ArchiveDelayLabel.Text = Strings.SettingArchiveDelaySeconds;
        ExtraInstructionsLabel.Text = Strings.SettingExtraAgentsInstructions;
        ExtraInstructionsHintText.Text = Strings.SettingExtraAgentsHint;
        StartWithWindowsCheckBox.Content = Strings.SettingStartWithWindows;
        ShowMessageMetricsCheckBox.Content = Strings.SettingShowMessageMetrics;
        ExpandToolsByDefaultCheckBox.Content = Strings.SettingExpandToolsByDefault;
        RememberWindowBoundsCheckBox.Content = Strings.SettingRememberWindowBounds;
        AlwaysOnTopCheckBox.Content = Strings.SettingAlwaysOnTop;
        CancelButton.Content = Strings.ButtonCancel;
        SaveButton.Content = Strings.ButtonSave;
    }

    void OnLanguageChanged() => Dispatcher.BeginInvoke(() =>
    {
        ApplyLocalization();
        PopulateLanguageOptions(Settings.Language.Value);
    });

    void OnSettingsSaved() => Dispatcher.BeginInvoke(() =>
    {
        Topmost = Settings.AlwaysOnTop.Value;
    });

    void LoadCurrentValues()
    {
        ExtraInstructionsTextBox.Text = Settings.ExtraAgentsInstructions.Value;
        StartWithWindowsCheckBox.IsChecked = Settings.StartWithWindows.Value;
        ShowMessageMetricsCheckBox.IsChecked = Settings.ShowMessageMetrics.Value;
        ExpandToolsByDefaultCheckBox.IsChecked = Settings.ExpandToolsByDefault.Value;
        RememberWindowBoundsCheckBox.IsChecked = Settings.RememberWindowBounds.Value;
        AlwaysOnTopCheckBox.IsChecked = Settings.AlwaysOnTop.Value;
        ArchiveDelayTextBox.Text = Math.Max(0, Settings.ArchiveDelaySeconds.Value).ToString();

        _pendingHotkeyModifiers = string.IsNullOrWhiteSpace(Settings.HotkeyModifiers.Value)
            ? DefaultHotkeyModifiers
            : Settings.HotkeyModifiers.Value;
        _pendingHotkeyVirtualKey = Settings.HotkeyVirtualKey.Value > 0
            ? Settings.HotkeyVirtualKey.Value
            : DefaultHotkeyVirtualKeyOem102;
        _pendingHotkeyLabel = string.IsNullOrWhiteSpace(Settings.HotkeyLabel.Value)
            ? DefaultHotkeyLabel
            : Settings.HotkeyLabel.Value;
        HotkeyCaptureTextBox.Text = _pendingHotkeyLabel;

        PopulateLanguageOptions(Settings.Language.Value);

        if (_client.CachedModels is { } cached)
        {
            BindCatalog(cached, Settings.DefaultModel.Value, Settings.DefaultEffort.Value);
        }
        else
        {
            _isPopulating = true;
            try
            {
                var fallback = new ModelGroup(Settings.DefaultModel.Value, ["Low", "Medium", "High", "XHigh"]);
                DefaultModelComboBox.ItemsSource = new[] { fallback };
                DefaultModelComboBox.SelectedIndex = 0;
                UpdateEffortOptions(fallback, Settings.DefaultEffort.Value);
            }
            finally
            {
                _isPopulating = false;
            }
        }
    }

    void PopulateLanguageOptions(string selectedCode)
    {
        var options = new List<LanguageOption>
        {
            new(LocManager.SystemLanguage, Strings.LanguageSystem)
        };
        foreach (var (code, name) in LocManager.Available)
            options.Add(new LanguageOption(code, name));

        LanguageComboBox.ItemsSource = options;
        LanguageComboBox.SelectedItem = options.FirstOrDefault(o => string.Equals(o.Code, selectedCode, StringComparison.OrdinalIgnoreCase))
            ?? options[0];
    }

    async Task RefreshModelsAsync()
    {
        var result = await RunSafelyAsync(token => _client.GetModelsAsync(forceRefresh: true, cancellationToken: token));
        if (result.Succeeded && result.Value is not null)
        {
            string currentModel = (DefaultModelComboBox.SelectedItem as ModelGroup)?.Name ?? Settings.DefaultModel.Value;
            string currentEffort = DefaultEffortComboBox.IsEnabled ? (DefaultEffortComboBox.SelectedItem as string ?? Settings.DefaultEffort.Value) : Settings.DefaultEffort.Value;
            BindCatalog(result.Value, currentModel, currentEffort);
        }
        else
        {
            FeedbackText.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
            FeedbackText.Text = Strings.StatusModelLoadFailed;
        }
    }

    void BindCatalog(ModelCatalogSnapshot catalog, string desiredModel, string desiredEffort)
    {
        _isPopulating = true;
        try
        {
            DefaultModelComboBox.ItemsSource = catalog.Groups;
            var match = catalog.Groups.FirstOrDefault(g => string.Equals(g.Name, desiredModel, StringComparison.OrdinalIgnoreCase))
                ?? catalog.Groups.FirstOrDefault(g => string.Equals(g.Name, DefaultModelName, StringComparison.OrdinalIgnoreCase))
                ?? catalog.Groups[0];
            DefaultModelComboBox.SelectedItem = match;
            UpdateEffortOptions(match, desiredEffort);
        }
        finally
        {
            _isPopulating = false;
        }
    }

    void UpdateEffortOptions(ModelGroup group, string? preferredEffort)
    {
        if (group.Efforts.Length == 0)
        {
            DefaultEffortComboBox.ItemsSource = new[] { Strings.NoEffortOption };
            DefaultEffortComboBox.SelectedIndex = 0;
            DefaultEffortComboBox.IsEnabled = false;
            return;
        }

        DefaultEffortComboBox.IsEnabled = true;
        DefaultEffortComboBox.ItemsSource = group.Efforts;
        DefaultEffortComboBox.SelectedItem = group.Efforts.FirstOrDefault(e => string.Equals(e, preferredEffort, StringComparison.OrdinalIgnoreCase))
            ?? group.Efforts.FirstOrDefault(e => string.Equals(e, DefaultEffortName, StringComparison.OrdinalIgnoreCase))
            ?? group.Efforts[0];
    }

    void DefaultModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isPopulating || DefaultModelComboBox.SelectedItem is not ModelGroup group)
            return;

        string? effort = DefaultEffortComboBox.IsEnabled ? DefaultEffortComboBox.SelectedItem as string : Settings.DefaultEffort.Value;
        UpdateEffortOptions(group, effort);
    }

    void HotkeyCaptureTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _isCapturingHotkey = true;
        HotkeyCaptureTextBox.Text = Strings.SettingHotkeyCapturePrompt;
    }

    void HotkeyCaptureTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _isCapturingHotkey = false;
        HotkeyCaptureTextBox.Text = _pendingHotkeyLabel;
    }

    void HotkeyCaptureTextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        ModifierKeys mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None)
            return;

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0)
            return;

        _pendingHotkeyModifiers = GlobalHotkeyService.SerializeModifiers(mods);
        _pendingHotkeyVirtualKey = vk;
        _pendingHotkeyLabel = GlobalHotkeyService.FormatHotkeyLabel(GlobalHotkeyService.ParseModifiers(_pendingHotkeyModifiers), vk);
        HotkeyCaptureTextBox.Text = _pendingHotkeyLabel;
        Keyboard.ClearFocus();
    }

    void HotkeyResetButton_Click(object sender, RoutedEventArgs e)
    {
        _pendingHotkeyModifiers = DefaultHotkeyModifiers;
        _pendingHotkeyVirtualKey = DefaultHotkeyVirtualKeyOem102;
        _pendingHotkeyLabel = DefaultHotkeyLabel;
        HotkeyCaptureTextBox.Text = _pendingHotkeyLabel;
    }

    void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isCapturingHotkey)
        {
            e.Handled = true;
            Close();
        }
    }

    void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(ArchiveDelayTextBox.Text.Trim(), out int archiveDelay) || archiveDelay < 0)
        {
            FeedbackText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            FeedbackText.Text = Strings.SettingInvalidArchiveDelay;
            return;
        }

        string model = (DefaultModelComboBox.SelectedItem as ModelGroup)?.Name ?? DefaultModelName;
        string effort = DefaultEffortComboBox.IsEnabled ? (DefaultEffortComboBox.SelectedItem as string ?? DefaultEffortName) : string.Empty;
        string language = (LanguageComboBox.SelectedItem as LanguageOption)?.Code ?? LocManager.SystemLanguage;
        bool startWithWindows = StartWithWindowsCheckBox.IsChecked == true;
        bool hotkeyChanged = !string.Equals(Settings.HotkeyModifiers.Value, _pendingHotkeyModifiers, StringComparison.OrdinalIgnoreCase)
            || Settings.HotkeyVirtualKey.Value != _pendingHotkeyVirtualKey;

        string prevMods = Settings.HotkeyModifiers.Value;
        int prevVk = Settings.HotkeyVirtualKey.Value;
        string prevLabel = Settings.HotkeyLabel.Value;

        Settings.DefaultModel.Value = model;
        Settings.DefaultEffort.Value = effort;
        Settings.ExtraAgentsInstructions.Value = ExtraInstructionsTextBox.Text.Trim();
        Settings.StartWithWindows.Value = startWithWindows;
        Settings.ShowMessageMetrics.Value = ShowMessageMetricsCheckBox.IsChecked == true;
        Settings.ExpandToolsByDefault.Value = ExpandToolsByDefaultCheckBox.IsChecked == true;
        Settings.RememberWindowBounds.Value = RememberWindowBoundsCheckBox.IsChecked == true;
        Settings.ArchiveDelaySeconds.Value = archiveDelay;
        Settings.AlwaysOnTop.Value = AlwaysOnTopCheckBox.IsChecked == true;
        Settings.HotkeyModifiers.Value = _pendingHotkeyModifiers;
        Settings.HotkeyVirtualKey.Value = _pendingHotkeyVirtualKey;
        Settings.HotkeyLabel.Value = _pendingHotkeyLabel;

        var startupResult = RunSafely(() => StartupRegistrationService.Apply(startWithWindows));
        if (!startupResult.Succeeded)
        {
            FeedbackText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            FeedbackText.Text = Strings.SettingsSaveFailed;
            return;
        }

        if (hotkeyChanged && !_reapplyHotkey())
        {
            Settings.HotkeyModifiers.Value = prevMods;
            Settings.HotkeyVirtualKey.Value = prevVk;
            Settings.HotkeyLabel.Value = prevLabel;
            _reapplyHotkey();
            FeedbackText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            FeedbackText.Text = string.Format(Strings.StatusHotkeyFailed, _pendingHotkeyLabel);
            return;
        }

        var saveResult = ApplicationServices.SaveSettings();
        if (!saveResult.Succeeded)
        {
            FeedbackText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            FeedbackText.Text = Strings.SettingsSaveFailed;
            return;
        }

        if (!string.Equals(language, Settings.Language.Value, StringComparison.OrdinalIgnoreCase))
        {
            var langResult = ApplicationServices.ChangeLanguage(language, persist: true);
            if (!langResult.Succeeded)
            {
                FeedbackText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
                FeedbackText.Text = Strings.SettingsSaveFailed;
                return;
            }
        }

        Close();
    }
}
