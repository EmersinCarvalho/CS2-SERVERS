using System.Windows;

namespace CS2Servers.Desktop.Navigation;

public enum NavSection
{
    Dashboard = 0,
    Servers = 1,
    Settings = 2,
    ServerDetail = 3,
    Cs2Base = 4,
    MapsWorkshop = 5,
    Extensions = 6,
    Automations = 7,
    Backups = 8,
    History = 9
}

public enum DashboardViewMode
{
    Grid = 0,
    List = 1
}

public enum DashboardStatusFilter
{
    All = 0,
    Online = 1,
    Offline = 2,
    Starting = 3,
    Attention = 4
}

public enum DashboardSortMode
{
    Name = 0,
    Status = 1,
    Players = 2
}

public enum ConsoleFilterMode
{
    All = 0,
    Commands = 1,
    Responses = 2,
    InfoWarnings = 3,
    Errors = 4,
    ProcessLogs = 5
}

public enum PlayerTypeFilter
{
    All = 0,
    Humans = 1,
    Bots = 2
}

public sealed record UiPreferences(
    double Width,
    double Height,
    bool IsMaximized,
    bool IsSidebarCollapsed,
    bool IsRightPanelVisible,
    NavSection ActiveSection,
    DashboardViewMode DashboardViewMode = DashboardViewMode.Grid,
    DashboardStatusFilter DashboardStatusFilter = DashboardStatusFilter.All,
    DashboardSortMode DashboardSortMode = DashboardSortMode.Name)
{
    public const double DefaultWidth = 1280;
    public const double DefaultHeight = 760;
    public const double MinSupportedWidth = 800;
    public const double MinSupportedHeight = 600;

    public static UiPreferences Default { get; } = new(
        DefaultWidth,
        DefaultHeight,
        IsMaximized: false,
        IsSidebarCollapsed: false,
        IsRightPanelVisible: true,
        ActiveSection: NavSection.Dashboard,
        DashboardViewMode: DashboardViewMode.Grid,
        DashboardStatusFilter: DashboardStatusFilter.All,
        DashboardSortMode: DashboardSortMode.Name);

    public static UiPreferences ClampToBounds(UiPreferences prefs, Rect workArea)
    {
        double maxW = workArea.Width > 0 && !double.IsNaN(workArea.Width) && !double.IsInfinity(workArea.Width)
            ? workArea.Width
            : DefaultWidth;
        double maxH = workArea.Height > 0 && !double.IsNaN(workArea.Height) && !double.IsInfinity(workArea.Height)
            ? workArea.Height
            : DefaultHeight;

        double minW = Math.Min(MinSupportedWidth, maxW);
        double minH = Math.Min(MinSupportedHeight, maxH);

        double rawW = double.IsNaN(prefs.Width) || double.IsInfinity(prefs.Width) || prefs.Width <= 0
            ? DefaultWidth
            : prefs.Width;
        double rawH = double.IsNaN(prefs.Height) || double.IsInfinity(prefs.Height) || prefs.Height <= 0
            ? DefaultHeight
            : prefs.Height;

        double clampedW = Math.Clamp(rawW, minW, maxW);
        double clampedH = Math.Clamp(rawH, minH, maxH);

        var section = Enum.IsDefined(prefs.ActiveSection) ? prefs.ActiveSection : NavSection.Dashboard;
        if (section == NavSection.ServerDetail)
            section = NavSection.Servers;

        return prefs with
        {
            Width = Math.Round(clampedW),
            Height = Math.Round(clampedH),
            ActiveSection = section,
            DashboardViewMode = Enum.IsDefined(prefs.DashboardViewMode) ? prefs.DashboardViewMode : DashboardViewMode.Grid,
            DashboardStatusFilter = Enum.IsDefined(prefs.DashboardStatusFilter) ? prefs.DashboardStatusFilter : DashboardStatusFilter.All,
            DashboardSortMode = Enum.IsDefined(prefs.DashboardSortMode) ? prefs.DashboardSortMode : DashboardSortMode.Name
        };
    }
}
