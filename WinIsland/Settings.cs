using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinIsland;

public enum AppLanguage { Portuguese, English }

/// <summary>How the island expands: on hover (legacy) or on click.</summary>
public enum ExpandMode { Click, Hover }

/// <summary>Categories of system alert that can be silenced individually.</summary>
public enum AlertKind { Volume, Brightness, Battery, Connection }

/// <summary>A single checklist entry, persisted with the rest of the settings.</summary>
public sealed class TaskItem
{
    public string Text { get; set; } = "";
    public bool Done { get; set; }

    /// <summary>Optional delivery/due moment (local time). Null means "no date".</summary>
    public DateTime? DueAt { get; set; }

    /// <summary>
    /// Whether <see cref="DueAt"/> carries a meaningful time of day. When false the
    /// task is due "sometime that day" and only the date is shown.
    /// </summary>
    public bool HasTime { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>True when the task has a due moment already in the past and isn't done.</summary>
    [JsonIgnore]
    public bool IsOverdue =>
        !Done && DueAt is { } d && (HasTime ? d < DateTime.Now : d.Date < DateTime.Today);
}

/// <summary>Where the island anchors horizontally on the primary screen.</summary>
public enum IslandSide { Left, Center, Right }

/// <summary>Attached hangs from the top screen edge like a notch; Floating is a free pill.</summary>
public enum IslandStyle { Attached, Floating }

/// <summary>
/// User-tweakable settings, persisted as JSON under %AppData%\WinIsland. Loading
/// and saving never throw: failures fall back to defaults so the app always runs.
/// </summary>
public sealed class AppSettings
{
    public IslandSide Position { get; set; } = IslandSide.Center;
    public IslandStyle Style { get; set; } = IslandStyle.Attached;
    public AppLanguage Language { get; set; } = AppLanguage.Portuguese;
    public ExpandMode ExpandMode { get; set; } = ExpandMode.Click;
    public bool StartWithWindows { get; set; } = false;

    // Alert toggles — each can be silenced individually.
    public bool AlertVolume { get; set; } = true;
    public bool AlertBrightness { get; set; } = true;
    public bool AlertBattery { get; set; } = true;
    public bool AlertConnection { get; set; } = true;

    /// <summary>Theme accent (ARGB). Drives chips, music progress and accent text.</summary>
    public int AccentArgb { get; set; } = unchecked((int)0xFF0A84FF);

    /// <summary>Tint the island with the dominant color of the current album art.</summary>
    public bool UseArtColor { get; set; } = true;

    /// <summary>Persist the clipboard history to disk (off = memory only).</summary>
    public bool ClipboardPersist { get; set; } = false;

    /// <summary>Secret iCal (.ics) address of the user's calendar. Empty = not configured.</summary>
    public string CalendarUrl { get; set; } = "";

    /// <summary>Show an island alert shortly before calendar events start.</summary>
    public bool CalendarReminders { get; set; } = true;

    /// <summary>
    /// Schema version, used to migrate older settings files. Defaults to 0 so a
    /// file written before versioning existed (no property) reads as version 0.
    /// </summary>
    public int SettingsVersion { get; set; }

    [JsonIgnore]
    public const int CurrentVersion = 2;

    /// <summary>
    /// Which toggleable tabs show in the nav, in display order. Settings is
    /// always shown (so the user can never lock themselves out) and is not
    /// listed here.
    /// </summary>
    public List<ViewKind> EnabledTabs { get; set; } = new()
    {
        ViewKind.Music, ViewKind.Timer, ViewKind.Tasks, ViewKind.Agenda,
        ViewKind.Monitor, ViewKind.Clipboard, ViewKind.Camera,
    };

    /// <summary>Checklist items shown in the Tasks tab.</summary>
    public List<TaskItem> Tasks { get; set; } = new();

    /// <summary>Palette offered in the settings color picker.</summary>
    [JsonIgnore]
    public static readonly int[] AccentPalette =
    {
        unchecked((int)0xFF0A84FF), // blue
        unchecked((int)0xFFBF5AF2), // purple
        unchecked((int)0xFFFF375F), // pink
        unchecked((int)0xFFFF9F0A), // orange
        unchecked((int)0xFF30D158), // green
        unchecked((int)0xFF64D2FF), // teal
    };

