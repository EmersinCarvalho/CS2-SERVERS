using System.Windows;
using System.Windows.Input;

namespace CS2Servers.Desktop.Services;

/// <summary>
/// Padroniza limites de dimensões responsivas (multi-resolução / DPI) e fecho seguro por Escape em modais.
/// </summary>
public static class ModalWindowHelper
{
    public const double WorkAreaMargin = 32;

    public static void ApplyStandardModalBehavior(Window window, Rect? workAreaOverride = null)
    {
        ClampToWorkArea(window, workAreaOverride);
        AttachEscapeClose(window);
    }

    public static void ClampToWorkArea(Window window, Rect? workAreaOverride = null)
    {
        var workArea = workAreaOverride ?? SystemParameters.WorkArea;
        double maxW = Math.Max(360, workArea.Width - WorkAreaMargin);
        double maxH = Math.Max(280, workArea.Height - WorkAreaMargin);

        window.MaxWidth = double.IsInfinity(window.MaxWidth) || double.IsNaN(window.MaxWidth)
            ? maxW
            : Math.Min(window.MaxWidth, maxW);
        window.MaxHeight = double.IsInfinity(window.MaxHeight) || double.IsNaN(window.MaxHeight)
            ? maxH
            : Math.Min(window.MaxHeight, maxH);

        if (!double.IsNaN(window.Width) && window.Width > window.MaxWidth)
            window.Width = window.MaxWidth;
        if (!double.IsNaN(window.Height) && window.Height > window.MaxHeight)
            window.Height = window.MaxHeight;

        if (!double.IsNaN(window.MinWidth) && window.MinWidth > window.MaxWidth)
            window.MinWidth = window.MaxWidth;
        if (!double.IsNaN(window.MinHeight) && window.MinHeight > window.MaxHeight)
            window.MinHeight = window.MaxHeight;
    }

    public static void AttachEscapeClose(Window window)
    {
        window.PreviewKeyDown -= OnWindowPreviewKeyDown;
        window.PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    private static void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || sender is not Window window)
            return;

        e.Handled = true;
        window.Close();
    }
}
