using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace CS2Servers.Desktop;

public enum WorkerCloseChoice
{
    Cancel,
    CloseUiOnly,
    StopWorkerKeepServers,
    StopServersAndWorker
}

public sealed class CloseActionDialog : Window
{
    private static Brush Hex(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;

    public CloseActionDialog(
        int activeServerCount,
        bool continueAfterUiCloseDefault,
        bool hasActiveMaintenance,
        string? activeMaintenanceTitle)
    {
        Title = "Encerrar CS2 Servers V2";
        Width = 540;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = Hex("#0B1018");
        Foreground = Hex("#F1F5F9");

        var root = new StackPanel { Margin = new Thickness(20) };

        root.Children.Add(new TextBlock
        {
            Text = "Como deseja encerrar o gestor?",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = Hex("#F1F5F9"),
            Margin = new Thickness(0, 0, 0, 6)
        });

        root.Children.Add(new TextBlock
        {
            Text = activeServerCount > 0
                ? $"O Worker autónomo está ligado e gere atualmente {activeServerCount} servidor(es) CS2 ativo(s)."
                : "O Worker autónomo está ligado em segundo plano para agendamentos, atualizações e recuperação.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Hex("#94A3B8"),
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 14)
        });

        if (hasActiveMaintenance)
        {
            var warnBorder = new Border
            {
                Background = Hex("#2A1F0B"),
                BorderBrush = Hex("#FBBF24"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 12)
            };
            warnBorder.Child = new TextBlock
            {
                Text = $"Aviso de manutenção ativa: '{activeMaintenanceTitle ?? "Operação crítica"}' está em curso. Fechar apenas a interface preserva esta operação em segurança; parar o Worker pode interrompê-la.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Hex("#FDE68A"),
                FontSize = 12
            };
            root.Children.Add(warnBorder);
        }

        root.Children.Add(BuildOptionButton(
            "CloseChoiceUiOnlyBtn",
            "Fechar apenas a interface" + (continueAfterUiCloseDefault ? " (Recomendado)" : ""),
            "O Worker, os servidores CS2, as automatizações, as atualizações e os backups continuam em execução 24/7.",
            accent: continueAfterUiCloseDefault,
            destructive: false,
            onClick: () => { SelectedChoice = WorkerCloseChoice.CloseUiOnly; DialogResult = true; }));

        root.Children.Add(BuildOptionButton(
            "CloseChoiceStopWorkerOnlyBtn",
            "Parar o Worker (manter servidores CS2 ativos)",
            "Os processos cs2.exe em execução continuam ativos, mas o agendador, a recuperação automática e a monitorização ficam em pausa até reiniciar o Worker.",
            accent: false,
            destructive: false,
            onClick: () => { SelectedChoice = WorkerCloseChoice.StopWorkerKeepServers; DialogResult = true; }));

        root.Children.Add(BuildOptionButton(
            "CloseChoiceStopAllBtn",
            activeServerCount > 0
                ? $"Parar {activeServerCount} servidor(es) e o Worker"
                : "Parar o Worker e encerrar completamente",
            "Realiza paragem controlada de todos os servidores CS2 geridos e encerra o serviço Worker.",
            accent: false,
            destructive: true,
            onClick: () => { SelectedChoice = WorkerCloseChoice.StopServersAndWorker; DialogResult = true; }));

        var cancelBtn = new Button
        {
            Content = "Cancelar",
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(0, 6, 0, 0),
            Background = Hex("#141E2C"),
            Foreground = Hex("#E2E8F0"),
            BorderBrush = Hex("#263344"),
            BorderThickness = new Thickness(1)
        };
        AutomationProperties.SetAutomationId(cancelBtn, "CloseChoiceCancelBtn");
        cancelBtn.Click += (_, _) => { SelectedChoice = WorkerCloseChoice.Cancel; DialogResult = false; };
        root.Children.Add(cancelBtn);

        Content = root;
    }

    public WorkerCloseChoice SelectedChoice { get; private set; } = WorkerCloseChoice.Cancel;

    private static Button BuildOptionButton(
        string automationId,
        string title,
        string subtitle,
        bool accent,
        bool destructive,
        Action onClick)
    {
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = destructive ? Hex("#FCA5A5") : (accent ? Hex("#5EEAD4") : Hex("#F1F5F9")),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11.5,
            Foreground = Hex("#94A3B8"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        });

        var btn = new Button
        {
            Content = panel,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Background = accent ? Hex("#10252B") : Hex("#141E2C"),
            BorderBrush = destructive ? Hex("#7F1D1D") : (accent ? Hex("#5EEAD4") : Hex("#263344")),
            BorderThickness = new Thickness(1)
        };
        AutomationProperties.SetAutomationId(btn, automationId);
        AutomationProperties.SetName(btn, title);
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
