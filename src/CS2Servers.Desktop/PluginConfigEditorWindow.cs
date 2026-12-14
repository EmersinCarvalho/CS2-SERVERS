using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Desktop;

public sealed class PluginConfigEditorWindow : Window
{
    private readonly Installation installation;
    private readonly PluginConfigService service;
    private readonly IReadOnlyList<PluginConfigFileInfo> files;
    private readonly bool hasActiveInstances;

    public PluginConfigEditorWindow(
        Installation installation,
        PluginConfigService service,
        IReadOnlyList<PluginConfigFileInfo> files,
        bool hasActiveInstances)
    {
        this.installation = installation;
        this.service = service;
        this.files = files;
        this.hasActiveInstances = hasActiveInstances;

        Title = "Editor de configurações de plugins";
        Width = 760;
        Height = 560;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x16, 0x22));
        Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF7, 0xFC));

        var root = new DockPanel { Margin = new Thickness(18) };
        Content = root;

        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        if (hasActiveInstances)
        {
            var warn = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x39, 0x2E, 0x22)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 8)
            };
            warn.Child = new TextBlock
            {
                Text = "Aviso: existem instâncias ativas. Guardar alterações exige reiniciar o servidor para aplicar novas configurações.",
                Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xCF, 0x8E)),
                TextWrapping = TextWrapping.Wrap
            };
            top.Children.Add(warn);
        }

        var fileRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var fileCombo = new ComboBox { DisplayMemberPath = "RelativePath", ItemsSource = files };
        AutomationProperties.SetAutomationId(fileCombo, "PluginConfigFileCombo");
        fileRow.Children.Add(new TextBlock { Text = "Ficheiro:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        fileRow.Children.Add(fileCombo);
        top.Children.Add(fileRow);

        var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var findBtn = new Button { Content = "Localizar", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
        var searchBox = new TextBox
        {
            Background = new SolidColorBrush(Color.FromRgb(0x11, 0x1C, 0x2A)),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            Padding = new Thickness(6, 4, 6, 4)
        };
        DockPanel.SetDock(findBtn, Dock.Right);
        searchRow.Children.Add(findBtn);
        searchRow.Children.Add(searchBox);
        top.Children.Add(searchRow);

        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var btnStack = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(btnStack, Dock.Right);
        var validateBtn = new Button { Content = "Validar", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 6, 0) };
        var restoreBtn = new Button { Content = "Restaurar backup", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 6, 0) };
        var saveBtn = new Button { Content = "Guardar", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 6, 0) };
        var closeBtn = new Button { Content = "Fechar", IsCancel = true, Padding = new Thickness(10, 6, 10, 6) };
        AutomationProperties.SetAutomationId(validateBtn, "ValidateConfigBtn");
        AutomationProperties.SetAutomationId(restoreBtn, "RestoreConfigBtn");
        AutomationProperties.SetAutomationId(saveBtn, "SaveConfigBtn");
        btnStack.Children.Add(validateBtn);
        btnStack.Children.Add(restoreBtn);
        btnStack.Children.Add(saveBtn);
        btnStack.Children.Add(closeBtn);
        footer.Children.Add(btnStack);

        var statusText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0) };
        AutomationProperties.SetAutomationId(statusText, "ConfigEditorStatus");
        footer.Children.Add(statusText);

        var editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.FromRgb(0x11, 0x1C, 0x2A)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE7, 0xEF, 0xF8)),
            CaretBrush = Brushes.White,
            Padding = new Thickness(10)
        };
        AutomationProperties.SetAutomationId(editor, "ConfigEditorBox");
        root.Children.Add(editor);

        int searchOffset = 0;

        async Task LoadSelectedAsync()
        {
            if (fileCombo.SelectedItem is not PluginConfigFileInfo info) return;
            try
            {
                editor.Text = await service.ReadAsync(installation, info.FilePath);
                restoreBtn.IsEnabled = File.Exists(info.FilePath + ".bak");
                statusText.Text = $"{info.Format} · {(restoreBtn.IsEnabled ? "Backup .bak disponível" : "Sem backup anterior")}";
                searchOffset = 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                statusText.Text = ex.Message;
            }
        }

        fileCombo.SelectionChanged += async (_, _) => await LoadSelectedAsync();

        findBtn.Click += (_, _) =>
        {
            string q = searchBox.Text;
            if (string.IsNullOrEmpty(q) || string.IsNullOrEmpty(editor.Text)) return;
            int idx = editor.Text.IndexOf(q, searchOffset, StringComparison.OrdinalIgnoreCase);
            if (idx < 0 && searchOffset > 0)
                idx = editor.Text.IndexOf(q, 0, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                editor.Focus();
                editor.Select(idx, q.Length);
                searchOffset = idx + q.Length;
                statusText.Text = $"Encontrado na posição {idx}.";
            }
            else
            {
                statusText.Text = "Texto não encontrado.";
            }
        };

        validateBtn.Click += (_, _) =>
        {
            if (fileCombo.SelectedItem is not PluginConfigFileInfo info) return;
            string? err = PluginConfigService.ValidateSyntax(info.Format, editor.Text);
            statusText.Text = err ?? $"Sintaxe {info.Format} válida.";
        };

        saveBtn.Click += async (_, _) =>
        {
            if (fileCombo.SelectedItem is not PluginConfigFileInfo info) return;
            try
            {
                await service.SaveWithBackupAsync(installation, info.FilePath, editor.Text);
                restoreBtn.IsEnabled = true;
                statusText.Text = this.hasActiveInstances
                    ? "Guardado com backup .bak. Reinicie as instâncias ativas para aplicar."
                    : "Guardado com segurança (backup .bak atualizado).";
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                statusText.Text = ex.Message;
            }
        };

        restoreBtn.Click += async (_, _) =>
        {
            if (fileCombo.SelectedItem is not PluginConfigFileInfo info) return;
            if (MessageBox.Show(this, $"Restaurar o backup anterior de '{info.RelativePath}'?", "Restaurar backup", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            try
            {
                editor.Text = await service.RestoreBackupAsync(installation, info.FilePath);
                statusText.Text = "Backup anterior restaurado.";
            }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                statusText.Text = ex.Message;
            }
        };

        Loaded += async (_, _) =>
        {
            if (files.Count > 0)
            {
                fileCombo.SelectedIndex = 0;
                await LoadSelectedAsync();
            }
            else
            {
                statusText.Text = "Nenhum ficheiro de configuração JSON/CFG/INI/TOML encontrado.";
                saveBtn.IsEnabled = validateBtn.IsEnabled = restoreBtn.IsEnabled = false;
            }
        };
    }
}
