using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CS2Servers.Desktop.Controls;

public partial class KpiMetricCard : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(KpiMetricCard), new PropertyMetadata(""));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(string), typeof(KpiMetricCard), new PropertyMetadata("0"));

    public static readonly DependencyProperty SubtitleProperty = DependencyProperty.Register(
        nameof(Subtitle), typeof(string), typeof(KpiMetricCard), new PropertyMetadata(""));

    public static readonly DependencyProperty IconGlyphProperty = DependencyProperty.Register(
        nameof(IconGlyph), typeof(string), typeof(KpiMetricCard), new PropertyMetadata("\uE977"));

    public static readonly DependencyProperty PresentationIconProperty = DependencyProperty.Register(
        nameof(PresentationIcon), typeof(Geometry), typeof(KpiMetricCard));

    public Geometry? PresentationIcon
    {
        get => (Geometry?)GetValue(PresentationIconProperty);
        set => SetValue(PresentationIconProperty, value);
    }

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(KpiMetricCard), new PropertyMetadata(Brushes.White));

    public static readonly DependencyProperty ValueAutomationIdProperty = DependencyProperty.Register(
        nameof(ValueAutomationId), typeof(string), typeof(KpiMetricCard), new PropertyMetadata(""));

    public KpiMetricCard()
    {
        InitializeComponent();
        if (TryFindResource("TextPrimary") is Brush defaultBrush)
            AccentBrush = defaultBrush;
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Value
    {
        get => (string)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public string IconGlyph
    {
        get => (string)GetValue(IconGlyphProperty);
        set => SetValue(IconGlyphProperty, value);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public string ValueAutomationId
    {
        get => (string)GetValue(ValueAutomationIdProperty);
        set => SetValue(ValueAutomationIdProperty, value);
    }
}
