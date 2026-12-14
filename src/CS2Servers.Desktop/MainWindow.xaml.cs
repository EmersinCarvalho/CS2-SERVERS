using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CS2Servers.Desktop.ViewModels;
using Microsoft.Win32;

namespace CS2Servers.Desktop;

public partial class MainWindow : Window
{
    private readonly PanelViewModel panel = new();

    public MainWindow()
    {
        InitializeComponent();
        InitializeLifecycle();
        DataContext = panel;
        SizeChanged += (_, _) => ArrangePanel();
        ContentRendered += FirstRender;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            panel.Dispose();
            DisposeLifecycle();
        };
    }

    private async void FirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= FirstRender;
        await RunProfile(async () => { snapshot = await store.ReadAsync(); ShowProfile(); });
    }

    private async void UseDemo(object sender, RoutedEventArgs e)
    {
        ContentRendered -= FirstRender;
        editingProfile = false;
        AccessLabel.Text = "Só de leitura";
        InstanceTabs.SelectedIndex = 0;
        await panel.UseDemoAsync();
    }

    private async void OpenCatalog(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Abrir catálogo",
            Filter = "Catálogo JSON (*.json)|*.json|Todos os ficheiros (*.*)|*.*",
            AddToRecent = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            ContentRendered -= FirstRender;
            editingProfile = false;
            AccessLabel.Text = "Só de leitura · importar para editar";
            InstanceTabs.SelectedIndex = 0;
            await panel.OpenAsync(dialog.FileName);
        }
    }

    private void ShowDiagnostics(object sender, RoutedEventArgs e)
    {
        new DiagnosticsWindow { Owner = this, DataContext = panel }.ShowDialog();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (busy) { e.Handled = true; return; }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            Search.Focus();
            Search.SelectAll();
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
            OpenCatalog(sender, e);
        else if (e.Key == Key.Escape && Search.IsKeyboardFocused)
            Search.Clear();
        else if (e.Key == Key.Down && Search.IsKeyboardFocused && panel.Selected is not null)
        {
            Instances.ScrollIntoView(panel.Selected);
            Instances.UpdateLayout();
            (Instances.ItemContainerGenerator.ContainerFromItem(panel.Selected) as ListBoxItem)?.Focus();
        }
        else
            return;

        e.Handled = true;
    }

    private void ArrangePanel()
    {
        bool stacked = ActualWidth < 880;
        bool shortWindow = ActualHeight < 515;
        bool compact = stacked || shortWindow;
        Shell.Margin = compact ? new Thickness(14, 10, 14, 8) : new Thickness(28, 22, 28, 22);
        Brand.Visibility = ActualWidth < 650 ? Visibility.Collapsed : Visibility.Visible;
        SourceBar.Padding = compact ? new Thickness(0, 7, 0, 7) : new Thickness(0, 20, 0, 18);
        SourceBar.Margin = new Thickness(0, 0, 0, compact ? 8 : 22);

        ListWidth.Width = stacked ? new GridLength(0) : new GridLength(0.62, GridUnitType.Star);
        ListHeight.Height = new GridLength(stacked ? 1.12 : 1, GridUnitType.Star);
        DetailsHeight.Height = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumnSpan(Sidebar, stacked ? 2 : 1);
        Grid.SetRow(Details, stacked ? 1 : 0);
        Sidebar.Margin = stacked ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 22, 0);
        Grid.SetRow(SearchBox, stacked ? 0 : 1);
        SearchBox.Margin = stacked ? new Thickness(165, 0, 4, 6) : new Thickness(0, 16, 4, 16);
        SearchBox.Height = shortWindow ? 32 : 40;
        Instances.Tag = compact ? "Compact" : null;

        ConfigHeading.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Info.Margin = compact ? new Thickness(12, 8, 12, 8) : new Thickness(24, 14, 24, 14);
        Fields.Columns = compact ? 2 : 4;
        Divider.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;
        BannerHeight.Height = GridLength.Auto;
        InstanceName.FontSize = compact ? 21 : 30;
        InstanceName.MaxWidth = Math.Max(170, ActualWidth * (stacked ? 0.5 : 0.27));
        InstanceId.MaxWidth = InstanceName.MaxWidth;
        InstanceId.HorizontalAlignment = HorizontalAlignment.Left;
        InstanceId.Visibility = shortWindow ? Visibility.Collapsed : Visibility.Visible;
    }
}
