using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using FastAsk.Models;
using Color = System.Windows.Media.Color;
using RichTextBox = System.Windows.Controls.RichTextBox;

namespace FastAsk.Helpers;

/// <summary>Populates a read-only RichTextBox with colored, selectable end-of-message metrics on one line.</summary>
internal static class MetricsRichTextHelper
{
    static readonly SolidColorBrush CostBrush = CreateFrozenBrush(0x4A, 0xDE, 0x80);
    static readonly SolidColorBrush WeeklyBrush = CreateFrozenBrush(0xFD, 0xE0, 0x47);
    static readonly SolidColorBrush ContextBrush = CreateFrozenBrush(0x38, 0xBD, 0xF8);
    static readonly SolidColorBrush TimestampBrush = CreateFrozenBrush(0x94, 0xA3, 0xB8);
    static readonly SolidColorBrush SeparatorBrush = CreateFrozenBrush(0x64, 0x74, 0x8B);

    public static readonly DependencyProperty MetricsSourceProperty = DependencyProperty.RegisterAttached(
        "MetricsSource",
        typeof(ChatMessageViewModel),
        typeof(MetricsRichTextHelper),
        new PropertyMetadata(null, OnMetricsChanged));

    public static readonly DependencyProperty MetricsVersionProperty = DependencyProperty.RegisterAttached(
        "MetricsVersion",
        typeof(string),
        typeof(MetricsRichTextHelper),
        new PropertyMetadata(string.Empty, OnMetricsChanged));

    public static ChatMessageViewModel? GetMetricsSource(DependencyObject obj) => (ChatMessageViewModel?)obj.GetValue(MetricsSourceProperty);
    public static void SetMetricsSource(DependencyObject obj, ChatMessageViewModel? value) => obj.SetValue(MetricsSourceProperty, value);

    public static string GetMetricsVersion(DependencyObject obj) => (string)obj.GetValue(MetricsVersionProperty);
    public static void SetMetricsVersion(DependencyObject obj, string value) => obj.SetValue(MetricsVersionProperty, value);

    static void OnMetricsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RichTextBox rtb)
            return;

        var paragraph = new Paragraph { Margin = new Thickness(0) };
        if (GetMetricsSource(rtb) is { } vm)
        {
            var parts = new List<(string Text, SolidColorBrush Brush)>(4);
            if (vm.HasCost) parts.Add((vm.CostText, CostBrush));
            if (vm.HasWeeklyPct) parts.Add((vm.WeeklyPctText, WeeklyBrush));
            if (vm.HasContext) parts.Add((vm.ContextText, ContextBrush));
            if (vm.HasTimestamp) parts.Add((vm.TimestampText, TimestampBrush));

            for (int i = 0; i < parts.Count; i++)
            {
                if (i > 0)
                    paragraph.Inlines.Add(new Run(" · ") { Foreground = SeparatorBrush });
                paragraph.Inlines.Add(new Run(parts[i].Text) { Foreground = parts[i].Brush });
            }
        }

        rtb.Document = new FlowDocument(paragraph) { PagePadding = new Thickness(0) };
    }

    static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
