using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CS2Servers.Core.Operations;

namespace CS2Servers.Desktop;

public sealed class InstallationWindow : Window
{
    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CS2Servers", "V2", "installation-path.txt");

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CS2Servers", "V2", "Laboratory");

    public static string SelectedRoot
    {
        get
        {
            if (File.Exists(SettingsPath))
            {
                string saved = File.ReadAllText(SettingsPath).Trim();
                if (!string.IsNullOrWhiteSpace(saved)) return saved;
            }
            return DefaultRoot;
        }
    }

    public InstallationWindow()
    {
        Title = "Base CS2 e SteamCMD";
        Width = 680;
        Height = 540;
        MinWidth = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(20) };
        Content = root;

        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        top.Children.Add(new TextBlock
        {
            Text = "Diretório próprio da V2 (pasta vazia ou instalação já marcada da V2)",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold
        });

        var path = new TextBox { Text = SelectedRoot, Margin = new Thickness(0, 8, 0, 8), Padding = new Thickness(6) };
        AutomationProperties.SetAutomationId(path, "InstallPathBox");
        top.Children.Add(path);

        var rowButtons = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var choose = new Button { Content = "Escolher pasta", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        var inspectBtn = new Button { Content = "Verificar caminho", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        var start = new Button { Content = "Instalar / atualizar e verificar", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancelar operação", Padding = new Thickness(12, 6, 12, 6), IsEnabled = false };
        AutomationProperties.SetAutomationId(choose, "ChooseInstallPath");
        AutomationProperties.SetAutomationId(inspectBtn, "InspectInstallPath");
        AutomationProperties.SetAutomationId(start, "StartInstall");
        AutomationProperties.SetAutomationId(cancel, "CancelInstall");
        rowButtons.Children.Add(choose);
        rowButtons.Children.Add(inspectBtn);
        rowButtons.Children.Add(start);
        rowButtons.Children.Add(cancel);
        top.Children.Add(rowButtons);

        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetAutomationId(details, "InstallDetails");
        top.Children.Add(details);

        var state = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        AutomationProperties.SetAutomationId(state, "InstallState");
        top.Children.Add(state);

        top.Children.Add(new TextBlock { Text = "Histórico de operações", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 6) });

        var history = new ListBox();
        AutomationProperties.SetAutomationId(history, "InstallHistory");
        root.Children.Add(history);

        CancellationTokenSource? active = null;

        async Task RefreshAsync()
        {
            var installation = Installation.TryCreate(path.Text, out string? error);
            if (installation is null)
            {
                details.Text = "Caminho inválido.";
                state.Text = error ?? "Verifique o diretório escolhido.";
                history.ItemsSource = Array.Empty<string>();
                return;
            }

            var info = await installation.InspectAsync();
            double freeGiB = info.AvailableFreeBytes / (1024.0 * 1024 * 1024);
            double reqGiB = info.RequiredFreeBytes / (1024.0 * 1024 * 1024);
            string steamText = info.SteamCmdPresent ? "presente" : "ausente";
            string exeText = info.Cs2ExecutablePresent ? "presente" : "ausente";
            string manifestText = info.ManifestValid
                ? $"válido (build {info.BuildId})"
                : (info.BuildId is not null ? $"incompleto (build {info.BuildId})" : "ausente");
            string rootText = info.IsPreparedV2Root
                ? "raiz V2 confirmada"
                : (Directory.Exists(info.Root) && Directory.EnumerateFileSystemEntries(info.Root).Any()
                    ? "pasta não vazia sem marca V2 (recusada na preparação)"
                    : "pasta pronta a preparar");

            details.Text =
                $"Estado da pasta: {rootText}\n" +
                $"SteamCMD: {steamText} · cs2.exe: {exeText} · Manifesto 730: {manifestText}\n" +
                $"Espaço livre: {freeGiB:F1} GiB (mínimo exigido: {reqGiB:F0} GiB)";
            state.Text = info.OperationStatus;
            history.ItemsSource = (await installation.HistoryAsync())
                .Reverse()
                .Select(h => $"{h.Finished.LocalDateTime:g} · {h.Status} · {h.Message}")
                .ToArray();
        }

        Loaded += async (_, _) =>
        {
            try { await RefreshAsync(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { state.Text = ex.Message; }
        };

        choose.Click += async (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFolderDialog();
            if (picker.ShowDialog(this) == true)
            {
                path.Text = picker.FolderName;
                await RefreshAsync();
            }
        };

        inspectBtn.Click += async (_, _) => await RefreshAsync();

        start.Click += async (_, _) =>
        {
            try
            {
                var installation = new Installation(path.Text);
                installation.PrepareRoot();
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                await File.WriteAllTextAsync(SettingsPath, installation.Root);
                active = new CancellationTokenSource();
                start.IsEnabled = path.IsEnabled = choose.IsEnabled = inspectBtn.IsEnabled = false;
                cancel.IsEnabled = true;
                var result = await Task.Run(() => installation.InstallAsync(
                    new ProgressForwarder(text => Dispatcher.InvokeAsync(() => state.Text = text)), active.Token));
                await RefreshAsync();
                state.Text = $"{result.Status} — {result.Message}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                state.Text = ex is IOException ? ex.Message : "Não foi possível iniciar. Verifique o caminho, o acesso e operações em curso.";
            }
            finally
            {
                active?.Dispose();
                active = null;
                start.IsEnabled = path.IsEnabled = choose.IsEnabled = inspectBtn.IsEnabled = true;
                cancel.IsEnabled = false;
            }
        };

        cancel.Click += (_, _) => active?.Cancel();

        Closing += (_, args) =>
        {
            if (active is not null)
            {
                active.Cancel();
                args.Cancel = true;
                state.Text = "A cancelar. Aguarde o fim do processo.";
            }
        };
    }

    private sealed class ProgressForwarder(Action<string> update) : IProgress<string>
    {
        public void Report(string value) => update(value);
    }
}
