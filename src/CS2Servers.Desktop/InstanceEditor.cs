using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using CS2Servers.Core.Catalog;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop;

public sealed class InstanceEditor : Window
{
    private static readonly Brush DarkBg = FrozenBrush(0x0B, 0x10, 0x18);
    private static readonly Brush InputBg = FrozenBrush(0x0E, 0x16, 0x22);
    private static readonly Brush BorderLine = FrozenBrush(0x26, 0x33, 0x44);
    private static readonly Brush TextPrimary = FrozenBrush(0xF1, 0xF5, 0xF9);

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public JsonObject Result { get; private set; }
    public InstanceEditor(JsonObject draft, bool editing, Func<JsonObject, Task> commit)
    {
        Result = draft;
        Title = editing ? "Editar instância" : "Criar instância";
        Width = 560; Height = 520; MinWidth = 390; MinHeight = 320; MaxHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Res("BgPrimary", DarkBg);
        Foreground = Res("TextPrimary", TextPrimary);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        UseLayoutRounding = true;
        ModalWindowHelper.ApplyStandardModalBehavior(this);
        var root = new DockPanel { Margin = new Thickness(18) };
        Content = root;
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var cancel = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(15,8,15,8) };
        var save = new Button { Content = "Guardar", Padding = new Thickness(15,8,15,8), Margin = new Thickness(8,0,0,0) };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
            save.Style = primaryStyle;
        footer.Children.Add(cancel); footer.Children.Add(save);
        var fields = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0,0,0,12) });
        var inputs = new Dictionary<string, TextBox>();
        var config = (JsonObject)draft["config"]!;
        foreach (var (key, label) in new[] {
            ("id","ID estável"), ("name","Nome no painel"), ("hostname","Nome do servidor"),
            ("map","Mapa"), ("gameMode","Modo · casual, competitive, wingman, deathmatch ou retakes"),
            ("port","Porta · 1–65535"), ("maxPlayers","Lotação · 1–64"),
            ("tickrate","Tickrate · 1–1000"), ("workshopAddonIds","IDs Workshop separados por vírgulas"),
            ("customOptions","Opções adicionais")
        })
        {
            fields.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,6,0,3), Foreground = TextPrimary });
            var value = key is "id" or "name" ? draft[key] : config[key];
            string text = key == "workshopAddonIds" && value is JsonArray array
                ? string.Join(",", array.Select(x => x!.GetValue<string>())) : value?.ToString() ?? "";
            var box = new TextBox
            {
                Text = text, Padding = new Thickness(6), IsReadOnly = key == "id" && editing,
                AcceptsReturn = key == "customOptions", MinHeight = key == "customOptions" ? 65 : 28,
                Background = InputBg, Foreground = Brushes.White, CaretBrush = Brushes.White, BorderBrush = BorderLine
            };
            AutomationProperties.SetAutomationId(box, key);
            fields.Children.Add(box); inputs.Add(key, box);
        }
        fields.Children.Add(new TextBlock { Text = "Palavra-passe", Margin = new Thickness(0,6,0,3), Foreground = TextPrimary });
        var password = new PasswordBox
        {
            Password = config["password"]?.GetValue<string>() ?? "", Padding = new Thickness(6), MaxLength = 256,
            Background = InputBg, Foreground = Brushes.White, CaretBrush = Brushes.White, BorderBrush = BorderLine
        };
        fields.Children.Add(password);
        var auto = new CheckBox { Content = "Arranque automático (configuração guardada)", IsChecked = config["startAutomatically"]?.GetValue<bool>() == true, Margin = new Thickness(0,10,0,5), Foreground = TextPrimary };
        var force = new CheckBox { Content = "Forçar download Workshop (configuração guardada)", IsChecked = config["workshopForceDownload"]?.GetValue<bool>() == true, Foreground = TextPrimary };
        fields.Children.Add(auto); fields.Children.Add(force);
        bool saving = false;
        Closing += (_, args) => { if (saving) args.Cancel = true; };
        save.Click += async (_, _) =>
        {
            try
            {
                var result = (JsonObject)draft.DeepClone();
                var target = (JsonObject)result["config"]!;
                foreach (var (key, box) in inputs)
                {
                    if (key is "id" or "name") result[key] = box.Text.Trim();
                    else if (key is "port" or "maxPlayers" or "tickrate")
                    {
                        if (!int.TryParse(box.Text, out int number)) throw new InvalidOperationException($"{key} deve ser um inteiro.");
                        target[key] = number;
                    }
                    else target[key] = box.Text;
                }
                if (string.IsNullOrWhiteSpace(inputs["name"].Text)) throw new InvalidOperationException("Indique o nome.");
                foreach (string key in new[] { "hostname", "map" })
                    if (inputs[key].Text.Length > 128 || inputs[key].Text.Any(c => c is '\r' or '\n' or '\0'))
                        throw new InvalidOperationException($"{key} admite até 128 caracteres numa linha.");
                target["password"] = password.Password;
                target["startAutomatically"] = auto.IsChecked == true;
                target["workshopForceDownload"] = force.IsChecked == true;
                Result = ProfileStore.Normalize(result, 0);
                saving = true;
                root.IsEnabled = false;
                await commit(Result);
                saving = false;
                DialogResult = true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
            { MessageBox.Show(this, ex.Message, "Verifique a configuração"); }
            finally { saving = false; root.IsEnabled = true; }
        };
    }
}
