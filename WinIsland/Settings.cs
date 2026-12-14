using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinIsland;

public enum AppLanguage { Portuguese, English }

/// <summary>How the island expands: on hover (legacy) or on click.</summary>
public enum ExpandMode { Click, Hover }

/// <summary>Categories of system alert that can be silenced individually.</summary>
public enum AlertKind { Volume, Brightness, Battery, Connection, Mic, Download }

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

    /// <summary>Shrink the closed island to a thin bar while a window sits under it.</summary>
    public bool ShrinkOverWindows { get; set; } = true;

    // ---- AI assistant ----
    public WinIsland.Services.AiProvider AiProvider { get; set; } = WinIsland.Services.AiProvider.Claude;
    /// <summary>
    /// Account pools of every service (CLI profiles and API endpoints). Replaced
    /// wholesale when accounts are added or removed, so readers never see it change.
    /// </summary>
    public List<WinIsland.Services.AiAccount> AiAccounts { get; set; } = new();
    /// <summary>Account in use per service (service name → account id).</summary>
    public Dictionary<string, string> AiActive { get; set; } = new();
    /// <summary>Model per CLI/ACP service (service name → model; empty = the agent's default).</summary>
    public Dictionary<string, string> AiServiceModels { get; set; } = new();
    /// <summary>Command line of the custom ACP agent, e.g. "goose acp".</summary>
    public string AiAcpCommand { get; set; } = "";
    /// <summary>Move to the next account of the pool when one hits a limit or loses its login.</summary>
    public bool AiFailover { get; set; } = true;
    /// <summary>Global Alt+Space shortcut that opens the assistant.</summary>
    public bool AiHotkey { get; set; } = true;

    // Single-account settings of v4, moved into AiAccounts / AiServiceModels by Migrate().
    public string AiApiUrl { get; set; } = "";
    public string AiApiModel { get; set; } = "";
    public string AiApiKey { get; set; } = "";
    public string AiClaudeModel { get; set; } = "";
    public string AiCodexModel { get; set; } = "";
    public string AiApiRouteUrl { get; set; } = "";
    public string AiApiRouteBase { get; set; } = "";
    public bool AiApiRouteAnthropic { get; set; }
    public bool AiApiRouteBearer { get; set; }

    // Alert toggles — each can be silenced individually.
    public bool AlertVolume { get; set; } = true;
    public bool AlertBrightness { get; set; } = true;
    public bool AlertBattery { get; set; } = true;
    public bool AlertConnection { get; set; } = true;

    /// <summary>Orange dot + alert while an app records from the microphone.</summary>
    public bool AlertMic { get; set; } = true;

    /// <summary>Live download progress on the island and "download complete" alerts.</summary>
    public bool AlertDownload { get; set; } = true;

    /// <summary>Theme accent (ARGB). Drives chips, music progress and accent text.</summary>
    public int AccentArgb { get; set; } = unchecked((int)0xFF0A84FF);

    /// <summary>Tint the island with the dominant color of the current album art.</summary>
    public bool UseArtColor { get; set; } = true;

    /// <summary>Show the line being sung on the compact pill (when synced lyrics exist).</summary>
    public bool CompactLyrics { get; set; } = true;

    /// <summary>Lyrics switched on with the lyrics button (remembered across launches).</summary>
    public bool LyricsOpen { get; set; } = false;

    /// <summary>
    /// Media apps the user turned on/off, keyed by lowercase AppUserModelId.
    /// Apps not listed use MediaApps.DefaultAllowed (music players on, browsers off).
    /// Replaced wholesale on change (never mutated) so the media thread can read it safely.
    /// </summary>
    public Dictionary<string, bool> MediaApps { get; set; } = new();

    /// <summary>Persist the clipboard history to disk (off = memory only).</summary>
    public bool ClipboardPersist { get; set; } = false;

    /// <summary>Persist the notification history (DPAPI-encrypted) across launches.</summary>
    public bool NotificationsPersist { get; set; } = true;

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
    public const int CurrentVersion = 6;

    /// <summary>
    /// Which toggleable tabs show in the nav, in display order. Settings is
    /// always shown (so the user can never lock themselves out) and is not
    /// listed here.
    /// </summary>
    public List<ViewKind> EnabledTabs { get; set; } = new()
    {
        ViewKind.Music, ViewKind.Timer, ViewKind.Tasks, ViewKind.Agenda,
        ViewKind.Monitor, ViewKind.Clipboard, ViewKind.Notifications, ViewKind.Tray, ViewKind.Camera, ViewKind.Assistant,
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
        ViewKind.Monitor, ViewKind.Clipboard, ViewKind.Notifications, ViewKind.Tray, ViewKind.Camera, ViewKind.Assistant,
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
        }
        if (SettingsVersion < 3)
        {
            // v3 added the file tray tab.
            if (!EnabledTabs.Contains(ViewKind.Tray)) EnabledTabs.Add(ViewKind.Tray);
        }
        if (SettingsVersion < 4)
        {
            // v4 added the AI assistant tab.
            if (!EnabledTabs.Contains(ViewKind.Assistant)) EnabledTabs.Add(ViewKind.Assistant);
        }
        if (SettingsVersion < 5)
        {
            // v5 turned the single API/CLI configuration into account pools.
            if (AiApiUrl.Length > 0 || AiApiKey.Length > 0 || AiApiModel.Length > 0)
            {
                var acc = new WinIsland.Services.AiAccount
                {
                    Provider = WinIsland.Services.AiProvider.Api, ApiUrl = AiApiUrl, ApiModel = AiApiModel, Key = AiApiKey,
                    RouteUrl = AiApiRouteUrl, RouteBase = AiApiRouteBase, RouteAnthropic = AiApiRouteAnthropic, RouteBearer = AiApiRouteBearer,
                };
                AiAccounts = new List<WinIsland.Services.AiAccount>(AiAccounts) { acc };
                AiActive[nameof(WinIsland.Services.AiProvider.Api)] = acc.Id;
            }
            if (AiClaudeModel.Length > 0) AiServiceModels[nameof(WinIsland.Services.AiProvider.Claude)] = AiClaudeModel;
            if (AiCodexModel.Length > 0) AiServiceModels[nameof(WinIsland.Services.AiProvider.Codex)] = AiCodexModel;
            AiApiUrl = AiApiModel = AiApiKey = AiClaudeModel = AiCodexModel = AiApiRouteUrl = AiApiRouteBase = "";
            AiApiRouteAnthropic = AiApiRouteBearer = false;
        }
        if (SettingsVersion < 6)
        {
            // v6 added the notification history tab.
            if (!EnabledTabs.Contains(ViewKind.Notifications)) EnabledTabs.Add(ViewKind.Notifications);
        }
        EnabledTabs.Sort((x, y) =>
            Array.IndexOf(ToggleableTabs, x).CompareTo(Array.IndexOf(ToggleableTabs, y)));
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
        ["tab.notifications"] = "Notificações",
        ["notif.empty"] = "As notificações que aparecerem na ilha ficam aqui",
        ["notif.denied"] = "O Windows não liberou o acesso às notificações",
        ["section.notifications"] = "Notificações",
        ["settings.notifpersist"] = "Salvar histórico no disco",
        ["footer.notifications"] = "O histórico fica criptografado para a sua conta do Windows. Desligar apaga o arquivo. Clique numa notificação para abrir o app.",
        ["footer.tabs"] = "Desligue as abas que você não usa para a barra ficar mais limpa. Ajustes sempre aparece.",
        ["tab.tray"] = "Bandeja",
        ["tab.assistant"] = "Assistente",
        ["ai.hello"] = "Como posso ajudar?",
        ["ai.placeholder"] = "Pergunte qualquer coisa",
        ["ai.thinking"] = "Pensando",
        ["ai.copied"] = "Resposta copiada",
        ["ai.copy"] = "Copiar",
        ["ai.retry"] = "Tentar de novo",
        ["ai.new"] = "Nova conversa",
        ["ai.fromclip"] = "Da área de transferência",
        ["ai.act.summarize"] = "Resumir",
        ["ai.act.translate"] = "Traduzir",
        ["ai.act.explain"] = "Explicar",
        ["ai.prompt.summarize"] = "Resuma o texto abaixo em poucos tópicos curtos.",
        ["ai.prompt.translate"] = "Traduza o texto abaixo. Se estiver em português, traduza para o inglês; se estiver em outro idioma, traduza para o português. Responda só com a tradução.",
        ["ai.prompt.explain"] = "Explique o texto abaixo de forma simples e curta.",
        ["ai.done"] = "Resposta pronta",
        ["ai.failed"] = "O assistente falhou",
        ["ai.err.empty"] = "A resposta veio vazia.",
        ["ai.err.noclaude"] = "O Claude Code não foi encontrado neste PC. Instale com: winget install Anthropic.ClaudeCode",
        ["ai.err.nocodex"] = "O Codex não foi encontrado neste PC. Instale com: winget install OpenAI.Codex",
        ["ai.err.claudelogin"] = "O Claude Code não está conectado. Abra um terminal, rode claude e faça login.",
        ["ai.err.codexlogin"] = "O Codex não conseguiu entrar na sua conta. Abra um terminal e rode codex login.",
        ["ai.err.noapi"] = "Adicione uma conta de API com URL e modelo nos ajustes do assistente (a engrenagem ao lado do campo).",
        ["ai.err.badurl"] = "A URL da API é inválida. Use algo como https://api.openai.com/v1",
        ["ai.err.notinstalled"] = "O {0} não foi encontrado neste PC (procurei o comando {1}). Instale e tente de novo.",
        ["ai.err.nocmd"] = "Defina o comando do agente ACP nos ajustes do assistente, por exemplo: goose acp",
        ["ai.err.notfound"] = "Não achei o programa {0}. Confira o comando nos ajustes do assistente.",
        ["ai.err.acplogin"] = "O {0} pediu login nesta conta. Nos ajustes do assistente, toque em Fazer login.",
        ["ai.err.acpexit"] = "O agente fechou sem responder",
        ["ai.err.timeout"] = "o agente demorou demais para responder",
        ["ai.err.tool"] = "O agente tentou usar uma ferramenta (editar arquivos ou rodar comandos) e foi parado: aqui ele só conversa.",
        ["ai.err.refusal"] = "O modelo se recusou a responder.",
        ["ai.pool.switch"] = "Conta no limite, usando {0}",
        ["ai.settings"] = "Ajustes do assistente",
        ["ai.svc.api"] = "API compatível",
        ["ai.svc.acp"] = "Outro agente (ACP)",
        ["ai.section.service"] = "Serviço",
        ["ai.section.accounts"] = "Contas",
        ["ai.section.account"] = "Conta selecionada",
        ["ai.section.agent"] = "Agente",
        ["ai.section.options"] = "Opções",
        ["ai.api.none"] = "Nenhuma conta",
        ["ai.acc.pc"] = "Este PC",
        ["ai.acc.n"] = "Conta {0}",
        ["ai.acc.add"] = "Adicionar conta",
        ["ai.acc.name"] = "Nome",
        ["ai.acc.count"] = "{0} contas",
        ["ai.acc.login"] = "Fazer login",
        ["ai.acc.terminal"] = "Abrir terminal desta conta",
        ["ai.acc.remove"] = "Remover conta",
        ["ai.acc.confirm"] = "Toque de novo para remover",
        ["ai.acc.resting"] = "No limite até {0}",
        ["ai.acc.optional"] = "Opcional",
        ["ai.acc.apikey"] = "Chave de API",
        ["ai.acc.loginfailed"] = "Não deu para abrir o terminal",
        ["ai.cmd"] = "Comando",
        ["ai.failover"] = "Revezar contas no limite",
        ["ai.models.acpnone"] = "O agente não listou modelos. Digite o nome e aperte Enter.",
        ["footer.ai.pc"] = "Usa o login normal do {0} neste PC. Contas novas ganham um perfil próprio: toque em Fazer login para entrar nelas.",
        ["footer.ai.profile"] = "Esta conta tem um perfil separado do {0}. Toque em Fazer login para entrar (abre um terminal só desta conta).",
        ["footer.ai.key"] = " Uma chave de API, se definida, é usada no lugar do login.",
        ["footer.ai.acp"] = "Qualquer agente compatível com o Agent Client Protocol: goose acp, kimi --acp, npx @zed-industries/claude-code-acp… Ele roda numa pasta vazia, sem acesso aos seus arquivos.",
        ["footer.ai.options"] = "Quando uma conta bate o limite de uso ou perde o login antes de responder, a pergunta vai para a próxima conta do serviço e a primeira descansa por 30 minutos. Os agentes só conversam: o WinIsland recusa qualquer ferramenta que eles peçam.",
        ["section.assistant"] = "Assistente",
        ["ai.provider"] = "Usar",
        ["ai.cli.found"] = "Instalado",
        ["ai.cli.missing"] = "Não encontrado",
        ["ai.url"] = "URL",
        ["ai.model"] = "Modelo",
        ["ai.key"] = "Chave",
        ["ai.default"] = "Padrão",
        ["ai.notset"] = "Definir",
        ["ai.hotkey"] = "Atalho Alt+Espaço",
        ["ai.hotkey.hint"] = "Alt+Espaço",
        ["ai.choose"] = "Escolher",
        ["ai.route.testing"] = "Testando a URL…",
        ["ai.route.none"] = "Não achei uma rota de chat nessa URL (testei /v1/chat/completions e /v1/messages).",
        ["ai.models.loading"] = "Buscando modelos…",
        ["ai.models.count"] = "{0} modelos",
        ["ai.models.none"] = "A API não listou nenhum modelo. Digite o nome e aperte Enter.",
        ["ai.models.failed"] = "Não deu para listar os modelos",
        ["ai.models.badjson"] = "resposta inesperada do /models",
        ["ai.models.more"] = "e mais {0}: digite para filtrar",
        ["ai.hotkey.busy"] = "Atalho em uso por outro app",
        ["footer.ai.cli"] = "Usa o {0} instalado no PC, com o seu login, sem ferramentas: ele só conversa. Para trocar de conta, rode {1} no terminal.",
        ["footer.ai.api"] = "Qualquer API compatível com a da OpenAI ou da Anthropic: o WinIsland testa a URL e descobre o formato. Ex.: OpenAI, Anthropic, OpenRouter, Groq, Gemini (…/v1beta/openai) ou Ollama local (http://localhost:11434/v1). A chave fica criptografada neste PC.",
        ["ai.ok"] = "OK",
        ["tray.empty"] = "Arraste arquivos até a ilha para guardá-los aqui",
        ["tray.drop"] = "Solte para guardar na bandeja",
        ["tray.clear"] = "Limpar",
        ["tray.count"] = "{0} itens",
        ["tray.count1"] = "1 item",
        ["tray.added"] = "{0} na bandeja",
        ["tray.missing"] = "Não encontrado",
        ["tray.keep"] = "Guardar na bandeja",
        ["ls.nfiles"] = "{0} arquivos",
        ["qs.connecting"] = "Conectando ao celular…",
        ["qs.waitpin"] = "Aceite no celular · PIN {0}",
        ["qs.closed"] = "O celular encerrou a conexão",
        ["qs.nospace"] = "Sem espaço no celular",
        ["qs.text"] = "Texto",
        ["qs.textcopied"] = "Texto copiado",
        ["ls.waiting"] = "Aguardando aceitar no celular…",
        ["ls.rejected"] = "Recusado no celular",
        ["ls.pin"] = "O LocalSend pediu PIN: desative o PIN no celular",
        ["ls.busy"] = "O celular está ocupado com outro envio",
        ["ls.failed"] = "Falha ao enviar",
        ["ls.cancelled"] = "Transferência cancelada",
        ["ls.noanswer"] = "O celular não respondeu",
        ["ls.sent"] = "Enviado para {0}",
        ["ls.received"] = "Recebido de {0}",
        ["ls.incoming"] = "{0} quer enviar",
        ["ls.andmore"] = "{0} e mais {1}",
        ["ls.wants1"] = "quer enviar 1 item",
        ["ls.wantsn"] = "quer enviar {0} itens",
        ["ls.accept"] = "Aceitar",
        ["ls.decline"] = "Recusar",
        ["ls.sendto"] = "Enviar para {0}",
        ["ls.nodevice"] = "Abra o LocalSend no celular",
        ["ls.pick"] = "Enviar para:",
        ["ls.cancel"] = "Cancelar",
        ["ls.mobile"] = "Celular",
        ["ls.desktop"] = "Computador",
        ["ls.searching"] = "Procurando dispositivos com LocalSend…",
        ["section.phone"] = "Celular (Quick Share e LocalSend)",
        ["footer.phone"] = "Android (Samsung, Google e outros): use o Quick Share nativo, sem instalar nada. Para receber, o PC aparece no Compartilhar do Android. Para enviar, deixe a visibilidade do Quick Share do celular em \"Todos\" e o Bluetooth do PC ligado. iPhone: instale o LocalSend (grátis). Tudo usa o mesmo Wi-Fi; o que chegar vai para Downloads\\Quick Share ou Downloads\\LocalSend e aparece na bandeja. Se o Windows perguntar, permita o acesso em redes privadas.",
        ["tray.noapp"] = "Sem app padrão: mostrando na pasta",
        ["tray.openfailed"] = "Não foi possível abrir",
        ["tray.hint"] = "arraste para levar",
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
        ["section.music"] = "Música",
        ["section.mediaapps"] = "Apps de mídia",
        ["mediaapps.none"] = "Toque algo em qualquer app para ele aparecer aqui",
        ["footer.mediaapps"] = "Só os apps ligados aparecem na ilha. Apps de música novos entram ligados; navegadores e outros entram desligados.",
        ["settings.compactlyrics"] = "Letra na ilha fechada",
        ["footer.lyrics"] = "Letras sincronizadas do LRCLIB (lrclib.net). O balão na aba Música liga e desliga a letra; desligada, ela também some da ilha fechada. Clique numa linha para pular até ela.",
        ["lyrics.none"] = "Letra indisponível",
        ["lyrics.none.sub"] = "Não encontramos a letra desta música",
        ["lyrics.unsynced"] = "Letra não sincronizada",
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
        ["settings.shrink"] = "Encolher sobre janelas",
        ["footer.shrink"] = "Quando uma janela maximizada ou em tela cheia fica embaixo da ilha, ela vira uma barrinha fina para não cobrir as abas. Passe o mouse para ver de novo.",
        ["settings.alerts"] = "Alertas ativos",
        ["expandmode.Click"] = "Clique",
        ["expandmode.Hover"] = "Hover",
        ["common.on"] = "Ligado",
        ["common.off"] = "Desligado",
        ["alert.volume"] = "Volume",
        ["alert.brightness"] = "Brilho",
        ["alert.battery"] = "Bateria",
        ["alert.connection"] = "Conexão",
        ["alert.mic"] = "Microfone em uso",
        ["alert.download"] = "Downloads",
        ["mic.inuse"] = "Microfone em uso",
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
        ["bt.lowbattery"] = "{0}: bateria fraca",
        ["dl.done"] = "Download concluído",
        ["dl.downloading"] = "Baixando",
        ["dl.ext"] = "Instalar extensão do navegador",
        ["dl.ext.on"] = "Extensão conectada",
        ["dl.ext.toast"] = "Pasta aberta: carregue-a em chrome://extensions",
        ["footer.downloads"] = "Sem a extensão, o WinIsland vê os downloads pela pasta Downloads (velocidade, sem porcentagem). Com ela, mostra a porcentagem exata: abra chrome://extensions (ou edge://extensions), ative o Modo do desenvolvedor, clique em Carregar sem compactação e escolha a pasta aberta.",
        ["section.downloads"] = "Downloads",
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
        ["tab.notifications"] = "Notifications",
        ["notif.empty"] = "Notifications shown on the island stay here",
        ["notif.denied"] = "Windows didn't allow access to notifications",
        ["section.notifications"] = "Notifications",
        ["settings.notifpersist"] = "Save history to disk",
        ["footer.notifications"] = "The history is encrypted for your Windows account. Turning this off deletes the file. Click a notification to open its app.",
        ["footer.tabs"] = "Turn off the tabs you don't use to keep the bar clean. Settings is always shown.",
        ["tab.tray"] = "Tray",
        ["tab.assistant"] = "Assistant",
        ["ai.hello"] = "How can I help?",
        ["ai.placeholder"] = "Ask anything",
        ["ai.thinking"] = "Thinking",
        ["ai.copied"] = "Answer copied",
        ["ai.copy"] = "Copy",
        ["ai.retry"] = "Try again",
        ["ai.new"] = "New chat",
        ["ai.fromclip"] = "From the clipboard",
        ["ai.act.summarize"] = "Summarize",
        ["ai.act.translate"] = "Translate",
        ["ai.act.explain"] = "Explain",
        ["ai.prompt.summarize"] = "Summarize the text below in a few short bullet points.",
        ["ai.prompt.translate"] = "Translate the text below. If it's in English, translate it to Portuguese; otherwise translate it to English. Reply with the translation only.",
        ["ai.prompt.explain"] = "Explain the text below simply and briefly.",
        ["ai.done"] = "Answer ready",
        ["ai.failed"] = "The assistant failed",
        ["ai.err.empty"] = "The answer came back empty.",
        ["ai.err.noclaude"] = "Claude Code isn't installed on this PC. Install it with: winget install Anthropic.ClaudeCode",
        ["ai.err.nocodex"] = "Codex isn't installed on this PC. Install it with: winget install OpenAI.Codex",
        ["ai.err.claudelogin"] = "Claude Code isn't signed in. Open a terminal, run claude and log in.",
        ["ai.err.codexlogin"] = "Codex couldn't sign in to your account. Open a terminal and run codex login.",
        ["ai.err.noapi"] = "Add an API account with a URL and model in the assistant settings (the gear next to the prompt).",
        ["ai.err.badurl"] = "The API URL is invalid. Use something like https://api.openai.com/v1",
        ["ai.err.notinstalled"] = "{0} isn't installed on this PC (looked for the {1} command). Install it and try again.",
        ["ai.err.nocmd"] = "Set the ACP agent's command in the assistant settings, e.g. goose acp",
        ["ai.err.notfound"] = "Couldn't find the program {0}. Check the command in the assistant settings.",
        ["ai.err.acplogin"] = "{0} asked to log in to this account. In the assistant settings, tap Log in.",
        ["ai.err.acpexit"] = "The agent closed without answering",
        ["ai.err.timeout"] = "the agent took too long to answer",
        ["ai.err.tool"] = "The agent tried to use a tool (edit files or run commands) and was stopped: here it only chats.",
        ["ai.err.refusal"] = "The model refused to answer.",
        ["ai.pool.switch"] = "Account at its limit, using {0}",
        ["ai.settings"] = "Assistant settings",
        ["ai.svc.api"] = "Compatible API",
        ["ai.svc.acp"] = "Other agent (ACP)",
        ["ai.section.service"] = "Service",
        ["ai.section.accounts"] = "Accounts",
        ["ai.section.account"] = "Selected account",
        ["ai.section.agent"] = "Agent",
        ["ai.section.options"] = "Options",
        ["ai.api.none"] = "No account",
        ["ai.acc.pc"] = "This PC",
        ["ai.acc.n"] = "Account {0}",
        ["ai.acc.add"] = "Add account",
        ["ai.acc.name"] = "Name",
        ["ai.acc.count"] = "{0} accounts",
        ["ai.acc.login"] = "Log in",
        ["ai.acc.terminal"] = "Open this account's terminal",
        ["ai.acc.remove"] = "Remove account",
        ["ai.acc.confirm"] = "Tap again to remove",
        ["ai.acc.resting"] = "At its limit until {0}",
        ["ai.acc.optional"] = "Optional",
        ["ai.acc.apikey"] = "API key",
        ["ai.acc.loginfailed"] = "Couldn't open the terminal",
        ["ai.cmd"] = "Command",
        ["ai.failover"] = "Rotate accounts at their limit",
        ["ai.models.acpnone"] = "The agent listed no models. Type the name and press Enter.",
        ["footer.ai.pc"] = "Uses {0}'s normal login on this PC. New accounts get their own profile: tap Log in to sign them in.",
        ["footer.ai.profile"] = "This account has its own {0} profile. Tap Log in to sign in (opens a terminal for this account only).",
        ["footer.ai.key"] = " An API key, when set, is used instead of the login.",
        ["footer.ai.acp"] = "Any agent that speaks the Agent Client Protocol: goose acp, kimi --acp, npx @zed-industries/claude-code-acp… It runs in an empty folder, with no access to your files.",
        ["footer.ai.options"] = "When an account hits its usage limit or loses its login before answering, the question moves to the service's next account and the first one rests for 30 minutes. The agents only chat: WinIsland refuses any tool they ask for.",
        ["section.assistant"] = "Assistant",
        ["ai.provider"] = "Use",
        ["ai.cli.found"] = "Installed",
        ["ai.cli.missing"] = "Not found",
        ["ai.url"] = "URL",
        ["ai.model"] = "Model",
        ["ai.key"] = "Key",
        ["ai.default"] = "Default",
        ["ai.notset"] = "Set",
        ["ai.hotkey"] = "Alt+Space shortcut",
        ["ai.hotkey.hint"] = "Alt+Space",
        ["ai.choose"] = "Choose",
        ["ai.route.testing"] = "Testing the URL…",
        ["ai.route.none"] = "Couldn't find a chat route at this URL (tried /v1/chat/completions and /v1/messages).",
        ["ai.models.loading"] = "Loading models…",
        ["ai.models.count"] = "{0} models",
        ["ai.models.none"] = "The API listed no models. Type the name and press Enter.",
        ["ai.models.failed"] = "Couldn't list the models",
        ["ai.models.badjson"] = "unexpected /models response",
        ["ai.models.more"] = "and {0} more: type to filter",
        ["ai.hotkey.busy"] = "Shortcut taken by another app",
        ["footer.ai.cli"] = "Uses the {0} installed on this PC, with your login and no tools: it only chats. To switch accounts, run {1} in a terminal.",
        ["footer.ai.api"] = "Any OpenAI- or Anthropic-compatible API: WinIsland tests the URL and finds the format. E.g. OpenAI, Anthropic, OpenRouter, Groq, Gemini (…/v1beta/openai) or a local Ollama (http://localhost:11434/v1). The key is stored encrypted on this PC.",
        ["ai.ok"] = "OK",
        ["tray.empty"] = "Drag files onto the island to keep them here",
        ["tray.drop"] = "Drop to keep on the tray",
        ["tray.clear"] = "Clear",
        ["tray.count"] = "{0} items",
        ["tray.count1"] = "1 item",
        ["tray.added"] = "{0} on the tray",
        ["tray.missing"] = "Not found",
        ["tray.keep"] = "Keep on the tray",
        ["ls.nfiles"] = "{0} files",
        ["qs.connecting"] = "Connecting to the phone…",
        ["qs.waitpin"] = "Accept on the phone · PIN {0}",
        ["qs.closed"] = "The phone closed the connection",
        ["qs.nospace"] = "Not enough space on the phone",
        ["qs.text"] = "Text",
        ["qs.textcopied"] = "Text copied",
        ["ls.waiting"] = "Waiting for the phone to accept…",
        ["ls.rejected"] = "Declined on the phone",
        ["ls.pin"] = "LocalSend asked for a PIN: turn the PIN off on the phone",
        ["ls.busy"] = "The phone is busy with another transfer",
        ["ls.failed"] = "Couldn't send",
        ["ls.cancelled"] = "Transfer cancelled",
        ["ls.noanswer"] = "The phone didn't answer",
        ["ls.sent"] = "Sent to {0}",
        ["ls.received"] = "Received from {0}",
        ["ls.incoming"] = "{0} wants to send",
        ["ls.andmore"] = "{0} and {1} more",
        ["ls.wants1"] = "wants to send 1 item",
        ["ls.wantsn"] = "wants to send {0} items",
        ["ls.accept"] = "Accept",
        ["ls.decline"] = "Decline",
        ["ls.sendto"] = "Send to {0}",
        ["ls.nodevice"] = "Open LocalSend on your phone",
        ["ls.pick"] = "Send to:",
        ["ls.cancel"] = "Cancel",
        ["ls.mobile"] = "Phone",
        ["ls.desktop"] = "Computer",
        ["ls.searching"] = "Looking for devices running LocalSend…",
        ["section.phone"] = "Phone (Quick Share and LocalSend)",
        ["footer.phone"] = "Android (Samsung, Google and others): uses the built-in Quick Share, nothing to install. To receive, the PC shows up in Android's Share sheet. To send, set the phone's Quick Share visibility to \"Everyone\" and keep the PC's Bluetooth on. iPhone: install LocalSend (free). Everything uses the same Wi-Fi; what arrives goes to Downloads\\Quick Share or Downloads\\LocalSend and shows up on the tray. If Windows asks, allow access on private networks.",
        ["tray.noapp"] = "No default app: showing it in its folder",
        ["tray.openfailed"] = "Couldn't open it",
        ["tray.hint"] = "drag to take",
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
        ["section.music"] = "Music",
        ["section.mediaapps"] = "Media apps",
        ["mediaapps.none"] = "Play something in any app and it shows up here",
        ["footer.mediaapps"] = "Only apps that are on show up on the island. New music apps start on; browsers and other apps start off.",
        ["settings.compactlyrics"] = "Lyrics on the closed island",
        ["footer.lyrics"] = "Synced lyrics from LRCLIB (lrclib.net). The bubble on the Music tab turns lyrics on and off; when off, they also leave the closed island. Click a line to jump to it.",
        ["lyrics.none"] = "No lyrics available",
        ["lyrics.none.sub"] = "We couldn't find lyrics for this song",
        ["lyrics.unsynced"] = "Lyrics not synced",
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
        ["settings.shrink"] = "Shrink over windows",
        ["footer.shrink"] = "When a maximized or full-screen window sits under the island, it becomes a thin bar so it doesn't cover your tabs. Hover it to bring it back.",
        ["settings.alerts"] = "Active alerts",
        ["expandmode.Click"] = "Click",
        ["expandmode.Hover"] = "Hover",
        ["common.on"] = "On",
        ["common.off"] = "Off",
        ["alert.volume"] = "Volume",
        ["alert.brightness"] = "Brightness",
        ["alert.battery"] = "Battery",
        ["alert.connection"] = "Connection",
        ["alert.mic"] = "Microphone in use",
        ["alert.download"] = "Downloads",
        ["mic.inuse"] = "Microphone in use",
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
        ["bt.lowbattery"] = "{0}: low battery",
        ["dl.done"] = "Download complete",
        ["dl.downloading"] = "Downloading",
        ["dl.ext"] = "Install browser extension",
        ["dl.ext.on"] = "Extension connected",
        ["dl.ext.toast"] = "Folder opened: load it in chrome://extensions",
        ["footer.downloads"] = "Without the extension, WinIsland follows downloads through the Downloads folder (speed, no percentage). With it you get the exact percentage: open chrome://extensions (or edge://extensions), turn on Developer mode, click Load unpacked and pick the folder that opened.",
        ["section.downloads"] = "Downloads",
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
