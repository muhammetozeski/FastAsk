using System.Drawing;
using System.Windows;
using FastAsk.Localization;
using Forms = System.Windows.Forms;

namespace FastAsk.Services;

/// <summary>Manages the Windows system tray icon and its localized context menu.</summary>
internal sealed class TrayIconService : IDisposable
{
    const bool IsLogEnabled = true;

    readonly Forms.NotifyIcon _notifyIcon;
    readonly Forms.ToolStripMenuItem _newChatItem;
    readonly Forms.ToolStripMenuItem _settingsItem;
    readonly Forms.ToolStripMenuItem _openFolderItem;
    readonly Forms.ToolStripMenuItem _exitItem;
    readonly Icon? _ownedIcon;

    /// <summary>Raised when the user asks for a new chat window from the tray.</summary>
    public event Action? NewChatRequested;

    /// <summary>Raised when the user opens Settings from the tray.</summary>
    public event Action? SettingsRequested;

    /// <summary>Raised when the user exits FastAsk from the tray.</summary>
    public event Action? ExitRequested;

    /// <summary>Creates and displays the tray icon using the embedded application icon.</summary>
    public TrayIconService()
    {
        _ownedIcon = LoadEmbeddedIcon();
        _newChatItem = new Forms.ToolStripMenuItem();
        _settingsItem = new Forms.ToolStripMenuItem();
        _openFolderItem = new Forms.ToolStripMenuItem();
        _exitItem = new Forms.ToolStripMenuItem();

        _newChatItem.Click += (_, _) => NewChatRequested?.Invoke();
        _settingsItem.Click += (_, _) => SettingsRequested?.Invoke();
        _openFolderItem.Click += (_, _) => OpenProgramFolder();
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_newChatItem);
        menu.Items.Add(_settingsItem);
        menu.Items.Add(_openFolderItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _ownedIcon ?? SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => NewChatRequested?.Invoke();

        ApplyLocalization();
        LocManager.LanguageChanged += OnLanguageChanged;
        SettingsManager.SettingsSaved += OnSettingsSaved;
        Log("Tray icon initialized.", isRun: IsLogEnabled);
    }

    /// <summary>Displays a brief tray balloon notification.</summary>
    /// <param name="title">Notification title.</param>
    /// <param name="message">Notification body text.</param>
    /// <param name="isWarning">Whether to use a warning icon.</param>
    public void ShowBalloon(string title, string message, bool isWarning = false)
    {
        _notifyIcon.ShowBalloonTip(
            4000,
            title,
            message,
            isWarning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    /// <summary>Applies the active language strings and hotkey label to tray tooltip and menu items.</summary>
    public void ApplyLocalization()
    {
        string hotkey = string.IsNullOrWhiteSpace(Settings.HotkeyLabel.Value) ? DefaultHotkeyLabel : Settings.HotkeyLabel.Value;
        _notifyIcon.Text = string.Format(Strings.TrayTooltip, hotkey);
        _newChatItem.Text = string.Format(Strings.TrayNewChat, hotkey);
        _settingsItem.Text = Strings.TraySettings;
        _openFolderItem.Text = Strings.TrayOpenFolder;
        _exitItem.Text = Strings.TrayExit;
    }

    void OnLanguageChanged() => System.Windows.Application.Current?.Dispatcher.BeginInvoke(ApplyLocalization);

    void OnSettingsSaved() => System.Windows.Application.Current?.Dispatcher.BeginInvoke(ApplyLocalization);

    static Icon? LoadEmbeddedIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/{IconResourcePath}"));
            if (streamInfo?.Stream is not null)
                return new Icon(streamInfo.Stream);
        }
        catch (Exception ex)
        {
            Log($"Could not load embedded icon; using fallback; err={ex.Message}", isRun: IsLogEnabled);
        }
        return null;
    }

    static void OpenProgramFolder() => RunSafely(() =>
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = AppPaths.Root,
            UseShellExecute = true
        });
    });

    /// <inheritdoc />
    public void Dispose()
    {
        LocManager.LanguageChanged -= OnLanguageChanged;
        SettingsManager.SettingsSaved -= OnSettingsSaved;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _ownedIcon?.Dispose();
    }
}
