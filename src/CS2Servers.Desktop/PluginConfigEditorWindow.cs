using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class PluginConfigEditorWindow : Window
{
    private static readonly Brush FallbackBg = FrozenBrush(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = FrozenBrush(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackInput = FrozenBrush(0x0E, 0x16, 0x22);
    private static readonly Brush FallbackBorder = FrozenBrush(0x26, 0x33, 0x44);
    private static readonly Brush FallbackText = FrozenBrush(0xF1, 0xF5, 0xF9);
    private static readonly Brush FallbackMuted = FrozenBrush(0x94, 0xA3, 0xB8);
    private static readonly Brush FallbackWarnBg = FrozenBrush(0x1F, 0xFB, 0xBF, 0x24);
    private static readonly Brush FallbackWarnFg = FrozenBrush(0xFB, 0xBF, 0x24);

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b) => FrozenBrush(0xFF, r, g, b);

    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private readonly Installation installation;
    private readonly PluginConfigService service;
    private readonly IReadOnlyList<PluginConfigFileInfo> files;
    private readonly bool hasActiveInstances;

    public PluginConfigEditorWindow(
        Installation installation,
        PluginConfigService service,
        IReadOnlyList<PluginConfigFileInfo> files,
        bool hasActiveInstances,
        string? initialFilePath = null)
    {
        this.installation = installation;
        this.service = service;
        this.files = files;
        this.hasActiveInstances = hasActiveInstances;

        Title = "Editor de configurações de plugins";
        Width = 780;
        Height = 580;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", FallbackBg);
        Foreground = Res("TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        UseLayoutRounding = true;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        var root = new DockPanel { Margin = new Thickness(18) };
        Content = root;

        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        if (hasActiveInstances)
        {
            var warn = new Border
            {
                Background = Res("StatusWarningSubtle", FallbackWarnBg),
                BorderBrush = Res("StatusWarning", FallbackWarnFg),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 10)
            };
            warn.Child = new TextBlock
            {
                Text = "Aviso: existem instâncias ativas. Guardar alterações exige reiniciar o servidor para aplicar novas configurações.",
                Foreground = Res("StatusWarning", FallbackWarnFg),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            top.Children.Add(warn);
        }

        var selectorCard = new Border
        {
            Background = Res("BgCard", FallbackCard),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var selectorStack = new StackPanel();
        selectorCard.Child = selectorStack;

        var fileRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var fileCombo = new ComboBox { DisplayMemberPath = "RelativePath", ItemsSource = files };
        AutomationProperties.SetAutomationId(fileCombo, "PluginConfigFileCombo");
        fileRow.Children.Add(new TextBlock
        {
            Text = "Ficheiro:",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("TextSecondary", FallbackMuted),
            Margin = new Thickness(0, 0, 10, 0)
        });
        fileRow.Children.Add(fileCombo);
        selectorStack.Children.Add(fileRow);

        var searchRow = new DockPanel();
        var findBtn = new Button { Content = "Localizar", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        var searchBox = new TextBox
        {
            Background = Res("BgInput", FallbackInput),
            Foreground = Res("TextPrimary", FallbackText),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            CaretBrush = Brushes.White,
            Padding = new Thickness(8, 5, 8, 5)
        };
        DockPanel.SetDock(findBtn, Dock.Right);
        searchRow.Children.Add(findBtn);
        searchRow.Children.Add(searchBox);
        selectorStack.Children.Add(searchRow);
        top.Children.Add(selectorCard);

        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var btnStack = new WrapPanel { Margin = new Thickness(10, 0, 0, 0) };
        DockPanel.SetDock(btnStack, Dock.Right);
        var validateBtn = new Button { Content = "Validar", Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(0, 0, 6, 0) };
        var restoreBtn = new Button { Content = "Restaurar backup", Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(0, 0, 6, 0) };
        var saveBtn = new Button { Content = "Guardar", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 6, 0) };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
            saveBtn.Style = primaryStyle;
        var closeBtn = new Button { Content = "Fechar", IsCancel = true, Padding = new Thickness(11, 6, 11, 6) };
        AutomationProperties.SetAutomationId(validateBtn, "ValidateConfigBtn");
        AutomationProperties.SetAutomationId(restoreBtn, "RestoreConfigBtn");
        AutomationProperties.SetAutomationId(saveBtn, "SaveConfigBtn");
        btnStack.Children.Add(validateBtn);
        btnStack.Children.Add(restoreBtn);
        btnStack.Children.Add(saveBtn);
        btnStack.Children.Add(closeBtn);
        footer.Children.Add(btnStack);

        var statusText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("TextSecondary", FallbackMuted),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 10, 0)
        };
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
            Background = Res("BgInput", FallbackInput),
            Foreground = Res("TextPrimary", FallbackText),
            BorderBrush = Res("BorderDefault", FallbackBorder),
            CaretBrush = Brushes.White,
            Padding = new Thickness(12)
        };
        AutomationProperties.SetAutomationId(editor, "ConfigEditorBox");
        root.Children.Add(editor);

        int searchOffset = 0;
        bool isClosed = false;

        async Task LoadSelectedAsync()
        {
            if (isClosed || fileCombo.SelectedItem is not PluginConfigFileInfo info) return;
            try
            {
                string content = await service.ReadAsync(installation, info.FilePath);
                if (isClosed) return;
                editor.Text = content;
                restoreBtn.IsEnabled = File.Exists(info.FilePath + ".bak");
                statusText.Text = $"{info.Format} · {(restoreBtn.IsEnabled ? "Backup .bak disponível" : "Sem backup anterior")}";
                searchOffset = 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!isClosed) statusText.Text = ex.Message;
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
                int initialIndex = 0;
                if (!string.IsNullOrWhiteSpace(initialFilePath))
                {
                    for (int i = 0; i < files.Count; i++)
                    {
                        if (string.Equals(files[i].FilePath, initialFilePath, StringComparison.OrdinalIgnoreCase))
                        {
                            initialIndex = i;
                            break;
                        }
                    }
                }
                fileCombo.SelectedIndex = initialIndex;
                await LoadSelectedAsync();
            }
            else
            {
                statusText.Text = "Nenhum ficheiro de configuração JSON/CFG/INI/TOML encontrado.";
                saveBtn.IsEnabled = validateBtn.IsEnabled = restoreBtn.IsEnabled = false;
            }
        };

        Closed += (_, _) =>
        {
            isClosed = true;
            editor.Text = string.Empty;
            fileCombo.ItemsSource = null;
        };
    }
}
