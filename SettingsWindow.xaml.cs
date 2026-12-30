using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FastAsk.Localization;
using FastAsk.Services;

namespace FastAsk;

/// <summary>Compact settings window for default model, effort, FastAsk-only Agents instructions, and language.</summary>
public partial class SettingsWindow : Window
{
    sealed record LanguageOption(string Code, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    readonly AntigravityClient _client;
    bool _isPopulating;

    internal SettingsWindow(AntigravityClient client)
    {
        InitializeComponent();
        _client = client;

        ApplyLocalization();
        LoadCurrentValues();

        LocManager.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => LocManager.LanguageChanged -= OnLanguageChanged;
        _ = RefreshModelsAsync();
    }

    void ApplyLocalization()
    {
        Title = Strings.SettingsTitle;
        TitleText.Text = Strings.SettingsTitle;
        DefaultModelLabel.Text = Strings.SettingDefaultModel;
        DefaultEffortLabel.Text = Strings.SettingDefaultEffort;
        LanguageLabel.Text = Strings.SettingLanguage;
        ExtraInstructionsLabel.Text = Strings.SettingExtraAgentsInstructions;
        ExtraInstructionsHintText.Text = Strings.SettingExtraAgentsHint;
        AlwaysOnTopCheckBox.Content = Strings.SettingAlwaysOnTop;
        HotkeyHintText.Text = string.Format(Strings.SettingHotkeyHint, DefaultHotkeyLabel);
        CancelButton.Content = Strings.ButtonCancel;
        SaveButton.Content = Strings.ButtonSave;
    }

    void OnLanguageChanged() => Dispatcher.BeginInvoke(() =>
    {
        ApplyLocalization();
        PopulateLanguageOptions(Settings.Language.Value);
    });

    void LoadCurrentValues()
    {
        ExtraInstructionsTextBox.Text = Settings.ExtraAgentsInstructions.Value;
        AlwaysOnTopCheckBox.IsChecked = Settings.AlwaysOnTop.Value;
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

    void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        string model = (DefaultModelComboBox.SelectedItem as ModelGroup)?.Name ?? DefaultModelName;
        string effort = DefaultEffortComboBox.IsEnabled ? (DefaultEffortComboBox.SelectedItem as string ?? DefaultEffortName) : string.Empty;
        string language = (LanguageComboBox.SelectedItem as LanguageOption)?.Code ?? LocManager.SystemLanguage;

        Settings.DefaultModel.Value = model;
        Settings.DefaultEffort.Value = effort;
        Settings.ExtraAgentsInstructions.Value = ExtraInstructionsTextBox.Text.Trim();
        Settings.AlwaysOnTop.Value = AlwaysOnTopCheckBox.IsChecked == true;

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
