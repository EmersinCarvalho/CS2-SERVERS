using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using CS2Servers.Core.Catalog;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class ContextMenuStyleTests
{
    private static void RunOnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    try { _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; }
                    catch (InvalidOperationException) { }
                }

                var dict = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/CS2Servers.Desktop;component/Themes/DesignSystem.xaml", UriKind.Absolute)
                };
                if (!Application.Current!.Resources.MergedDictionaries.Any(d => d.Source == dict.Source))
                    Application.Current.Resources.MergedDictionaries.Add(dict);

                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Xunit.Sdk.XunitException($"STA ContextMenuStyleTests failed: {failure}");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child))
                yield return d;
        }
    }

    [Fact]
    public void SharedContextMenuAndSeparatorStyles_OverrideAero2Defaults()
    {
        RunOnSta(() =>
        {
            var cmStyle = Application.Current!.TryFindResource(typeof(ContextMenu)) as Style;
            Assert.NotNull(cmStyle);

            var menu = new ContextMenu { Style = cmStyle };
            menu.Items.Add(new MenuItem { Header = "Gerir servidor" });
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "Arquivar instância" });
            menu.ApplyTemplate();

            Assert.True(menu.OverridesDefaultStyle);
            Assert.False(menu.HasDropShadow);
            Assert.NotNull(menu.Template);

            // Aero2 injects light vertical gutter Rectangles; our dark template must have zero light rectangles.
            var rects = Descendants(menu).OfType<Rectangle>().ToArray();
            Assert.Empty(rects);

            var sepStyle = Application.Current.TryFindResource(MenuItem.SeparatorStyleKey) as Style;
            Assert.NotNull(sepStyle);
            var sep = new Separator { Style = sepStyle };
            sep.ApplyTemplate();
            Assert.True(sep.OverridesDefaultStyle);
            var sepBrush = Assert.IsType<SolidColorBrush>(sep.Background);
            Assert.Equal(Color.FromRgb(0x1C, 0x27, 0x36), sepBrush.Color);

            var miStyle = Application.Current.TryFindResource(typeof(MenuItem)) as Style;
            Assert.NotNull(miStyle);
            var mi = new MenuItem { Style = miStyle, Header = "Teste" };
            mi.ApplyTemplate();
            Assert.True(mi.OverridesDefaultStyle);
        });
    }

    [Fact]
    public void ServerCardContextMenu_PreservesAllActions()
    {
        RunOnSta(() =>
        {
            using var panel = new PanelViewModel();
            panel.ShowProfile("p.json", [new CatalogInstance("srv-1", "Meu Servidor CS2", "Meu Servidor CS2", "de_mirage", "casual", 27115, 12, 64, false, [], false)]);
            var card = new ServerCardControl { DataContext = Assert.Single(panel.VisibleInstances) };
            card.ApplyTemplate();

            var menu = card.CardContextMenu;
            Assert.NotNull(menu);
            var headers = menu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString() ?? "").ToArray();
            Assert.Equal(
                ["Gerir servidor", "Copiar ligação local", "Editar instância", "Mapas e Workshop", "Arquivar instância"],
                headers);
            Assert.Single(menu.Items.OfType<Separator>());
        });
    }

    [Theory]
    [InlineData(96)]   // 100%
    [InlineData(120)]  // 125%
    [InlineData(144)]  // 150%
    public void ContextMenu_RendersWithoutVerticalWhiteStripe_AtMultiDpi(double dpi)
    {
        RunOnSta(() =>
        {
            var cmStyle = Application.Current!.TryFindResource(typeof(ContextMenu)) as Style;
            var sepStyle = Application.Current.TryFindResource(MenuItem.SeparatorStyleKey) as Style;
            var miStyle = Application.Current.TryFindResource(typeof(MenuItem)) as Style;
            Assert.NotNull(cmStyle);
            Assert.NotNull(sepStyle);
            Assert.NotNull(miStyle);

            var bgCard = (Brush)Application.Current.FindResource("BgCard");
            var borderDefault = (Brush)Application.Current.FindResource("BorderDefault");
            var textPrimary = (Brush)Application.Current.FindResource("TextPrimary");

            // Compose the exact menu surface rendered inside ContextMenu's ControlTemplate.
            var stack = new StackPanel();
            foreach (string label in new[] { "Gerir servidor", "Copiar ligação local" })
                stack.Children.Add(new MenuItem { Style = miStyle, Header = label, Foreground = textPrimary });
            stack.Children.Add(new Separator { Style = sepStyle });
            foreach (string label in new[] { "Editar instância", "Mapas e Workshop", "Arquivar instância" })
                stack.Children.Add(new MenuItem { Style = miStyle, Header = label, Foreground = textPrimary });

            var surface = new Border
            {
                Background = bgCard,
                BorderBrush = borderDefault,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(5),
                MinWidth = 196,
                SnapsToDevicePixels = true,
                UseLayoutRounding = true,
                Child = stack
            };

            surface.Measure(new Size(400, 400));
            var desired = surface.DesiredSize;
            Assert.True(desired.Width >= 196, $"Unexpected width: {desired.Width}");
            Assert.True(desired.Height >= 150, $"Unexpected height: {desired.Height}");
            surface.Arrange(new Rect(new Point(0, 0), desired));
            surface.UpdateLayout();

            double scale = dpi / 96.0;
            int pxW = (int)Math.Ceiling(desired.Width * scale);
            int pxH = (int)Math.Ceiling(desired.Height * scale);
            var rtb = new RenderTargetBitmap(pxW, pxH, dpi, dpi, PixelFormats.Pbgra32);
            rtb.Render(surface);

            int stride = pxW * 4;
            byte[] pixels = new byte[stride * pxH];
            rtb.CopyPixels(pixels, stride, 0);

            // Check the Aero2 icon-gutter band (x = 20..40 DIP): no vertical column may be predominantly bright white/light gray.
            int xStart = (int)Math.Round(20 * scale);
            int xEnd = Math.Min(pxW - 1, (int)Math.Round(40 * scale));
            int yStart = (int)Math.Round(8 * scale);
            int yEnd = Math.Max(yStart + 1, pxH - (int)Math.Round(8 * scale));
            int sampleHeight = yEnd - yStart;

            for (int x = xStart; x <= xEnd; x++)
            {
                int brightCount = 0;
                for (int y = yStart; y < yEnd; y++)
                {
                    int idx = y * stride + x * 4;
                    byte b = pixels[idx];
                    byte g = pixels[idx + 1];
                    byte r = pixels[idx + 2];
                    if (r >= 200 && g >= 200 && b >= 200)
                        brightCount++;
                }

                double brightRatio = (double)brightCount / sampleHeight;
                Assert.True(brightRatio < 0.35,
                    $"Detected light vertical stripe at x={x} ({dpi} DPI): brightRatio={brightRatio:P1}");
            }
        });
    }
}
