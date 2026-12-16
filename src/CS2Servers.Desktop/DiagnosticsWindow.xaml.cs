using System.Windows;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public partial class DiagnosticsWindow : Window
{
    public DiagnosticsWindow()
    {
        InitializeComponent();
        ModalWindowHelper.ApplyStandardModalBehavior(this);
    }
}
