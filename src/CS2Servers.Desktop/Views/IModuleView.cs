using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop.Views;

/// <summary>
/// Contrato comum para módulos integrados na área central da janela principal.
/// </summary>
public interface IModuleView : IDisposable
{
    bool HasActiveOperation { get; }
    string ActiveOperationDescription { get; }
    event Action? ActiveOperationCompleted;
    void OnNavigatedTo();
    void OnNavigatedFrom();
    void SaveUiState(ModuleUiStateCache cache);
    void RestoreUiState(ModuleUiStateCache cache);
    void ApplyResponsiveLayout(double centralWidth, double centralHeight);
    void CancelActiveOperation();
}
