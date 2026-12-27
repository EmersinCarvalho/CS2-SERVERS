using System.Globalization;
using System.Text;

namespace CS2Servers.Desktop.Navigation;

public enum SettingsSectionId
{
    General,
    OperationProfiles,
    StartupWorker,
    Updates,
    Maintenance,
    Backups,
    Alerts,
    Security,
    Interface,
    Diagnostics
}

public sealed record SettingsSectionMeta(
    SettingsSectionId Id,
    string Title,
    string Subtitle,
    string IconGlyph,
    string AutomationId);

public sealed record SettingsSearchEntry(
    SettingsSectionId Section,
    string SectionTitle,
    string OptionTitle,
    string Description,
    string Keywords);

public static class SettingsSearchCatalog
{
    public static IReadOnlyList<SettingsSectionMeta> Sections { get; } =
    [
        new(SettingsSectionId.General, "Geral", "Perfil V2, catálogo, Base CS2, diretórios e identidade da aplicação.", "\uE713", "SettingsNavGeneral"),
        new(SettingsSectionId.OperationProfiles, "Perfis de operação", "Escolha entre Manual, Semiautomático e Automático e defina regras por instância.", "\uE77B", "SettingsNavProfiles"),
        new(SettingsSectionId.StartupWorker, "Arranque e Worker", "Estado do Worker independente e preferências de arranque automático.", "\uE7E8", "SettingsNavStartup"),
        new(SettingsSectionId.Updates, "Atualizações", "Atualizador seguro do próprio gestor e matriz central dos 8 componentes.", "\uE895", "SettingsNavUpdates"),
        new(SettingsSectionId.Maintenance, "Manutenção", "Janela horária global, dias permitidos, avisos RCON e recuperação automática.", "\uE90F", "SettingsNavMaintenance"),
        new(SettingsSectionId.Backups, "Backups", "Armazenamento, retenção, importação de cópias e recuperação de perfis.", "\uE74E", "SettingsNavBackups"),
        new(SettingsSectionId.Alerts, "Alertas", "Retenção de notificações, contadores e alertas externos Discord Webhook.", "\uEA8F", "SettingsNavAlerts"),
        new(SettingsSectionId.Security, "Segurança", "Proteção DPAPI, verificação HTTPS/anti-SSRF e integridade de pacotes.", "\uE72E", "SettingsNavSecurity"),
        new(SettingsSectionId.Interface, "Interface", "Preferências visuais, visibilidade de painéis e reposição do layout.", "\uE790", "SettingsNavInterface"),
        new(SettingsSectionId.Diagnostics, "Diagnóstico", "Detalhes técnicos do Worker (PID, IPC, métricas), serviços e relatório sanitizado.", "\uE9D9", "SettingsNavDiagnostics")
    ];

