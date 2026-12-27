using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop.Controls;

public partial class ServerCardControl : UserControl
{
    public static readonly RoutedEvent ManageRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(ManageRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ServerCardControl));

    public static readonly RoutedEvent StartRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(StartRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ServerCardControl));

    public static readonly RoutedEvent StopRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(StopRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ServerCardControl));

    public static readonly RoutedEvent RestartRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(RestartRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ServerCardControl));

    public static readonly RoutedEvent EditRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(EditRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ServerCardControl));

    public static readonly RoutedEvent CopyConnectRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(CopyConnectRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ServerCardControl));

    public static readonly RoutedEvent MapsRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(MapsRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ServerCardControl));

    public static readonly RoutedEvent ArchiveRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(ArchiveRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(ServerCardControl));

    public ServerCardControl()
    {
        InitializeComponent();
    }

    public event RoutedEventHandler ManageRequested
    {
        add => AddHandler(ManageRequestedEvent, value);
        remove => RemoveHandler(ManageRequestedEvent, value);
    }

    public event RoutedEventHandler StartRequested
    {
        add => AddHandler(StartRequestedEvent, value);
        remove => RemoveHandler(StartRequestedEvent, value);
    }

    public event RoutedEventHandler StopRequested
    {
        add => AddHandler(StopRequestedEvent, value);
        remove => RemoveHandler(StopRequestedEvent, value);
    }

    public event RoutedEventHandler RestartRequested
    {
        add => AddHandler(RestartRequestedEvent, value);
        remove => RemoveHandler(RestartRequestedEvent, value);
    }

    public event RoutedEventHandler EditRequested
    {
        add => AddHandler(EditRequestedEvent, value);
        remove => RemoveHandler(EditRequestedEvent, value);
    }

    public event RoutedEventHandler CopyConnectRequested
    {
        add => AddHandler(CopyConnectRequestedEvent, value);
        remove => RemoveHandler(CopyConnectRequestedEvent, value);
    }

    public event RoutedEventHandler MapsRequested
    {
        add => AddHandler(MapsRequestedEvent, value);
        remove => RemoveHandler(MapsRequestedEvent, value);
    }

    public event RoutedEventHandler ArchiveRequested
    {
        add => AddHandler(ArchiveRequestedEvent, value);
        remove => RemoveHandler(ArchiveRequestedEvent, value);
    }

    private void OpenMoreMenu(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu is not null)
        {
            ConfigureCardContextMenu(btn);
            btn.ContextMenu.IsOpen = true;
        }
    }

    private void OnMoreMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu is not null)
            ConfigureCardContextMenu(btn);
    }

    private void ConfigureCardContextMenu(Button btn)
    {
        btn.ContextMenu!.DataContext = DataContext;
        btn.ContextMenu.PlacementTarget = btn;
        btn.ContextMenu.Placement = PlacementMode.Bottom;
        btn.ContextMenu.HorizontalOffset = -6;
        btn.ContextMenu.VerticalOffset = 0;
    }

    private void RaiseForDataContext(RoutedEvent evt)
    {
        if (DataContext is InstanceViewModel)
            RaiseEvent(new RoutedEventArgs(evt, DataContext));
    }

    private void OnManageClick(object sender, RoutedEventArgs e) => RaiseForDataContext(ManageRequestedEvent);
    private void OnStartClick(object sender, RoutedEventArgs e) => RaiseForDataContext(StartRequestedEvent);
    private void OnStopClick(object sender, RoutedEventArgs e) => RaiseForDataContext(StopRequestedEvent);
    private void OnRestartClick(object sender, RoutedEventArgs e) => RaiseForDataContext(RestartRequestedEvent);
    private void OnEditClick(object sender, RoutedEventArgs e) => RaiseForDataContext(EditRequestedEvent);
    private void OnCopyConnectClick(object sender, RoutedEventArgs e) => RaiseForDataContext(CopyConnectRequestedEvent);
    private void OnMapsClick(object sender, RoutedEventArgs e) => RaiseForDataContext(MapsRequestedEvent);
    private void OnArchiveClick(object sender, RoutedEventArgs e) => RaiseForDataContext(ArchiveRequestedEvent);
}