    /// <summary>Tabs that the user is allowed to toggle, in display order.</summary>
    [JsonIgnore]
    public static readonly ViewKind[] ToggleableTabs =
    {
        ViewKind.Music, ViewKind.Timer, ViewKind.Tasks, ViewKind.Agenda,
        ViewKind.Monitor, ViewKind.Clipboard, ViewKind.Camera,
    };

    [JsonIgnore]
    private static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinIsland");

    [JsonIgnore]
    private static string FilePath => Path.Combine(Dir, "settings.json");

    /// <summary>False on the very first launch (no settings file yet).</summary>
    [JsonIgnore]
    public static bool LoadedFromDisk { get; private set; }

    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                LoadedFromDisk = true;
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Opts);
                if (s != null) { s.Migrate(); return s; }
            }
        }
        catch { /* fall back to defaults */ }
        return new AppSettings { SettingsVersion = CurrentVersion };
    }

    /// <summary>
    /// Upgrades a settings file written by an older version. Files without a
    /// SettingsVersion deserialize it as 0 because the property is absent.
    /// </summary>
    private void Migrate()
    {
        if (SettingsVersion >= CurrentVersion) return;
        if (SettingsVersion < 2)
        {
            // v2 added the Agenda, Monitor and Clipboard tabs: show them once.
            foreach (var v in new[] { ViewKind.Agenda, ViewKind.Monitor, ViewKind.Clipboard })
                if (!EnabledTabs.Contains(v)) EnabledTabs.Add(v);
            EnabledTabs.Sort((x, y) =>
                Array.IndexOf(ToggleableTabs, x).CompareTo(Array.IndexOf(ToggleableTabs, y)));
        }
        SettingsVersion = CurrentVersion;
        Save();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts));
        }
        catch { /* non-fatal */ }
    }
}

/// <summary>
/// Tiny string localization. <see cref="Lang"/> is read on the render thread and
/// changed from the UI thread; T() returns the key itself for unknown entries.
/// </summary>
public static class Loc
{
    public static volatile AppLanguage Lang = AppLanguage.Portuguese;

    public static string T(string key)
    {
        var map = Lang == AppLanguage.English ? En : Pt;
        return map.TryGetValue(key, out var v) ? v : key;
    }

