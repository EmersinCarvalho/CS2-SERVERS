using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Automation;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class AutomationTaskDialog : Window
{
    private sealed class SelectableInstance(string id, string label, bool isChecked)
    {
        public string Id { get; } = id;
        public string Label { get; } = label;
        public bool IsChecked { get; set; } = isChecked;
    }

    private readonly AutomationTaskDefinition? existing;
    private readonly List<SelectableInstance> instanceItems;

    private readonly TextBox nameBox = new() { Margin = new Thickness(0, 4, 0, 10) };
    private readonly ComboBox kindCombo = new() { Margin = new Thickness(0, 4, 0, 10) };
    private readonly CheckBox enabledCheck = new() { Content = "Tarefa ativa", IsChecked = true, Margin = new Thickness(0, 0, 0, 10) };

    private readonly ComboBox scopeCombo = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly FrameworkElement instancesPanel;
    private readonly ItemsControl instancesList = new();

    private readonly ComboBox scheduleModeCombo = new() { Margin = new Thickness(0, 4, 0, 10) };
    private readonly StackPanel dailyPanel = new();
    private readonly TextBox timeBox = new() { Text = "06:00", Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8) };
    private readonly CheckBox[] dayChecks = new CheckBox[7];
    private readonly StackPanel intervalPanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox intervalBox = new() { Text = "60", Width = 100, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 10) };

    private readonly ComboBox missedPolicyCombo = new() { Margin = new Thickness(0, 4, 0, 10) };

    private readonly StackPanel payloadPanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock payloadLabel = new() { Text = "Parâmetro:" };
    private readonly TextBox payloadBox = new() { Margin = new Thickness(0, 4, 0, 10) };

    private readonly StackPanel updateOptionsPanel = new() { Visibility = Visibility.Collapsed };
    private readonly CheckBox allowAutoInstallCheck = new() { Content = "Autorizar instalação automática na base partilhada", Margin = new Thickness(0, 2, 0, 4) };
    private readonly CheckBox delayPlayersCheck = new() { Content = "Adiar se houver jogadores ligados ou estado não confirmado", IsChecked = true, Margin = new Thickness(0, 2, 0, 8) };
    private readonly TextBox warnSecondsBox = new() { Text = "30", Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 10) };

    public AutomationTaskDefinition? Result { get; private set; }

    private static Brush Res(FrameworkElement fe, string key, Brush fallback) =>
        fe.TryFindResource(key) as Brush ?? fallback;

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush FallbackBg = Freeze(0x0B, 0x10, 0x18);
    private static readonly Brush FallbackCard = Freeze(0x14, 0x1E, 0x2C);
    private static readonly Brush FallbackInput = Freeze(0x0E, 0x16, 0x22);
    private static readonly Brush FallbackBorder = Freeze(0x26, 0x33, 0x44);
    private static readonly Brush FallbackText = Freeze(0xF1, 0xF5, 0xF9);

    public AutomationTaskDialog(
        Window? owner,
        IReadOnlyList<(string Id, string Label)> instances,
        AutomationTaskDefinition? existingTask = null)
    {
        existing = existingTask;
        if (owner is not null) Owner = owner;
        Title = existingTask is null ? "Nova automatização" : $"Editar automatização · {existingTask.Name}";
        Width = 530;
        MaxHeight = 660;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Background = Res(this, "BgPrimary", FallbackBg);
        Foreground = Res(this, "TextPrimary", FallbackText);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        ResizeMode = ResizeMode.NoResize;
        ModalWindowHelper.ApplyStandardModalBehavior(this);

        foreach (AutomationKind k in Enum.GetValues<AutomationKind>())
        {
            var dummy = new AutomationTaskDefinition("", "", k, false, ScheduleMode.DailyTime, null, [], 60, AutomationTargetScope.SharedBase, [], MissedTaskPolicy.Ignore, false, 0, true, null, null, null, null, null);
            kindCombo.Items.Add(new ComboBoxItem { Tag = k, Content = dummy.KindLabel });
        }

        scopeCombo.Items.Add(new ComboBoxItem { Tag = AutomationTargetScope.SharedBase, Content = "Base partilhada / Todas as instâncias" });
        scopeCombo.Items.Add(new ComboBoxItem { Tag = AutomationTargetScope.SpecificInstances, Content = "Instâncias específicas" });

        scheduleModeCombo.Items.Add(new ComboBoxItem { Tag = ScheduleMode.DailyTime, Content = "Horário fixo diário" });
        scheduleModeCombo.Items.Add(new ComboBoxItem { Tag = ScheduleMode.Interval, Content = "Intervalo repetido (minutos)" });

        missedPolicyCombo.Items.Add(new ComboBoxItem { Tag = MissedTaskPolicy.Ignore, Content = "Ignorar se o gestor esteve fechado" });
        missedPolicyCombo.Items.Add(new ComboBoxItem { Tag = MissedTaskPolicy.RunOnceOnStartup, Content = "Executar uma única vez ao reabrir" });

        var selectedIds = new HashSet<string>(existingTask?.TargetInstanceIds ?? [], StringComparer.Ordinal);
        instanceItems = instances.Select(i => new SelectableInstance(i.Id, i.Label, selectedIds.Contains(i.Id))).ToList();
        var itemTemplate = new DataTemplate();
        var cbFactory = new FrameworkElementFactory(typeof(CheckBox));
        cbFactory.SetBinding(ContentControl.ContentProperty, new System.Windows.Data.Binding(nameof(SelectableInstance.Label)));
        cbFactory.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding(nameof(SelectableInstance.IsChecked)) { Mode = System.Windows.Data.BindingMode.TwoWay });
        cbFactory.SetValue(ForegroundProperty, System.Windows.Media.Brushes.White);
        cbFactory.SetValue(MarginProperty, new Thickness(0, 2, 0, 2));
        itemTemplate.VisualTree = cbFactory;
        instancesList.ItemTemplate = itemTemplate;
        instancesList.ItemsSource = instanceItems;

        var instBox = new Border
        {
            Background = Res(this, "BgInput", FallbackInput),
            BorderBrush = Res(this, "BorderDefault", FallbackBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 10),
            MaxHeight = 110,
            Child = new ScrollViewer { Content = instancesList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        instancesPanel = instBox;

        // Days of week (Mon..Sun)
        string[] dayLabels = ["Dom", "Seg", "Ter", "Qua", "Qui", "Sex", "Sáb"];
        var daysWrap = new WrapPanel { Margin = new Thickness(0, 2, 0, 10) };
        for (int i = 0; i < 7; i++)
        {
            dayChecks[i] = new CheckBox
            {
                Content = dayLabels[i],
                Tag = (DayOfWeek)i,
                Margin = new Thickness(0, 0, 10, 4),
                Foreground = System.Windows.Media.Brushes.White
            };
            daysWrap.Children.Add(dayChecks[i]);
        }

        dailyPanel.Children.Add(new TextBlock { Text = "Hora local (HH:mm):" });
        dailyPanel.Children.Add(timeBox);
        dailyPanel.Children.Add(new TextBlock { Text = "Dias da semana (nenhum selecionado = todos):" });
        dailyPanel.Children.Add(daysWrap);

        intervalPanel.Children.Add(new TextBlock { Text = "Intervalo em minutos (1 a 525600):" });
        intervalPanel.Children.Add(intervalBox);

        payloadPanel.Children.Add(payloadLabel);
        payloadPanel.Children.Add(payloadBox);

        updateOptionsPanel.Children.Add(allowAutoInstallCheck);
        updateOptionsPanel.Children.Add(delayPlayersCheck);
        updateOptionsPanel.Children.Add(new TextBlock { Text = "Aviso RCON antes de parar instâncias (segundos):" });
        updateOptionsPanel.Children.Add(warnSecondsBox);

        var okBtn = new Button { Content = "Guardar", Padding = new Thickness(15, 7, 15, 7), Margin = new Thickness(8, 0, 0, 0) };
        if (TryFindResource("PrimaryButton") is Style primaryBtnStyle)
            okBtn.Style = primaryBtnStyle;
        var cancelBtn = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        okBtn.Click += SaveClick;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(okBtn);

        Border WrapCard(params UIElement[] children)
        {
            var sp = new StackPanel();
            foreach (var c in children) sp.Children.Add(c);
            return new Border
            {
                Background = Res(this, "BgCard", FallbackCard),
                BorderBrush = Res(this, "BorderDefault", FallbackBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 10),
                Child = sp
            };
        }

        var form = new StackPanel { Margin = new Thickness(18) };
        form.Children.Add(WrapCard(
            new TextBlock { Text = "Nome da tarefa:" }, nameBox,
            new TextBlock { Text = "Tipo de automatização:" }, kindCombo,
            enabledCheck));
        form.Children.Add(WrapCard(
            new TextBlock { Text = "Alvo:" }, scopeCombo, instancesPanel));
        form.Children.Add(WrapCard(
            new TextBlock { Text = "Frequência:" }, scheduleModeCombo, dailyPanel, intervalPanel,
            new TextBlock { Text = "Se o gestor estava fechado:" }, missedPolicyCombo));
        form.Children.Add(WrapCard(payloadPanel, updateOptionsPanel));
        form.Children.Add(buttons);

        Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        kindCombo.SelectionChanged += (_, _) => UpdateConditionalFields();
        scopeCombo.SelectionChanged += (_, _) => UpdateConditionalFields();
        scheduleModeCombo.SelectionChanged += (_, _) => UpdateConditionalFields();

        PopulateInitialValues(existingTask);
        UpdateConditionalFields();
    }

    private void PopulateInitialValues(AutomationTaskDefinition? t)
    {
        if (t is null)
        {
            kindCombo.SelectedIndex = 0;
            scopeCombo.SelectedIndex = 0;
            scheduleModeCombo.SelectedIndex = 0;
            missedPolicyCombo.SelectedIndex = 0;
            return;
        }

        nameBox.Text = t.Name;
        enabledCheck.IsChecked = t.IsEnabled;
        kindCombo.SelectedIndex = Math.Max(0, Enum.GetValues<AutomationKind>().ToList().IndexOf(t.Kind));
        scopeCombo.SelectedIndex = t.TargetScope == AutomationTargetScope.SpecificInstances ? 1 : 0;
        scheduleModeCombo.SelectedIndex = t.ScheduleMode == ScheduleMode.Interval ? 1 : 0;
        timeBox.Text = (t.TimeOfDay ?? new TimeOnly(6, 0)).ToString("HH:mm");
        intervalBox.Text = t.IntervalMinutes.ToString();
        missedPolicyCombo.SelectedIndex = t.MissedPolicy == MissedTaskPolicy.RunOnceOnStartup ? 1 : 0;
        payloadBox.Text = t.Payload ?? "";
        allowAutoInstallCheck.IsChecked = t.AllowAutomaticInstall;
        delayPlayersCheck.IsChecked = t.DelayIfPlayersConnected;
        warnSecondsBox.Text = t.WarnBeforeRestartSeconds.ToString();

        var days = new HashSet<DayOfWeek>(t.DaysOfWeek);
        foreach (var chk in dayChecks)
            chk.IsChecked = days.Contains((DayOfWeek)chk.Tag!);
    }

    private AutomationKind SelectedKind =>
        (kindCombo.SelectedItem as ComboBoxItem)?.Tag is AutomationKind k ? k : AutomationKind.ServerRestart;

    private AutomationTargetScope SelectedScope =>
        (scopeCombo.SelectedItem as ComboBoxItem)?.Tag is AutomationTargetScope s ? s : AutomationTargetScope.SharedBase;

    private ScheduleMode SelectedScheduleMode =>
        (scheduleModeCombo.SelectedItem as ComboBoxItem)?.Tag is ScheduleMode m ? m : ScheduleMode.DailyTime;

    private void UpdateConditionalFields()
    {
        var kind = SelectedKind;
        bool sharedOnlyKind = kind is AutomationKind.CheckCs2Updates or AutomationKind.UpdateCs2Base
            or AutomationKind.CheckExtensionsUpdates or AutomationKind.CheckWorkshopUpdates;

        if (sharedOnlyKind)
            scopeCombo.SelectedIndex = 0;
        scopeCombo.IsEnabled = !sharedOnlyKind;
        instancesPanel.Visibility = !sharedOnlyKind && SelectedScope == AutomationTargetScope.SpecificInstances
            ? Visibility.Visible
            : Visibility.Collapsed;

        bool isDaily = SelectedScheduleMode == ScheduleMode.DailyTime;
        dailyPanel.Visibility = isDaily ? Visibility.Visible : Visibility.Collapsed;
        intervalPanel.Visibility = isDaily ? Visibility.Collapsed : Visibility.Visible;

        bool needsPayload = kind is AutomationKind.RconCommand or AutomationKind.RconSayMessage
            or AutomationKind.RconChangeMap or AutomationKind.RconExecCfg or AutomationKind.CleanOldLogs;
        payloadPanel.Visibility = needsPayload ? Visibility.Visible : Visibility.Collapsed;
        payloadLabel.Text = kind switch
        {
            AutomationKind.RconCommand => "Comando RCON personalizado:",
            AutomationKind.RconSayMessage => "Mensagem say a enviar:",
            AutomationKind.RconChangeMap => "Mapa alvo (ex. de_mirage ou workshop:3070452391):",
            AutomationKind.RconExecCfg => "Ficheiro CFG (ex. server.cfg):",
            AutomationKind.CleanOldLogs => "Retenção de logs antigos (dias, ex. 14):",
            _ => "Parâmetro:"
        };
        if (kind == AutomationKind.CleanOldLogs && string.IsNullOrWhiteSpace(payloadBox.Text))
            payloadBox.Text = "14";

        updateOptionsPanel.Visibility = kind == AutomationKind.UpdateCs2Base ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var kind = SelectedKind;
            var mode = SelectedScheduleMode;
            TimeOnly? timeOfDay = null;
            if (mode == ScheduleMode.DailyTime)
            {
                if (!TimeOnly.TryParseExact(timeBox.Text.Trim(), "HH:mm", out var parsedTime))
                    throw new ArgumentException("Indique uma hora válida no formato HH:mm (ex. 06:00).");
                timeOfDay = parsedTime;
            }

            int interval = 60;
            if (mode == ScheduleMode.Interval)
            {
                if (!int.TryParse(intervalBox.Text.Trim(), out interval) || interval < 1 || interval > 525600)
                    throw new ArgumentException("O intervalo deve estar entre 1 e 525600 minutos.");
            }

            int warnSeconds = 30;
            if (kind == AutomationKind.UpdateCs2Base &&
                (!int.TryParse(warnSecondsBox.Text.Trim(), out warnSeconds) || warnSeconds < 0 || warnSeconds > 300))
            {
                throw new ArgumentException("O aviso RCON deve estar entre 0 e 300 segundos.");
            }

            var selectedDays = dayChecks
                .Where(c => c.IsChecked == true)
                .Select(c => (DayOfWeek)c.Tag!)
                .ToArray();

            var scope = SelectedScope;
            var targetIds = scope == AutomationTargetScope.SpecificInstances
                ? instanceItems.Where(i => i.IsChecked).Select(i => i.Id).ToArray()
                : Array.Empty<string>();

            if (scope == AutomationTargetScope.SpecificInstances && targetIds.Length == 0)
                throw new ArgumentException("Selecione pelo menos uma instância específica ou mude o alvo para 'Base partilhada / Todas'.");

            var candidate = new AutomationTaskDefinition(
                existing?.Id ?? "",
                nameBox.Text.Trim(),
                kind,
                enabledCheck.IsChecked == true,
                mode,
                timeOfDay,
                selectedDays,
                interval,
                scope,
                targetIds,
                (missedPolicyCombo.SelectedItem as ComboBoxItem)?.Tag is MissedTaskPolicy mp ? mp : MissedTaskPolicy.Ignore,
                kind == AutomationKind.UpdateCs2Base && allowAutoInstallCheck.IsChecked == true,
                kind == AutomationKind.UpdateCs2Base ? warnSeconds : 0,
                kind != AutomationKind.UpdateCs2Base || delayPlayersCheck.IsChecked == true,
                string.IsNullOrWhiteSpace(payloadBox.Text) ? null : payloadBox.Text.Trim(),
                existing?.LastRunUtc,
                existing?.NextRunUtc,
                existing?.LastStatus,
                existing?.LastMessage);

            AutomationSchedulerService.ValidateTaskDefinition(candidate);
            Result = candidate;
            DialogResult = true;
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, "Dados inválidos", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