    public static IReadOnlyList<SettingsSearchEntry> Entries { get; } =
    [
        new(SettingsSectionId.General, "Geral", "Perfil V2 e catálogo externo", "Abrir perfil persistente V2, catálogo JSON externo ou modo demonstração.", "perfil catalogo json demonstracao origem"),
        new(SettingsSectionId.General, "Geral", "Base CS2 e SteamCMD", "Caminho da base partilhada do CS2 e diretório de perfis/credenciais DPAPI.", "base cs2 steamcmd diretorio caminho pasta instalacao"),
        new(SettingsSectionId.General, "Geral", "Sobre e assistente inicial", "Versão da aplicação CS2 Servers V2 e assistente de primeira execução.", "sobre versao identidade assistente inicial about"),

        new(SettingsSectionId.OperationProfiles, "Perfis de operação", "Manual / Semiautomático / Automático", "Cartões selecionáveis de nível de autonomia com pré-visualização antes de guardar.", "perfil manual semiautomatico automatico autonomia pausa retomar confirmar"),
        new(SettingsSectionId.OperationProfiles, "Perfis de operação", "Regras por instância", "Arranque automático, janela própria, política de jogadores e notificação de falhas por servidor.", "instancia servidor arranque janela jogadores notificar"),

        new(SettingsSectionId.StartupWorker, "Arranque e Worker", "Estado e ciclo do Worker", "Iniciar, reiniciar ou parar o Worker independente e abrir logs.", "worker iniciar reiniciar parar logs estado"),
        new(SettingsSectionId.StartupWorker, "Arranque e Worker", "Iniciar com o Windows", "Registo HKCU Run na sessão atual sem privilégios de administrador.", "windows logon hkcu autostart arranque automatico"),
        new(SettingsSectionId.StartupWorker, "Arranque e Worker", "Preferências do Worker", "Continuar após fechar UI, recuperação automática, restaurar servidores e reconexão IPC.", "fechar interface recuperar restaurar reconectar ipc"),

        new(SettingsSectionId.Updates, "Atualizações", "Atualizador seguro do gestor", "Canal estável/preview, política manual/notificar/automática e intervalo de verificação.", "gestor updater canal estavel preview intervalo quarentena rollback"),
        new(SettingsSectionId.Updates, "Atualizações", "Matriz de componentes (8)", "Estado unificado da Base CS2, SteamCMD, frameworks, plugins, Workshop e gestor.", "componentes metamod css cs2fixes plugins workshop"),

        new(SettingsSectionId.Maintenance, "Manutenção", "Janela horária e dias permitidos", "Dias da semana, hora de início/fim, fuso horário e adiamento máximo.", "manutencao janela horario fuso dia adiamento"),
        new(SettingsSectionId.Maintenance, "Manutenção", "Avisos RCON e política de jogadores", "Marcos de aviso in-game, modelo de mensagem RCON e comportamento com jogadores ativos.", "rcon aviso jogadores esvaziar mensagem"),
        new(SettingsSectionId.Maintenance, "Manutenção", "Recuperação automática e Circuit Breaker", "Acesso à configuração de reinício progressivo e proteção anti-loop em Automatizações.", "recuperacao circuit breaker automatizacoes crash"),

        new(SettingsSectionId.Backups, "Backups", "Armazenamento e retenção", "Acesso ao módulo Backups e Recuperação e resumo da política de retenção.", "backup retencao copia recuperacao sha256"),
        new(SettingsSectionId.Backups, "Backups", "Importar cópia / Recuperar perfil", "Importar ou recuperar backups de perfis V2 diretamente.", "importar copia recuperar perfil restaurar"),

        new(SettingsSectionId.Alerts, "Alertas", "Notificações e retenção", "Máximo de notificações retidas, dias de retenção e contador no cabeçalho.", "notificacoes retencao dias contador cabecalho"),
        new(SettingsSectionId.Alerts, "Alertas", "Discord Webhook (Alertas externos)", "Ativar alertas externos, URL webhook protegido por DPAPI, filtros e botão de teste.", "discord webhook alertas externos testar intervalo criticos rollback"),

        new(SettingsSectionId.Security, "Segurança", "DPAPI, HTTPS e integridade", "Auditoria de proteção DPAPI CurrentUser, anti-SSRF, anti-path traversal e SHA-256.", "seguranca dpapi https ssrf tokens credenciais sha256"),

        new(SettingsSectionId.Interface, "Interface", "Layout e painéis", "Alternar menu lateral esquerdo, alternar painel direito global e repor layout predefinido.", "interface layout sidebar painel direito repor"),

        new(SettingsSectionId.Diagnostics, "Diagnóstico", "Detalhes técnicos do Worker", "Versão, PID, conta Windows, tempo ativo, CPU/RAM, latência IPC e serviços internos.", "pid ipc cpu ram uptime servicos watchdog worker"),
        new(SettingsSectionId.Diagnostics, "Diagnóstico", "Relatório central sanitizado", "Atualizar, copiar ou exportar relatório técnico sem credenciais nem diagnósticos do catálogo.", "diagnostico relatorio copiar exportar sanitizado catalogo")
    ];

    public static SettingsSectionMeta GetSection(SettingsSectionId id) =>
        Sections.First(s => s.Id == id);

    public static IReadOnlyList<SettingsSearchEntry> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        string needle = Normalize(query);
        return Entries
            .Where(e =>
                Normalize(e.OptionTitle).Contains(needle, StringComparison.Ordinal) ||
                Normalize(e.SectionTitle).Contains(needle, StringComparison.Ordinal) ||
                Normalize(e.Description).Contains(needle, StringComparison.Ordinal) ||
                Normalize(e.Keywords).Contains(needle, StringComparison.Ordinal))
            .ToArray();
    }

    private static string Normalize(string input)
    {
        string formD = input.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString();
    }
}