    private static readonly Dictionary<string, string> Pt = new()
    {
        ["tab.music"] = "Música",
        ["tab.timer"] = "Timer",
        ["tab.camera"] = "Câmera",
        ["tab.tasks"] = "Tarefas",
        ["tab.settings"] = "Ajustes",
        ["tab.agenda"] = "Agenda",
        ["tab.monitor"] = "Sistema",
        ["tab.clipboard"] = "Copiados",
        ["section.appearance"] = "Aparência",
        ["section.behavior"] = "Comportamento",
        ["section.tabs"] = "Abas visíveis",
        ["section.alerts"] = "Alertas do sistema",
        ["section.calendar"] = "Calendário",
        ["section.clipboard"] = "Área de transferência",
        ["settings.artcolor"] = "Cor da capa do álbum",
        ["settings.clippersist"] = "Salvar histórico no disco",
        ["settings.cal.connected"] = "Google Agenda conectado",
        ["settings.cal.paste"] = "Colar link iCal copiado",
        ["settings.cal.remove"] = "Desconectar",
        ["settings.cal.reminders"] = "Lembrete 10 min antes",
        ["settings.cal.help"] = "Google Agenda › Configurações › Endereço secreto no formato iCal",
        ["settings.cal.invalid"] = "Copie um link .ics válido primeiro",
        ["settings.cal.saved"] = "Calendário conectado",
        ["monitor.cpu"] = "CPU",
        ["monitor.ram"] = "Memória",
        ["monitor.net"] = "Rede",
        ["clip.empty"] = "Copie um texto para ele aparecer aqui",
        ["clip.clear"] = "Limpar",
        ["clip.copied"] = "Copiado",
        ["clip.memory"] = "Só na memória",
        ["clip.disk"] = "Salvo no disco",
        ["agenda.notconfigured"] = "Conecte seu Google Agenda em Ajustes",
        ["agenda.loading"] = "Sincronizando…",
        ["agenda.error"] = "Não foi possível carregar o calendário",
        ["agenda.empty"] = "Nenhum evento nos próximos dias",
        ["agenda.now"] = "Agora",
        ["agenda.allday"] = "Dia todo",
        ["agenda.in"] = "em {0}",
        ["agenda.reminder"] = "Começa em {0} min",
        ["agenda.starting"] = "Começando agora",
        ["ago.now"] = "agora",
        ["ago.min"] = "há {0} min",
        ["ago.hour"] = "há {0} h",
        ["ago.day"] = "há {0} d",
        ["music.nothing"] = "Nada tocando agora",
        ["music.hint"] = "Toque algo no Spotify, YouTube ou outro app",
        ["timer.start"] = "Iniciar",
        ["timer.pause"] = "Pausar",
        ["timer.reset"] = "Resetar",
        ["timer.cancel"] = "Cancelar",
        ["timer.resume"] = "Retomar",
        ["timer.paused"] = "Pausado",
        ["tasks.none"] = "Nenhuma tarefa",
        ["tasks.edit"] = "Editar tarefa",
        ["monitor.cores"] = "{0} núcleos",
        ["monitor.ramof"] = "{0} de {1} GB",
        ["footer.style"] = "No estilo colado, a ilha sai da borda superior da tela como um notch.",
        ["footer.clipboard"] = "Conteúdo marcado como privado por gerenciadores de senha nunca é guardado.",
        ["timer.done"] = "concluído",
        ["timer.timeup"] = "Tempo esgotado",
        ["preset.Foco"] = "Foco",
        ["preset.Pausa"] = "Pausa",
        ["preset.Longa"] = "Longa",
        ["camera.starting"] = "Iniciando câmera…",
        ["settings.position"] = "Posição na tela",
        ["settings.style"] = "Estilo",
        ["style.Attached"] = "Colado",
        ["style.Floating"] = "Flutuante",
        ["settings.language"] = "Idioma",
        ["settings.accent"] = "Cor de destaque",
        ["settings.tabs"] = "Abas visíveis",
        ["settings.testnotif"] = "Testar notificação",
        ["settings.expandmode"] = "Expandir ao",
        ["settings.startup"] = "Iniciar com o Windows",
        ["settings.alerts"] = "Alertas ativos",
        ["expandmode.Click"] = "Clique",
        ["expandmode.Hover"] = "Hover",
        ["common.on"] = "Ligado",
        ["common.off"] = "Desligado",
        ["alert.volume"] = "Volume",
        ["alert.brightness"] = "Brilho",
        ["alert.battery"] = "Bateria",
        ["alert.connection"] = "Conexão",
        ["pin.toast.on"] = "Modo fixo",
        ["pin.toast.off"] = "Modo fixo desativado",
        ["hud.volume"] = "Volume",
        ["hud.brightness"] = "Brilho",
        ["hud.muted"] = "Mudo",
        ["battery.charging"] = "Carregando",
        ["battery.low"] = "Bateria fraca",
        ["battery.critical"] = "Bateria crítica",
        ["battery.full"] = "Carregamento completo",
        ["battery.unplugged"] = "Desconectado da tomada",
        ["wifi.connected"] = "Wi-Fi conectado",
        ["wifi.disconnected"] = "Wi-Fi desconectado",
        ["bt.connected"] = "Conectado",
        ["bt.disconnected"] = "Desconectado",
        ["test.title"] = "Notificação de teste",
        ["test.subtitle"] = "É assim que aparece na ilha",
        ["tasks.empty"] = "Toque em + para adicionar uma tarefa",
        ["tasks.new"] = "Nova tarefa",
        ["tasks.placeholder"] = "Escreva a tarefa…",
        ["tasks.date"] = "Data",
        ["tasks.time"] = "Hora",
        ["tasks.today"] = "Hoje",
        ["tasks.tomorrow"] = "Amanhã",
        ["tasks.nodate"] = "Sem data",
        ["tasks.addtime"] = "+ horário",
        ["tasks.save"] = "Salvar",
        ["tasks.cancel"] = "Cancelar",
        ["tasks.overdue"] = "Atrasada",
        ["date.today"] = "Hoje",
        ["date.tomorrow"] = "Amanhã",
        ["date.yesterday"] = "Ontem",
        ["pos.Left"] = "Esquerda",
        ["pos.Center"] = "Centro",
        ["pos.Right"] = "Direita",
        ["tray.exit"] = "Sair",
        ["tray.checkupdate"] = "Verificar atualizações",
        ["tray.installupdate"] = "Instalar atualização {0}",
        ["update.available.title"] = "Atualização disponível",
        ["update.available.sub"] = "Versão {0} — instale em Ajustes ou pelo ícone da bandeja",
        ["update.checking"] = "Procurando atualizações…",
        ["update.uptodate"] = "Você já está na versão mais recente",
        ["update.downloading"] = "Baixando atualização…",
        ["update.failed"] = "Falha ao atualizar",
        ["update.ready"] = "Instalando atualização {0}…",
        ["section.updates"] = "Atualizações",
        ["update.version"] = "Versão atual",
        ["update.install"] = "Instalar versão {0}",
        ["update.downloadingpct"] = "Baixando… {0}%",
        ["update.retry"] = "Tentar novamente",
        ["update.uptodate.short"] = "Atualizado",
        ["footer.updates"] = "O WinIsland procura novas versões no GitHub ao iniciar e a cada 6 horas. A instalação só acontece quando você pede.",
    };

