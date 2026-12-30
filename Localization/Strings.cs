namespace FastAsk.Localization;

/// <summary>
/// User-facing UI strings, Turkish by default. <see cref="LocManager"/> reflection-writes these
/// fields to <c>lang.tr.xml</c> when it is missing, and loads matching XML entries when a language
/// is selected. Keep each public string field mutable so the existing loader can update it.
/// Add the same key and matching format placeholders to lang.en.xml for every new field.
/// </summary>
internal static class Strings
{
    // Application.
    public static string AppTitle = "FastAsk";
    public static string AppDescription = "Antigravity için hızlı, gizli mod benzeri sohbet penceresi.";
    public static string IncognitoBadge = "Kapatınca arşivlenir";

    // Language.
    public static string SettingLanguage = "Dil";
    public static string LanguageSystem = "Windows'u izle";

    // Settings.
    public static string SettingsTitle = "FastAsk Ayarları";
    public static string SettingDefaultModel = "Varsayılan Model";
    public static string SettingDefaultEffort = "Varsayılan Efor";
    public static string SettingExtraAgentsInstructions = "Ek Agents Talimatları (sadece FastAsk sohbetlerine eklenir)";
    public static string SettingExtraAgentsHint = "Bu metin yalnızca FastAsk'ten açılan sohbetlerin sistem talimatına özel bir bölüm olarak eklenir. Genel AGENTS.md dosyanızı değiştirmez.";
    public static string SettingAlwaysOnTop = "Pencere her zaman üstte kalsın";
    public static string SettingStartWithWindows = "Windows başlangıcında sistem tepsisinde başlat";
    public static string SettingShowMessageMetrics = "Mesaj sonunda TL, haftalık kota, kontext ve tarih göster";
    public static string SettingExpandToolsByDefault = "Araç çağrılarını varsayılan olarak açık getir";
    public static string SettingRememberWindowBounds = "Pencere boyutunu ve konumunu hatırla";
    public static string SettingArchiveDelaySeconds = "Kapatınca arşivleme gecikmesi (saniye, 0 = hemen)";
    public static string SettingHotkeyLabel = "Genel kısayol";
    public static string SettingHotkeyCapturePrompt = "Yeni kısayol tuşlarına basın...";
    public static string SettingHotkeyReset = "Sıfırla";
    public static string SettingHotkeyHint = "Kısayol: {0} (her basışta boş bir sohbet penceresi hemen açılır)";
    public static string SettingInvalidArchiveDelay = "Arşivleme gecikmesi 0 veya daha büyük tam sayı olmalıdır.";
    public static string ButtonCloseWithoutArchive = "Arşivlemeden kapat";
    public static string SettingsSaved = "Ayarlar kaydedildi.";
    public static string SettingsSaveFailed = "Ayarlar kaydedilemedi.";
    public static string NoEffortOption = "Varsayılan";

    // Commands.
    public static string ButtonSave = "Kaydet";
    public static string ButtonCancel = "Vazgeç";
    public static string ButtonRetry = "Yeniden dene";
    public static string ButtonClose = "Kapat";
    public static string ButtonOpenFolder = "Klasörü aç";
    public static string ButtonSend = "Gönder";
    public static string ButtonStop = "Durdur";
    public static string ButtonCopy = "Kopyala";
    public static string ButtonCopied = "Kopyalandı";
    public static string ButtonSettings = "Ayarlar";

    // Tray menu.
    public static string TrayNewChat = "Yeni Sohbet ({0})";
    public static string TraySettings = "Ayarlar";
    public static string TrayOpenFolder = "Program Klasörünü Aç";
    public static string TrayExit = "Çıkış";
    public static string TrayTooltip = "FastAsk ({0})";

    // Chat UI.
    public static string EmptyStateTitle = "Hızlı soru sor";
    public static string EmptyStateSubtitle = "İlk mesajda yeni sohbet başlar. Pencereyi kapattığında sohbet arşivlenir.\nYeni pencere: {0} • Gönder: Enter • Yeni satır: Shift+Enter • Kapat: Esc";
    public static string InputPlaceholder = "Sorunu yaz... (Enter gönderir, Shift+Enter yeni satır)";
    public static string RoleUser = "Sen";
    public static string RoleAssistant = "Antigravity";
    public static string ToolsCalledCount = "{0} araç çağırıldı";
    public static string ToolInputLabel = "Girdi";
    public static string ToolResultLabel = "Sonuç";
    public static string ToolStatusLabel = "Durum";
    public static string ToolNoInput = "Girdi kaydı yok.";
    public static string ToolNoResult = "Çalıştırma sonucu bu kayıtta yer almıyor.";

    // Operation status.
    public static string StatusReady = "Hazır";
    public static string StatusConnecting = "Antigravity bağlantısı kuruluyor...";
    public static string StatusConnected = "Bağlandı";
    public static string StatusOffline = "Açık Antigravity oturumu bulunamadı.";
    public static string StatusWorking = "Cevap bekleniyor...";
    public static string StatusGenerating = "Cevap üretiliyor...";
    public static string StatusCompleted = "Tamamlandı ({0:F1} sn)";
    public static string StatusCanceled = "İşlem iptal edildi.";
    public static string StatusFailed = "İşlem tamamlanamadı.";
    public static string StatusArchiving = "Sohbet arşivleniyor...";
    public static string StatusArchived = "Sohbet arşivlendi.";
    public static string StatusHotkeyFailed = "{0} kısayolu kaydedilemedi; başka bir program kullanıyor olabilir.";
    public static string StatusModelLoadFailed = "Model listesi alınamadı; kayıtlı varsayılan kullanılıyor.";
}
