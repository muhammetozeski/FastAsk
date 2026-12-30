namespace FastAsk;

/// <summary>Contains application identity, API defaults, and file-format values shared by all features.</summary>
internal static class AppConstants
{
    internal const bool IsLogEnabled = true;

    public const bool PublishMode = false;
    public const string AppTitle = "FastAsk";
    public const string CommentPrefix = "#";
    public const string KeyValueSeparator = "=";

    public const string DefaultModelName = "Gemini Helium";
    public const string DefaultEffortName = "Low";
    public const string CustomPromptSectionTitle = "fastask_custom_instructions";
    public const string LanguageServerServicePath = "/exa.language_server_pb.LanguageServerService";
    public const string ConversationServicePath = "/product.v1.ConversationService";
    public const int DefaultHotkeyVirtualKeyOem102 = 0xE2;
    public const string DefaultHotkeyModifiers = "Ctrl";
    public const string DefaultHotkeyLabel = "Ctrl + <";
    public const string StartupRegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    public const string StartupRegistryValueName = "FastAsk";
    public const string SpendHudMonthlyPricePath = @"C:\E\kp\AntigravityMods\Mods\SpendHud\MonthlyPrice.txt";
    public const double DefaultMonthlyPriceTL = 2000.0;
    public const int DefaultContextLimit = 512_000;
    public const string SingleInstanceMutexName = "Local\\FastAsk_SingleInstance_Mutex";
    public const string SingleInstanceWakeEventName = "Local\\FastAsk_OpenWindow_Event";

    public static readonly string ThisExePath = Environment.ProcessPath!;
    public static readonly string ThisExeFolder = Path.GetDirectoryName(ThisExePath)!;
    public static readonly string ConfigFileName = Path.Combine(AppPaths.UserData, "settings.txt");
    public static readonly string IconResourcePath = "Assets/icon.ico";
}