    private static readonly Dictionary<string, string> En = new()
    {
        ["tab.music"] = "Music",
        ["tab.timer"] = "Timer",
        ["tab.camera"] = "Camera",
        ["tab.tasks"] = "Tasks",
        ["tab.settings"] = "Settings",
        ["tab.agenda"] = "Agenda",
        ["tab.monitor"] = "System",
        ["tab.clipboard"] = "Clipboard",
        ["section.appearance"] = "Appearance",
        ["section.behavior"] = "Behavior",
        ["section.tabs"] = "Visible tabs",
        ["section.alerts"] = "System alerts",
        ["section.calendar"] = "Calendar",
        ["section.clipboard"] = "Clipboard",
        ["settings.artcolor"] = "Album art color",
        ["settings.clippersist"] = "Save history to disk",
        ["settings.cal.connected"] = "Google Calendar connected",
        ["settings.cal.paste"] = "Paste copied iCal link",
        ["settings.cal.remove"] = "Disconnect",
        ["settings.cal.reminders"] = "Remind 10 min before",
        ["settings.cal.help"] = "Google Calendar › Settings › Secret address in iCal format",
        ["settings.cal.invalid"] = "Copy a valid .ics link first",
        ["settings.cal.saved"] = "Calendar connected",
        ["monitor.cpu"] = "CPU",
        ["monitor.ram"] = "Memory",
        ["monitor.net"] = "Network",
        ["clip.empty"] = "Copy some text and it shows up here",
        ["clip.clear"] = "Clear",
        ["clip.copied"] = "Copied",
        ["clip.memory"] = "Memory only",
        ["clip.disk"] = "Saved to disk",
        ["agenda.notconfigured"] = "Connect your Google Calendar in Settings",
        ["agenda.loading"] = "Syncing…",
        ["agenda.error"] = "Couldn't load the calendar",
        ["agenda.empty"] = "No events in the next few days",
        ["agenda.now"] = "Now",
        ["agenda.allday"] = "All day",
        ["agenda.in"] = "in {0}",
        ["agenda.reminder"] = "Starts in {0} min",
        ["agenda.starting"] = "Starting now",
        ["ago.now"] = "now",
        ["ago.min"] = "{0} min ago",
        ["ago.hour"] = "{0} h ago",
        ["ago.day"] = "{0} d ago",
        ["music.nothing"] = "Nothing playing",
        ["music.hint"] = "Play something in Spotify, YouTube or any app",
        ["timer.start"] = "Start",
        ["timer.pause"] = "Pause",
        ["timer.reset"] = "Reset",
        ["timer.cancel"] = "Cancel",
        ["timer.resume"] = "Resume",
        ["timer.paused"] = "Paused",
        ["tasks.none"] = "No tasks",
        ["tasks.edit"] = "Edit task",
        ["monitor.cores"] = "{0} cores",
        ["monitor.ramof"] = "{0} of {1} GB",
        ["footer.style"] = "Attached style makes the island hang from the top edge of the screen, like a notch.",
        ["footer.clipboard"] = "Content that password managers mark as private is never stored.",
        ["timer.done"] = "done",
        ["timer.timeup"] = "Time's up",
        ["preset.Foco"] = "Focus",
        ["preset.Pausa"] = "Break",
        ["preset.Longa"] = "Long",
        ["camera.starting"] = "Starting camera…",
        ["settings.position"] = "Screen position",
        ["settings.style"] = "Style",
        ["style.Attached"] = "Attached",
        ["style.Floating"] = "Floating",
        ["settings.language"] = "Language",
        ["settings.accent"] = "Accent color",
        ["settings.tabs"] = "Visible tabs",
        ["settings.testnotif"] = "Test notification",
        ["settings.expandmode"] = "Expand on",
        ["settings.startup"] = "Start with Windows",
        ["settings.alerts"] = "Active alerts",
        ["expandmode.Click"] = "Click",
        ["expandmode.Hover"] = "Hover",
        ["common.on"] = "On",
        ["common.off"] = "Off",
        ["alert.volume"] = "Volume",
        ["alert.brightness"] = "Brightness",
        ["alert.battery"] = "Battery",
        ["alert.connection"] = "Connection",
        ["pin.toast.on"] = "Pinned",
        ["pin.toast.off"] = "Unpinned",
        ["hud.volume"] = "Volume",
        ["hud.brightness"] = "Brightness",
        ["hud.muted"] = "Muted",
        ["battery.charging"] = "Charging",
        ["battery.low"] = "Low battery",
        ["battery.critical"] = "Critical battery",
        ["battery.full"] = "Fully charged",
        ["battery.unplugged"] = "Unplugged",
        ["wifi.connected"] = "Wi-Fi connected",
        ["wifi.disconnected"] = "Wi-Fi disconnected",
        ["bt.connected"] = "Connected",
        ["bt.disconnected"] = "Disconnected",
        ["test.title"] = "Test notification",
        ["test.subtitle"] = "This is how it shows on the island",
        ["tasks.empty"] = "Tap + to add a task",
        ["tasks.new"] = "New task",
        ["tasks.placeholder"] = "Write the task…",
        ["tasks.date"] = "Date",
        ["tasks.time"] = "Time",
        ["tasks.today"] = "Today",
        ["tasks.tomorrow"] = "Tomorrow",
        ["tasks.nodate"] = "No date",
        ["tasks.addtime"] = "+ time",
        ["tasks.save"] = "Save",
        ["tasks.cancel"] = "Cancel",
        ["tasks.overdue"] = "Overdue",
        ["date.today"] = "Today",
        ["date.tomorrow"] = "Tomorrow",
        ["date.yesterday"] = "Yesterday",
        ["pos.Left"] = "Left",
        ["pos.Center"] = "Center",
        ["pos.Right"] = "Right",
        ["tray.exit"] = "Exit",
        ["tray.checkupdate"] = "Check for updates",
        ["tray.installupdate"] = "Install update {0}",
        ["update.available.title"] = "Update available",
        ["update.available.sub"] = "Version {0} — install it in Settings or from the tray icon",
        ["update.checking"] = "Checking for updates…",
        ["update.uptodate"] = "You're on the latest version",
        ["update.downloading"] = "Downloading update…",
        ["update.failed"] = "Update failed",
        ["update.ready"] = "Installing update {0}…",
        ["section.updates"] = "Updates",
        ["update.version"] = "Current version",
        ["update.install"] = "Install version {0}",
        ["update.downloadingpct"] = "Downloading… {0}%",
        ["update.retry"] = "Try again",
        ["update.uptodate.short"] = "Up to date",
        ["footer.updates"] = "WinIsland checks GitHub for new versions at launch and every 6 hours. It only installs when you ask.",
    };
}
