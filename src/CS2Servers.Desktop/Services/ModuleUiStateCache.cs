using CS2Servers.Desktop.Navigation;

namespace CS2Servers.Desktop.Services;

public sealed record ModuleUiState(
    int SelectedTabIndex = 0,
    string SearchQuery = "",
    int FilterIndex = 0,
    int SortIndex = 0,
    string? SelectedInstanceId = null,
    string SecondarySearchQuery = "",
    int SecondaryFilterIndex = 0);

/// <summary>
/// Guarda apenas seleções, pesquisas e abas ativas em memória leve quando uma vista embutida é libertada.
/// </summary>
public sealed class ModuleUiStateCache
{
    private readonly Dictionary<NavSection, ModuleUiState> states = new();

    public void Save(NavSection section, ModuleUiState state) => states[section] = state;

    public ModuleUiState? TryGet(NavSection section) =>
        states.TryGetValue(section, out var state) ? state : null;

    public void Clear() => states.Clear();
}
