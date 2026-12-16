using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CS2Servers.Desktop.Controls;

public partial class ResourceSparklineControl : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(ResourceSparklineControl), new PropertyMetadata(""));

    public static readonly DependencyProperty CurrentValueTextProperty = DependencyProperty.Register(
        nameof(CurrentValueText), typeof(string), typeof(ResourceSparklineControl), new PropertyMetadata("Desconhecido"));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(ResourceSparklineControl), new PropertyMetadata(Brushes.MediumTurquoise));

    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IReadOnlyList<double>), typeof(ResourceSparklineControl),
        new PropertyMetadata(null, OnSamplesChanged));

    public static readonly DependencyProperty MaxScaleHintProperty = DependencyProperty.Register(
        nameof(MaxScaleHint), typeof(double?), typeof(ResourceSparklineControl),
        new PropertyMetadata(null, OnSamplesChanged));

    public ResourceSparklineControl()
    {
        InitializeComponent();
        if (TryFindResource("AccentPrimary") is Brush accent)
            AccentBrush = accent;
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string CurrentValueText
    {
        get => (string)GetValue(CurrentValueTextProperty);
        set => SetValue(CurrentValueTextProperty, value);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public IReadOnlyList<double>? Samples
    {
        get => (IReadOnlyList<double>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public double? MaxScaleHint
    {
        get => (double?)GetValue(MaxScaleHintProperty);
        set => SetValue(MaxScaleHintProperty, value);
    }

    private static void OnSamplesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ResourceSparklineControl control)
            control.RenderPlot();
    }

    private void OnPlotSizeChanged(object sender, SizeChangedEventArgs e) => RenderPlot();

    private void RenderPlot()
    {
        var list = Samples;
        if (list is null || list.Count == 0)
        {
            TraceLine.Points.Clear();
            FillPolygon.Points.Clear();
            EmptyStateText.Visibility = Visibility.Visible;
            return;
        }

        EmptyStateText.Visibility = Visibility.Collapsed;

        double width = PlotCanvas.ActualWidth > 4 ? PlotCanvas.ActualWidth : 240;
        double height = PlotCanvas.ActualHeight > 4 ? PlotCanvas.ActualHeight : 64;
        double padTop = 4;
        double padBottom = 3;
        double usableH = Math.Max(8, height - padTop - padBottom);

        double maxVal = MaxScaleHint is double hint && hint > 0
            ? Math.Max(hint, list.Max())
            : Math.Max(1.0, list.Max() * 1.15);

        var linePoints = new PointCollection(list.Count);
        var areaPoints = new PointCollection(list.Count + 2);

        if (list.Count == 1)
        {
            double y = padTop + usableH * (1.0 - Math.Clamp(list[0] / maxVal, 0.0, 1.0));
            linePoints.Add(new Point(0, y));
            linePoints.Add(new Point(width, y));
            areaPoints.Add(new Point(0, height));
            areaPoints.Add(new Point(0, y));
            areaPoints.Add(new Point(width, y));
            areaPoints.Add(new Point(width, height));
        }
        else
        {
            double stepX = width / (list.Count - 1);
            areaPoints.Add(new Point(0, height));
            for (int i = 0; i < list.Count; i++)
            {
                double x = i * stepX;
                double norm = Math.Clamp(list[i] / maxVal, 0.0, 1.0);
                double y = padTop + usableH * (1.0 - norm);
                var pt = new Point(x, y);
                linePoints.Add(pt);
                areaPoints.Add(pt);
            }
            areaPoints.Add(new Point(width, height));
        }

        TraceLine.Points = linePoints;
        FillPolygon.Points = areaPoints;
    }
}
