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
    History = 9,
    Integrations = 10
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
    DashboardSortMode DashboardSortMode = DashboardSortMode.Name,
    double? Left = null,
    double? Top = null,
    bool StartMaximized = false,
    int LayoutVersion = 0)
{
    public const double DefaultWidth = 1480;
    public const double DefaultHeight = 900;
    public const double MaxAutoWidth = 1720;
    public const double MaxAutoHeight = 1020;
    public const double LegacyDefaultWidth = 1280;
    public const double LegacyDefaultHeight = 760;
    public const int CurrentLayoutVersion = 2;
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
        DashboardSortMode: DashboardSortMode.Name,
        Left: null,
        Top: null,
        StartMaximized: false,
        LayoutVersion: CurrentLayoutVersion);

    public static UiPreferences ComputeAdaptiveDefault(Rect workArea, bool startMaximizedPreference = false)
    {
        double maxW = workArea.Width > 0 && double.IsFinite(workArea.Width) ? workArea.Width : DefaultWidth;
        double maxH = workArea.Height > 0 && double.IsFinite(workArea.Height) ? workArea.Height : DefaultHeight;
        double originX = double.IsFinite(workArea.Left) ? workArea.Left : 0;
        double originY = double.IsFinite(workArea.Top) ? workArea.Top : 0;

        double minW = Math.Min(MinSupportedWidth, maxW);
        double minH = Math.Min(MinSupportedHeight, maxH);

        bool spacious = maxW >= DefaultWidth && maxH >= 860;
        double w = spacious
            ? Math.Clamp(Math.Round(maxW * 0.86), DefaultWidth, Math.Min(MaxAutoWidth, maxW))
            : Math.Clamp(Math.Round(maxW * 0.92), minW, maxW);
        double h = spacious
            ? Math.Clamp(Math.Round(maxH * 0.88), DefaultHeight, Math.Min(MaxAutoHeight, maxH))
            : Math.Clamp(Math.Round(maxH * 0.92), minH, maxH);

        double left = Math.Round(originX + Math.Max(0, (maxW - w) / 2.0));
        double top = Math.Round(originY + Math.Max(0, (maxH - h) / 2.0));
        bool maximize = startMaximizedPreference || (!spacious && maxW >= 1024);

        return Default with
        {
            Width = w,
            Height = h,
            Left = left,
            Top = top,
            IsMaximized = maximize,
            StartMaximized = startMaximizedPreference,
            LayoutVersion = CurrentLayoutVersion
        };
    }

    public static UiPreferences ResolveStartupPlacement(
        UiPreferences loaded,
        IReadOnlyList<Rect> monitorWorkAreas,
        Rect activeWorkArea)
    {
        bool isFreshDefault = loaded.Left is null && loaded.Top is null && !loaded.IsMaximized
            && Math.Abs(loaded.Width - DefaultWidth) <= 1 && Math.Abs(loaded.Height - DefaultHeight) <= 1;
        bool isLegacyDefault = loaded.LayoutVersion < CurrentLayoutVersion && !loaded.IsMaximized
            && Math.Abs(loaded.Width - LegacyDefaultWidth) <= 2 && Math.Abs(loaded.Height - LegacyDefaultHeight) <= 2;

        if (isFreshDefault || isLegacyDefault)
        {
            var adaptive = ComputeAdaptiveDefault(activeWorkArea, loaded.StartMaximized);
            var preservedSection = Enum.IsDefined(loaded.ActiveSection) && loaded.ActiveSection != NavSection.ServerDetail
                ? loaded.ActiveSection
                : (loaded.ActiveSection == NavSection.ServerDetail ? NavSection.Servers : NavSection.Dashboard);

            return loaded with
            {
                Width = adaptive.Width,
                Height = adaptive.Height,
                Left = adaptive.Left,
                Top = adaptive.Top,
                IsMaximized = adaptive.IsMaximized,
                ActiveSection = preservedSection,
                DashboardViewMode = Enum.IsDefined(loaded.DashboardViewMode) ? loaded.DashboardViewMode : DashboardViewMode.Grid,
                DashboardStatusFilter = Enum.IsDefined(loaded.DashboardStatusFilter) ? loaded.DashboardStatusFilter : DashboardStatusFilter.All,
                DashboardSortMode = Enum.IsDefined(loaded.DashboardSortMode) ? loaded.DashboardSortMode : DashboardSortMode.Name,
                LayoutVersion = CurrentLayoutVersion
            };
        }

        Rect targetWorkArea = activeWorkArea;
        bool hasValidSavedPos = loaded.Left is double sx && loaded.Top is double sy && double.IsFinite(sx) && double.IsFinite(sy);
        if (hasValidSavedPos && monitorWorkAreas.Count > 0)
        {
            double sw = double.IsFinite(loaded.Width) && loaded.Width > 0 ? loaded.Width : DefaultWidth;
            double sh = double.IsFinite(loaded.Height) && loaded.Height > 0 ? loaded.Height : DefaultHeight;
            var savedRect = new Rect(loaded.Left!.Value, loaded.Top!.Value, sw, sh);
            double savedArea = Math.Max(1.0, sw * sh);

            Rect? bestMonitor = null;
            double bestOverlap = 0;
            foreach (var mon in monitorWorkAreas)
            {
                var inter = Rect.Intersect(savedRect, mon);
                if (inter.IsEmpty) continue;
                double area = inter.Width * inter.Height;
                if (area > bestOverlap)
                {
                    bestOverlap = area;
                    bestMonitor = mon;
                }
            }

            if (bestMonitor is Rect matched && bestOverlap >= savedArea * 0.25)
                targetWorkArea = matched;
            else
                hasValidSavedPos = false;
        }

        var candidate = hasValidSavedPos
            ? loaded
            : loaded with { Left = null, Top = null };
        var clamped = ClampToBounds(candidate, targetWorkArea);

        if (clamped.Left is null || clamped.Top is null)
        {
            double originX = double.IsFinite(targetWorkArea.Left) ? targetWorkArea.Left : 0;
            double originY = double.IsFinite(targetWorkArea.Top) ? targetWorkArea.Top : 0;
            clamped = clamped with
            {
                Left = Math.Round(originX + Math.Max(0, (targetWorkArea.Width - clamped.Width) / 2.0)),
                Top = Math.Round(originY + Math.Max(0, (targetWorkArea.Height - clamped.Height) / 2.0))
            };
        }

        return clamped with
        {
            IsMaximized = loaded.IsMaximized || loaded.StartMaximized,
            LayoutVersion = CurrentLayoutVersion
        };
    }

    public static UiPreferences ClampToBounds(UiPreferences prefs, Rect workArea)
    {
        double maxW = workArea.Width > 0 && double.IsFinite(workArea.Width)
            ? workArea.Width
            : DefaultWidth;
        double maxH = workArea.Height > 0 && double.IsFinite(workArea.Height)
            ? workArea.Height
            : DefaultHeight;
        double originX = double.IsFinite(workArea.Left) ? workArea.Left : 0;
        double originY = double.IsFinite(workArea.Top) ? workArea.Top : 0;

        double minW = Math.Min(MinSupportedWidth, maxW);
        double minH = Math.Min(MinSupportedHeight, maxH);

        double rawW = !double.IsFinite(prefs.Width) || prefs.Width <= 0
            ? DefaultWidth
            : prefs.Width;
        double rawH = !double.IsFinite(prefs.Height) || prefs.Height <= 0
            ? DefaultHeight
            : prefs.Height;

        double clampedW = Math.Round(Math.Clamp(rawW, minW, maxW));
        double clampedH = Math.Round(Math.Clamp(rawH, minH, maxH));

        double? clampedLeft = null;
        double? clampedTop = null;
        if (prefs.Left is double l && double.IsFinite(l))
        {
            double maxLeft = originX + Math.Max(0, maxW - clampedW);
            clampedLeft = Math.Round(Math.Clamp(l, originX, maxLeft));
        }
        if (prefs.Top is double t && double.IsFinite(t))
        {
            double maxTop = originY + Math.Max(0, maxH - clampedH);
            clampedTop = Math.Round(Math.Clamp(t, originY, maxTop));
        }

        var section = Enum.IsDefined(prefs.ActiveSection) ? prefs.ActiveSection : NavSection.Dashboard;
        if (section == NavSection.ServerDetail)
            section = NavSection.Servers;

        return prefs with
        {
            Width = clampedW,
            Height = clampedH,
            Left = clampedLeft,
            Top = clampedTop,
            ActiveSection = section,
            DashboardViewMode = Enum.IsDefined(prefs.DashboardViewMode) ? prefs.DashboardViewMode : DashboardViewMode.Grid,
            DashboardStatusFilter = Enum.IsDefined(prefs.DashboardStatusFilter) ? prefs.DashboardStatusFilter : DashboardStatusFilter.All,
            DashboardSortMode = Enum.IsDefined(prefs.DashboardSortMode) ? prefs.DashboardSortMode : DashboardSortMode.Name
        };
    }
}
