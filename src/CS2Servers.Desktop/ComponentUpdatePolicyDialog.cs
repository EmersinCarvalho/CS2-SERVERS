using System.Windows;
using System.Windows.Controls;
using CS2Servers.Core.Updates;

namespace CS2Servers.Desktop;

internal sealed class ComponentUpdatePolicyDialog : Window
{
    private static readonly (string Label, int Minutes)[] IntervalChoices =
    [
        ("15 minutos", 15),
        ("30 minutos", 30),
        ("1 hora", 60),
        ("3 horas", 180),
        ("6 horas", 360),
        ("12 horas", 720),
        ("24 horas", 1440)
    ];

    private readonly ComponentUpdateRecord record;
    private readonly ComboBox policyCombo;
    private readonly ComboBox intervalCombo;
    private readonly TextBox pinnedVersionBox;
    private readonly CheckBox autoEnabledCheck;
    private readonly TextBlock validationNote;

    public ComponentUpdatePolicy SelectedPolicy { get; private set; }
    public bool SelectedAutomaticEnabled { get; private set; }
    public int SelectedIntervalMinutes { get; private set; }
    public string? SelectedPinnedVersion { get; private set; }

    public ComponentUpdatePolicyDialog(Window? owner, ComponentUpdateRecord record)
    {
        this.record = record;
        SelectedPolicy = record.Policy;
        SelectedAutomaticEnabled = record.AutomaticEnabled;
        SelectedIntervalMinutes = record.CheckIntervalMinutes;
        SelectedPinnedVersion = record.PinnedVersion;

        Title = $"Configurar política — {record.DisplayName}";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Owner = owner;

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = $"{record.DisplayName} · {record.OfficialSource}",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10),
            TextWrapping = TextWrapping.Wrap
        });

        root.Children.Add(new TextBlock { Text = "Política de atualização", Margin = new Thickness(0, 0, 0, 4) });
        policyCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        policyCombo.Items.Add(new ComboBoxItem { Content = "Manual (verificar e aguardar autorização)", Tag = ComponentUpdatePolicy.Manual });
        policyCombo.Items.Add(new ComboBoxItem { Content = "Automática (respeita janela de manutenção)", Tag = ComponentUpdatePolicy.Automatic });
        if (record.ComponentKind.SupportsPinning())
            policyCombo.Items.Add(new ComboBoxItem { Content = "Fixada (Pinned)", Tag = ComponentUpdatePolicy.Pinned });

        policyCombo.SelectedIndex = record.Policy switch
        {
            ComponentUpdatePolicy.Automatic => 1,
            ComponentUpdatePolicy.Pinned when record.ComponentKind.SupportsPinning() => 2,
            _ => 0
        };
        policyCombo.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, "PolicyDialogPolicyCombo");
        root.Children.Add(policyCombo);

        if (!record.ComponentKind.SupportsPinning())
        {
            root.Children.Add(new TextBlock
            {
                Text = "Nota: A Valve / SteamCMD não disponibiliza fixação ou downgrade para este componente.",
                FontSize = 11.5,
                Foreground = TryFindResource("TextSecondary") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
        }

        autoEnabledCheck = new CheckBox
        {
            Content = "Autorizar instalação automática para este componente",
            IsChecked = record.AutomaticEnabled || record.Policy == ComponentUpdatePolicy.Automatic,
            Margin = new Thickness(0, 0, 0, 10)
        };
        autoEnabledCheck.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, "PolicyDialogAutoCheck");
        root.Children.Add(autoEnabledCheck);

        root.Children.Add(new TextBlock { Text = "Frequência de verificação", Margin = new Thickness(0, 0, 0, 4) });
        intervalCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        int matchIdx = 2; // default 60 min
        for (int i = 0; i < IntervalChoices.Length; i++)
        {
            intervalCombo.Items.Add(new ComboBoxItem { Content = IntervalChoices[i].Label, Tag = IntervalChoices[i].Minutes });
            if (IntervalChoices[i].Minutes == record.CheckIntervalMinutes)
                matchIdx = i;
        }
        intervalCombo.SelectedIndex = matchIdx;
        intervalCombo.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, "PolicyDialogIntervalCombo");
        root.Children.Add(intervalCombo);

        root.Children.Add(new TextBlock { Text = "Versão fixada (apenas para política Pinned)", Margin = new Thickness(0, 0, 0, 4) });
        pinnedVersionBox = new TextBox
        {
            Text = record.PinnedVersion ?? record.InstalledVersion ?? "",
            IsEnabled = record.ComponentKind.SupportsPinning(),
            Margin = new Thickness(0, 0, 0, 10),
            Padding = new Thickness(8, 5, 8, 5)
        };
        pinnedVersionBox.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, "PolicyDialogPinnedBox");
        root.Children.Add(pinnedVersionBox);

        validationNote = new TextBlock
        {
            Text = "",
            Foreground = TryFindResource("StatusError") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.IndianRed,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 8)
        };
        root.Children.Add(validationNote);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        var saveBtn = new Button { Content = "Guardar política", Padding = new Thickness(14, 6, 14, 6) };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
            saveBtn.Style = primaryStyle;
        saveBtn.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, "PolicyDialogSaveBtn");
        saveBtn.Click += (_, _) => OnSaveClicked();

        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(saveBtn);
        root.Children.Add(buttons);
        Content = root;

        policyCombo.SelectionChanged += (_, _) => UpdateInputEnablement();
        UpdateInputEnablement();
    }

    private void UpdateInputEnablement()
    {
        var pol = GetSelectedPolicy();
        pinnedVersionBox.IsEnabled = record.ComponentKind.SupportsPinning() && pol == ComponentUpdatePolicy.Pinned;
        autoEnabledCheck.IsEnabled = pol == ComponentUpdatePolicy.Automatic;
        if (pol != ComponentUpdatePolicy.Automatic)
            autoEnabledCheck.IsChecked = false;
        else if (autoEnabledCheck.IsChecked == false)
            autoEnabledCheck.IsChecked = true;
    }

    private ComponentUpdatePolicy GetSelectedPolicy() =>
        policyCombo.SelectedItem is ComboBoxItem { Tag: ComponentUpdatePolicy p } ? p : ComponentUpdatePolicy.Manual;

    private void OnSaveClicked()
    {
        var pol = GetSelectedPolicy();
        if (!record.ComponentKind.SupportsOptionalPolicy(pol))
        {
            ShowError($"A política Pinned não é suportada para {record.DisplayName}.");
            return;
        }

        string? pinned = pol == ComponentUpdatePolicy.Pinned ? pinnedVersionBox.Text.Trim() : null;
        if (pol == ComponentUpdatePolicy.Pinned && string.IsNullOrWhiteSpace(pinned))
        {
            ShowError("Indique o identificador/tag da versão a fixar (Pinned).");
            return;
        }

        SelectedPolicy = pol;
        SelectedAutomaticEnabled = pol == ComponentUpdatePolicy.Automatic && autoEnabledCheck.IsChecked == true;
        SelectedIntervalMinutes = intervalCombo.SelectedItem is ComboBoxItem { Tag: int m } ? m : record.CheckIntervalMinutes;
        SelectedPinnedVersion = pinned;
        DialogResult = true;
    }

    private void ShowError(string msg)
    {
        validationNote.Text = msg;
        validationNote.Visibility = Visibility.Visible;
    }
}
