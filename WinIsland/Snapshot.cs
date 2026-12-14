using SkiaSharp;
using WinIsland.Services;

namespace WinIsland;

/// <summary>
/// Development aid: renders every island state to PNG files offscreen, using
/// sample data, so visual changes can be reviewed without running the window.
/// Usage: WinIsland.exe --snapshot &lt;outputDir&gt;
/// </summary>
internal static class Snapshot
{
    private const float Scale = 1.5f;

    /// <summary>Times the renderer: `WinIsland.exe --bench` prints average ms per frame.</summary>
    public static void Bench()
    {
        var state = BuildState();
        var renderer = new Renderer(state, new NoopActions());
        int pw = (int)(Layout.WinW * Scale), ph = (int)(Layout.WinH * Scale);
        using var surface = SKSurface.Create(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Premul));
        double clock = 0;

        void Run(string name, Func<int, float> expandedAt)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            const int frames = 240;
            for (int i = 0; i < frames; i++)
            {
                clock += 1 / 60.0;
                float e = expandedAt(i);
                var (cw, ch) = Layout.Compact(state);
                var (ew, eh) = Layout.Expanded(state);
                float w = (cw + (ew - cw) * e) * Scale, h = (ch + (eh - ch) * e) * Scale;
                float cx = pw / 2f, top = Layout.Top(state) * Scale;
                renderer.Render(surface.Canvas, new SKRect(cx - w / 2, top, cx + w / 2, top + h), Scale, e,
                    new List<HitRegion>(), clock, new SKSize(cw * Scale, ch * Scale), new SKSize(ew * Scale, eh * Scale));
                surface.Canvas.Flush();
            }
            Console.WriteLine($"{name,-22} {sw.Elapsed.TotalMilliseconds / frames,6:0.00} ms/frame");
        }

        state.View = ViewKind.Music;
        Run("compact (music)", _ => 0f);
        Run("expanded (music)", _ => 1f);
        Run("morph (music)", i => (i % 60) / 59f);
        state.View = ViewKind.Settings;
        Run("expanded (settings)", _ => 1f);
        state.View = ViewKind.Monitor;
        Run("expanded (monitor)", _ => 1f);

        // Raw cost of clearing the whole window surface.
        var swc = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 240; i++) { surface.Canvas.Clear(SKColors.Transparent); surface.Canvas.Flush(); }
        Console.WriteLine($"{"clear only",-22} {swc.Elapsed.TotalMilliseconds / 240,6:0.00} ms/frame");
    }

    public static void Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var state = BuildState();
        var renderer = new Renderer(state, new NoopActions());

        double clock = 0;
        void Shot(string name, bool expanded, float morph = -1, Action? change = null, int after = 0, float shrink = 0)
        {
            int pw = (int)(Layout.WinW * Scale), ph = (int)(Layout.WinH * Scale);
            using var surface = SKSurface.Create(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Premul));
            float e = morph >= 0 ? morph : (expanded ? 1f : 0f);

            // Let eased values settle (view fade, theme color, toggles). Sizes
            // are read every frame, like the window does: some depend on what
            // the renderer laid out (the assistant's prompt lines).
            double t = clock;
            int frames = change != null ? 60 + after : 90;
            for (int i = 0; i < frames; i++)
            {
                if (change != null && i == 60) change();
                t += 1 / 60.0;
                var (cw, ch) = Layout.Compact(state);
                var (ew, eh) = Layout.Expanded(state);
                float w = (cw + (ew - cw) * e) * Scale, h = (ch + (eh - ch) * e) * Scale;
                if (shrink > 0)
                {
                    var (mw, mh) = Layout.Minimal(state);
                    w = (cw + (mw - cw) * shrink) * Scale;
                    h = (ch + (mh - ch) * shrink) * Scale;
                }
                float cx = pw / 2f, top = Layout.Top(state) * Scale;
                var rect = new SKRect(cx - w / 2, top, cx + w / 2, top + h);
                surface.Canvas.Clear(new SKColor(46, 52, 64));
                renderer.Render(surface.Canvas, rect, Scale, e, new List<HitRegion>(), t,
                    new SKSize(cw * Scale, ch * Scale), new SKSize(ew * Scale, eh * Scale));
            }

            clock = t;

            // Composite over a wallpaper-ish backdrop so the shadow is visible.
            using var img = surface.Snapshot();
            using var bg = SKSurface.Create(new SKImageInfo(pw, ph));
            using (var p = new SKPaint())
            {
                p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(pw, ph),
                    new[] { new SKColor(70, 86, 120), new SKColor(150, 120, 160) }, null, SKShaderTileMode.Clamp);
                bg.Canvas.DrawRect(0, 0, pw, ph, p);
            }
            bg.Canvas.DrawImage(img, 0, 0);
            using var data = bg.Snapshot().Encode(SKEncodedImageFormat.Png, 90);
            File.WriteAllBytes(Path.Combine(outDir, name + ".png"), data.ToArray());
        }

        foreach (var v in new[] { ViewKind.Music, ViewKind.Timer, ViewKind.Tasks, ViewKind.Agenda,
                     ViewKind.Monitor, ViewKind.Clipboard, ViewKind.Notifications, ViewKind.Settings, ViewKind.Camera })
        {
            state.View = v;
            Shot("expanded-" + v.ToString().ToLowerInvariant(), true);
        }

        state.View = ViewKind.Tasks;
        state.Composer.BeginNew();
        state.Composer.Insert("Comprar presente da Ana");
        state.Composer.EnableDate(DateTime.Today.AddDays(1));
        state.Composer.ToggleTime();
        Shot("expanded-composer", true);
        state.Composer.Close();
        state.View = ViewKind.Timer;
        state.TimerRunning = true;
        Shot("expanded-timer-running", true);
        state.TimerRunning = false;

        state.View = ViewKind.Music;
        var playing = state.Media;

        // Track change caught mid-animation (next track slides in from the right).
        SKImage art2;
        using (var surf = SKSurface.Create(new SKImageInfo(300, 300)))
        {
            using var p = new SKPaint { IsAntialias = true };
            p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(300, 300),
                new[] { new SKColor(40, 120, 255), new SKColor(20, 30, 90) }, null, SKShaderTileMode.Clamp);
            surf.Canvas.DrawRect(0, 0, 300, 300, p);
            art2 = surf.Snapshot();
        }
        var next = new MediaSnapshot
        {
            HasSession = true, IsPlaying = true, Title = "Blinding Lights", Artist = "The Weeknd",
            Art = art2, ArtColor = MediaService.ExtractVividColor(art2), ArtKey = "Blinding Lights|The Weeknd",
            PositionSec = 3, DurationSec = 200, PosTicks = DateTime.UtcNow.Ticks,
        };
        playing.ArtKey = playing.Title + "|" + playing.Artist;
        state.SkipDir = 1; state.SkipTicks = DateTime.UtcNow.Ticks;
        Shot("transition-expanded", true, change: () => state.Media = next, after: 14);
        state.Media = playing;
        Shot("transition-compact", false, change: () => state.Media = next, after: 12);
        state.Media = playing;
        state.Media = new MediaSnapshot
        {
            HasSession = true, IsPlaying = false, Title = playing.Title, Artist = playing.Artist,
            Art = playing.Art, ArtColor = playing.ArtColor, PositionSec = 83, DurationSec = 243,
        };
        Shot("expanded-music-paused", true);
        state.Media = new MediaSnapshot();
        Shot("expanded-music-empty", true);
        state.Media = playing;

        // ---- lyrics ----
        playing.ArtKey = playing.Title + "|" + playing.Artist;
        var lrc = "[00:30.10] Waiting in a car\n[00:34.37] Waiting for a ride in the dark\n[00:38.88] The night city grows\n"
            + "[00:43.33] Look at the horizon glow\n[00:47.78] \n[01:14.23] Waiting in a car\n[01:18.88] Waiting for a ride in the dark\n"
            + "[01:23.26] Drinking in the lounge\n[01:27.82] Following the neon signs\n[01:32.47] Waiting for a roar\n"
            + "[01:36.80] Looking at the mutating skyline\n[01:41.20] The city is my church\n[01:45.70] It wraps me in the sparkling twilight\n";
        state.Lyrics = new LyricsSnapshot { Key = playing.ArtKey, Status = LyricsStatus.Synced, Lines = LyricsService.ParseLrc(lrc) };
        state.LyricsOpen = true;
        playing.PositionSec = 80; playing.PosTicks = DateTime.UtcNow.Ticks; playing.IsPlaying = false;
        Shot("lyrics-synced", true);
        playing.PositionSec = 55;
        Shot("lyrics-gap", true);
        state.Lyrics = new LyricsSnapshot { Key = playing.ArtKey, Status = LyricsStatus.Loading };
        Shot("lyrics-loading", true);
        state.Lyrics = new LyricsSnapshot { Key = playing.ArtKey, Status = LyricsStatus.NotFound };
        Shot("lyrics-notfound", true);
        state.Lyrics = new LyricsSnapshot { Key = playing.ArtKey, Status = LyricsStatus.Plain,
            PlainLines = lrc.Split('\n').Select(l => l.Length > 11 ? l[11..] : "").ToArray() };
        Shot("lyrics-plain", true);
        state.LyricsOpen = false;
        state.Lyrics = new LyricsSnapshot { Key = playing.ArtKey, Status = LyricsStatus.Synced, Lines = LyricsService.ParseLrc(lrc) };
        playing.PositionSec = 80; playing.PosTicks = DateTime.UtcNow.Ticks; playing.IsPlaying = true;
        state.LyricsOpen = true;
        Shot("compact-lyrics", false);
        Shot("compact-lyrics", false);
        playing.PositionSec = 98; playing.PosTicks = DateTime.UtcNow.Ticks;
        Shot("compact-lyrics-long", false);
        Shot("compact-lyrics-long", false);
        state.LyricsOpen = false;
        Shot("compact-lyrics-off", false);

        // Korean / Japanese / Chinese lines need font fallback.
        var cjk = "[00:30.00] 너의 이름을 부르면 (Call my name)\n[00:34.00] 君の名前を呼んだら、夜が明けていく\n[00:38.00] 我们一起走过的路，是我最美的回忆\n[00:42.00] Ooh, 사랑해 🎶\n";
        var cjkLyrics = new LyricsSnapshot { Key = playing.ArtKey, Status = LyricsStatus.Synced, Lines = LyricsService.ParseLrc(cjk) };
        state.Lyrics = cjkLyrics;
        state.LyricsOpen = true;
        playing.PositionSec = 35; playing.PosTicks = DateTime.UtcNow.Ticks; playing.IsPlaying = false;
        Shot("lyrics-cjk", true);
        playing.IsPlaying = true; playing.PositionSec = 39; playing.PosTicks = DateTime.UtcNow.Ticks;
        Shot("compact-lyrics-cjk", false);
        Shot("compact-lyrics-cjk", false);
        state.LyricsOpen = false;
        state.Lyrics = new LyricsSnapshot { Key = playing.ArtKey, Status = LyricsStatus.Synced, Lines = LyricsService.ParseLrc(lrc) };
        playing.PositionSec = 98; playing.PosTicks = DateTime.UtcNow.Ticks;
        Shot("expanded-music-lyricsbtn", true);
        Shot("lyrics-opening", true, change: () => state.LyricsOpen = true, after: 9);
        Shot("lyrics-closing", true, change: () => state.LyricsOpen = false, after: 9);
        state.Lyrics = new LyricsSnapshot();
        playing.PositionSec = 83;

        // ---- downloads, mic, bluetooth ----
        state.Downloads = new[] { new DownloadItem { Id = "x:1", Name = "ubuntu-24.04-desktop-amd64.iso", Received = 2_400_000_000, Total = 5_800_000_000, BytesPerSec = 12_400_000, Exact = true } };
        Shot("compact-download-music", false);
        state.MicInUse = true; state.MicApps = new[] { "Discord" };
        Shot("compact-mic-music", false);
        var m0 = state.Media; state.Media = new MediaSnapshot();
        Shot("compact-download-mic", false);
        state.Downloads = new[] { new DownloadItem { Id = "f:1", Name = "relatorio-final.pdf", Received = 800_000, BytesPerSec = 3_200_000 } };
        state.MicInUse = false;
        Shot("compact-download-folder", false);
        state.Downloads = Array.Empty<DownloadItem>();
        state.Media = m0;
        state.BtBatteries = new[] { new BtBattery("A0AC6949864A", "Buds2 Pro de Guilherme", 96, true) };
        state.View = ViewKind.Music;
        Shot("expanded-music-bt", true);
        state.BtBatteries = Array.Empty<BtBattery>();
        state.SetAlert(new AlertInfo { Icon = "\uE7F6", Title = "Buds2 Pro de Guilherme", Progress = 0.96f, Accent = new SKColor(48, 209, 88) }, 60000);
        Shot("compact-bt-alert", false);
        state.SetAlert(new AlertInfo { Icon = "\uE720", Title = Loc.T("mic.inuse"), Subtitle = "Discord", Accent = new SKColor(255, 159, 10) }, 60000);
        Shot("compact-mic-alert", false);
        state.SetAlert(new AlertInfo { Icon = "\uE73E", Title = Loc.T("dl.done"), Subtitle = "ubuntu-24.04-desktop-amd64.iso", Accent = new SKColor(48, 209, 88) }, 60000);
        Shot("compact-dl-alert", false);
        state.SetAlert(new AlertInfo(), -1);

        state.View = ViewKind.Settings;
        state.Scroll[(int)ViewKind.Settings] = 380 * Scale;
        Shot("expanded-settings-scrolled", true);

        // ---- file tray ----
        state.Tray = new TrayStore(() => { }, persist: false);
        state.View = ViewKind.Tray;
        Shot("tray-empty", true);
        state.DropHover = true;
        Shot("tray-empty-drop", true);
        state.DropHover = false;
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
        var sample = new[] { "README.md", "WinIsland\\demo\\screens\\music.png", "WinIsland\\demo\\screens\\tasks.png", "WinIsland\\logo.ico",
            "installer", "build-release.ps1", "WinIsland\\Renderer.cs", "nao-existe.pdf" }.Select(p => Path.Combine(root, p)).Reverse();
        state.Tray.Add(sample);
        Thread.Sleep(1500); // thumbnails load in the background
        Shot("tray-items", true);
        state.DropHover = true;
        Shot("tray-items-drop", true);
        state.Phones = new[]
        {
            new LsDevice("b", "iPad", "192.168.0.21", 53317, "https", "mobile", "Apple"),
        };
        state.QsDevices = new[] { new LsDevice("qs:abcd", "Galaxy S23 do Gui", "192.168.0.20", 40000, "qs", "mobile", null) };
        Shot("tray-drop-phones", true);
        state.DropHover = false;
        state.SendPick = new List<string> { "x" };
        Shot("tray-sendpick", true);
        state.SendPick = null;
        state.Transfers = new[] { new DownloadItem { Id = "ls:send", Name = "music.png → Galaxy S23 do Gui", Upload = true, Total = 1000, Status = Loc.T("ls.waiting") } };
        var mm = state.Media; state.Media = new MediaSnapshot();
        Shot("compact-send-waiting", false);
        state.Transfers = new[] { new DownloadItem { Id = "ls:send", Name = "music.png → Galaxy S23 do Gui", Upload = true, Received = 620, Total = 1000, BytesPerSec = 8_000_000 } };
        Shot("compact-send-progress", false);
        state.Transfers = Array.Empty<DownloadItem>();
        state.Media = mm;
        state.Incoming = new IncomingRequest { From = "Galaxy S23 do Gui", FileCount = 5, TotalBytes = 4_400_000, FirstName = "IMG_20261213_1830.jpg", Via = "Quick Share", Pin = "9250",
            Names = new List<string> { "IMG_20261213_1830.jpg", "VID_20261213_1832.mp4", "Comprovante.pdf" }, CreatedUtc = DateTime.UtcNow.AddSeconds(-18) };
        Shot("incoming", true);
        state.Incoming = new IncomingRequest { From = "iPhone de Ana", FileCount = 1, TotalBytes = 2_100_000, FirstName = "IMG_0042.HEIC", Names = new List<string> { "IMG_0042.HEIC" } };
        Shot("incoming-localsend", true);
        state.Incoming = null;
        state.Phones = Array.Empty<LsDevice>();
        state.QsDevices = Array.Empty<LsDevice>();
        state.DropHover = false;
        state.MediaSeenApps = new[] { "Spotify.exe", "Chrome", "308046B0AF4A39CB", "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic" };
        state.Scroll[(int)ViewKind.Settings] = 560 * Scale;
        Shot("expanded-settings-mediaapps", true);
        state.MediaSeenApps = Array.Empty<string>();
        state.Scroll[(int)ViewKind.Settings] = 0;

        // ---- assistant ----
        state.View = ViewKind.Assistant;
        state.ClipText = "The James Webb Space Telescope captured new images of a distant galaxy cluster.";
        Shot("assistant-bar", true);
        state.AiClipMenu = true;
        Shot("assistant-bar-clip", true);
        state.AiClipMenu = false;
        state.FocusId = "ai";
        state.AiInput.Set("Explica a diferença entre Sort-Object e Sort, e quando usar cada um deles no dia a dia, com exemplos curtos");
        Shot("assistant-bar-typing", true);
        state.FocusId = null;
        state.AiInput.Clear();
        var msgs = new[]
        {
            new WinIsland.Services.AiMessage(true, "Como faço pra listar arquivos grandes no PowerShell?"),
            new WinIsland.Services.AiMessage(false, "Use o **Get-ChildItem** com `-Recurse` e ordene pelo tamanho:\n\n```powershell\nGet-ChildItem -Recurse -File |\n  Sort-Object Length -Descending |\n  Select-Object -First 10 Name, Length\n```\n\n- `-File` ignora pastas\n- `-First 10` mostra os *10 maiores*\n\nVeja também [a documentação](https://learn.microsoft.com)."),
            new WinIsland.Services.AiMessage(true, "Valeu! E pra apagar os temporários?"),
        };
        state.Ai = new WinIsland.Services.AiSnapshot { Messages = msgs, Status = WinIsland.Services.AiStatus.Thinking,
            Note = "Conta no limite, usando Trabalho" };
        Shot("assistant-thinking", true);
        state.Ai = new WinIsland.Services.AiSnapshot { Messages = msgs, Status = WinIsland.Services.AiStatus.Streaming,
            Partial = "## Temporários\n\n1. Abra **Configurações > Sistema > Armazenamento**\n2. Clique em Arquivos temporários e marque o que quer apagar" };
        Shot("assistant-streaming", true);
        state.Ai = new WinIsland.Services.AiSnapshot { Messages = msgs, Status = WinIsland.Services.AiStatus.Error,
            Error = "O Claude Code não está conectado. Abra um terminal, rode claude e faça login." };
        Shot("assistant-error", true);
        state.Ai = new WinIsland.Services.AiSnapshot { Messages = msgs[..2] };
        state.FocusId = "ai";
        state.AiInput.Set("Explica a diferença entre Sort-Object e Sort, e quando usar cada um deles no dia a dia");
        Shot("assistant-typing", true);
        state.FocusId = null;
        state.AiInput.Clear();

        // Assistant settings page: a CLI with a pool of three accounts, one resting.
        state.AiSettingsOpen = true;
        var st = state.Settings;
        var work = new WinIsland.Services.AiAccount { Provider = WinIsland.Services.AiProvider.Claude, Name = "Trabalho", Isolated = true };
        var extra = new WinIsland.Services.AiAccount { Provider = WinIsland.Services.AiProvider.Claude, Name = "Max 2", Isolated = true };
        st.AiAccounts = new List<WinIsland.Services.AiAccount>
        {
            WinIsland.Services.AiCatalog.DefaultAccount(WinIsland.Services.AiProvider.Claude), work, extra,
        };
        st.AiActive["Claude"] = work.Id;
        state.AiCooldowns = new Dictionary<string, DateTime> { [extra.Id] = DateTime.UtcNow.AddMinutes(25) };
        Shot("assistant-settings", true);
        state.Scroll[(int)ViewKind.Assistant] = 380 * Scale;
        Shot("assistant-settings-accounts", true);
        state.Scroll[(int)ViewKind.Assistant] = 2000 * Scale;
        Shot("assistant-settings-bottom", true);

        state.Settings.AiProvider = WinIsland.Services.AiProvider.Api;
        var apiAcc = new WinIsland.Services.AiAccount
        {
            Provider = WinIsland.Services.AiProvider.Api, ApiUrl = "https://openrouter.ai/api/v1", ApiModel = "openai/gpt-4o-mini",
        };
        st.AiAccounts = new List<WinIsland.Services.AiAccount>(st.AiAccounts) { apiAcc,
            new() { Provider = WinIsland.Services.AiProvider.Api, Name = "Groq", ApiUrl = "https://api.groq.com/openai/v1", ApiModel = "llama-3.3-70b" } };
        st.AiActive["Api"] = apiAcc.Id;
        state.FocusId = "ai.model";
        state.FieldEdit.Set("gpt");
        state.AiModels = new[] { "anthropic/claude-sonnet", "openai/gpt-4o", "openai/gpt-4o-mini", "openai/gpt-4.1", "openai/gpt-4.1-mini", "openai/gpt-5", "openai/gpt-5-mini", "openai/gpt-oss-120b" };
        state.Scroll[(int)ViewKind.Assistant] = 380 * Scale;
        Shot("assistant-settings-api", true);
        state.FocusId = null;
        state.FieldEdit.Clear();
        state.Settings.AiProvider = WinIsland.Services.AiProvider.Acp;
        state.Settings.AiAcpCommand = "goose acp";
        state.Scroll[(int)ViewKind.Assistant] = 300 * Scale;
        Shot("assistant-settings-acp", true);
        state.Settings.AiProvider = WinIsland.Services.AiProvider.Claude;
        state.AiSettingsOpen = false;
        state.Scroll[(int)ViewKind.Assistant] = 0;
        state.Ai = new WinIsland.Services.AiSnapshot();

        state.View = ViewKind.Music;
        Shot("morph-35", false, 0.35f);
        Shot("morph-70", false, 0.7f);
        Shot("compact-music", false);
        Shot("minimal-50", false, shrink: 0.5f);
        Shot("minimal", false, shrink: 1f);

        var media = state.Media;
        var cal = state.Calendar;
        state.Media = new MediaSnapshot();
        state.Calendar = new CalendarSnapshot();
        Shot("compact-idle", false);
        state.TimerRunning = true;
        Shot("compact-timer", false);
        state.TimerRunning = false;

        state.Calendar = cal;
        Shot("compact-event", false);

        state.SetAlert(new AlertInfo { Icon = "\uE995", Title = Loc.T("hud.volume"), Progress = 0.62f, Accent = new SKColor(10, 132, 255) }, 60000);
        Shot("compact-hud", false);
        state.SetAlert(new AlertInfo { Icon = "\uEA8F", Title = Loc.T("test.title"), Subtitle = Loc.T("test.subtitle"), Accent = new SKColor(10, 132, 255) }, 60000);
        Shot("compact-alert", false);
        var ico = Path.Combine(AppContext.BaseDirectory, "logo.ico");
        if (File.Exists(ico))
        {
            state.SetAlert(new AlertInfo { Title = "Ana Souza", Subtitle = "Bora almoçar hoje? Tô saindo agora", Image = SKImage.FromEncodedData(File.ReadAllBytes(ico)), AppIcon = true }, 60000);
            Shot("compact-alert-appicon", false);
        }
        state.Media = media;

        Console.WriteLine("Snapshots written to " + Path.GetFullPath(outDir));
    }

    internal static AppState BuildState()
    {
        var s = new AppState();
        s.Settings = new AppSettings { SettingsVersion = AppSettings.CurrentVersion };
        Loc.Lang = s.Settings.Language;

        // Synthetic album art: warm gradient with a shape.
        using (var surf = SKSurface.Create(new SKImageInfo(300, 300)))
        {
            using var p = new SKPaint { IsAntialias = true };
            p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(300, 300),
                new[] { new SKColor(255, 94, 58), new SKColor(120, 20, 60) }, null, SKShaderTileMode.Clamp);
            surf.Canvas.DrawRect(0, 0, 300, 300, p);
            using var c = new SKPaint { IsAntialias = true, Color = new SKColor(255, 210, 120) };
            surf.Canvas.DrawCircle(210, 95, 48, c);
            var art = surf.Snapshot();
            s.Media = new MediaSnapshot
            {
                HasSession = true, IsPlaying = true,
                Title = "Midnight City", Artist = "M83",
                Art = art, ArtColor = MediaService.ExtractVividColor(art),
                PositionSec = 83, DurationSec = 243, PosTicks = DateTime.UtcNow.Ticks,
            };
        }

        s.Weather = new WeatherSnapshot { HasData = true, TempC = 27, WeatherCode = 1 };
        s.Volume = 0.64f;
        s.TimerRemaining = 17 * 60 + 42;
        s.TimerTotal = 25 * 60;

        var rnd = new Random(4);
        var cpu = Enumerable.Range(0, MonitorService.HistoryLength).Select(i => 18f + 14f * MathF.Sin(i / 4f) + rnd.Next(0, 12)).ToArray();
        var ram = Enumerable.Range(0, MonitorService.HistoryLength).Select(i => 61f + rnd.Next(0, 3)).ToArray();
        var down = Enumerable.Range(0, MonitorService.HistoryLength).Select(i => (float)(rnd.NextDouble() * 900_000 * (i % 9 < 4 ? 1 : 0.15))).ToArray();
        var up = Enumerable.Range(0, MonitorService.HistoryLength).Select(i => (float)(rnd.NextDouble() * 120_000)).ToArray();
        s.Monitor = new MonitorSnapshot
        {
            HasData = true, CpuPercent = cpu[^1], RamPercent = ram[^1], RamUsedGb = 9.8, RamTotalGb = 16,
            NetDownBps = down[^1], NetUpBps = up[^1],
            CpuHistory = cpu, RamHistory = ram, DownHistory = down, UpHistory = up,
        };

        s.Settings.Tasks.AddRange(new[]
        {
            new TaskItem { Text = "Revisar PR do WinIsland", DueAt = DateTime.Today.AddHours(18), HasTime = true },
            new TaskItem { Text = "Comprar café", Done = true },
            new TaskItem { Text = "Enviar relatório mensal", DueAt = DateTime.Today.AddDays(-1) },
            new TaskItem { Text = "Ligar para o dentista", DueAt = DateTime.Today.AddDays(2) },
        });

        var now = DateTime.Now;
        s.Calendar = new CalendarSnapshot
        {
            Status = CalendarStatus.Ok, LastSync = now,
            Events = new List<CalendarEvent>
            {
                new() { Title = "Aniversário da Ana", Start = now.Date, End = now.Date.AddDays(1), AllDay = true },
                new() { Title = "Design review", Location = "Google Meet", Start = now.AddMinutes(-20), End = now.AddMinutes(25) },
                new() { Title = "Almoço com cliente", Location = "Restaurante Fasano", Start = now.AddHours(2), End = now.AddHours(3) },
                new() { Title = "Academia", Start = now.Date.AddDays(1).AddHours(7), End = now.Date.AddDays(1).AddHours(8) },
                new() { Title = "Planejamento da sprint", Location = "Sala 3", Start = now.Date.AddDays(1).AddHours(10), End = now.Date.AddDays(1).AddHours(11) },
            },
        };

        s.Clipboard.Add("git clone https://github.com/zHeuzy2/WinIsland.git");
        s.Clipboard.Add("Reunião remarcada para quinta às 15h, confirma por favor?");
        s.Clipboard.Add("ana.souza@example.com");
        s.Clipboard.Add("const total = items.reduce((acc, x) => acc + x.price, 0);");

        s.Notifications = new NotificationHistory(() => { }, canPersist: false);
        s.Notifications.Add("Outlook", "", "Planejamento da sprint", "Amanhã às 10:00 · Sala 3");
        s.Notifications.Add("Discord", "", "#geral", "Pedro: alguém vai jogar hoje à noite?");
        s.Notifications.Add("Discord", "", "\u2068aham\u2069 (\u2068#chat\u2069, \u2068Geral\u2069)", "ja");
        s.Notifications.Add("WhatsApp", "", "Ana Souza", "Bora almoçar hoje? Tô saindo agora");
        return s;
    }

    internal sealed class NoopActions : IIslandActions
    {
        public void MediaControl(string action) { }
        public void MediaSeek(float fraction) { }
        public void MediaSeekPreview(float fraction) { }
        public void VolumePreview(float level) { }
        public void VolumeCommit(float level) { }
        public void ToggleMute() { }
        public void SelectView(ViewKind view) { }
        public void TimerToggle() { }
        public void TimerReset() { }
        public void TimerSelectPreset(int index) { }
        public void SetPosition(IslandSide side) { }
        public void SetStyle(IslandStyle style) { }
        public void SetLanguage(AppLanguage lang) { }
        public void SetAccent(int argb) { }
        public void ToggleTab(ViewKind view) { }
        public void PickCustomAccent() { }
        public void TestNotification() { }
        public void ToggleTask(int index) { }
        public void RemoveTask(int index) { }
        public void AddTask() { }
        public void BeginEditTask(int index) { }
        public void ComposerCommit() { }
        public void ComposerCancel() { }
        public void ComposerQuickDate(int kind) { }
        public void ComposerAdjustDate(int days) { }
        public void ComposerClearDate() { }
        public void ComposerToggleTime() { }
        public void ComposerAdjustHour(int delta) { }
        public void ComposerAdjustMinute(int delta) { }
        public void SetExpandMode(ExpandMode mode) { }
        public void SetStartWithWindows(bool enabled) { }
        public void ToggleAlert(AlertKind kind) { }
        public void TogglePin() { }
        public void SetUseArtColor(bool enabled) { }
        public void SetClipboardPersist(bool enabled) { }
        public void CopyClip(int index) { }
        public void RemoveClip(int index) { }
        public void ClearClips() { }
        public void OpenNotification(NotifEntry entry) { }
        public void RemoveNotification(NotifEntry entry) { }
        public void ClearNotifications() { }
        public void SetNotificationsPersist(bool enabled) { }
        public void PasteCalendarUrl() { }
        public void DisconnectCalendar() { }
        public void SetCalendarReminders(bool enabled) { }
        public void UpdateAction() { }
        public void ToggleLyrics() { }
        public void SetCompactLyrics(bool enabled) { }
    public void SetShrinkOverWindows(bool enabled) { }
        public void InstallBrowserExtension() { }
        public void ToggleMediaApp(string aumid) { }
        public void OpenTrayItem(TrayItem item) { }
        public void RemoveTrayItem(TrayItem item) { }
        public void ClearTray() { }
        public void DragTrayItem(TrayItem item) { }
        public void SendTrayItem(TrayItem item) { }
        public void SendPickTo(string fingerprint) { }
        public void CancelSendPick() { }
        public void CancelTransfer() { }
        public void AnswerIncoming(bool accept) { }
    public void AiFocusInput() { }
    public void AiSend() { }
    public void AiStop() { }
    public void AiNewChat() { }
    public void AiRetry() { }
    public void AiQuickAction(string kind) { }
    public void AiCopy(string text) { }
    public void SetAiProvider(WinIsland.Services.AiProvider provider) { }
    public void SetAiHotkey(bool enabled) { }
    public void SetAiFailover(bool enabled) { }
    public void AiToggleSettings() { }
    public void AiToggleClipMenu() { }
    public void AiAddAccount() { }
    public void AiSelectAccount(string id) { }
    public void AiRemoveAccount(string id) { }
    public void AiLogin() { }
    public void BeginEditField(string id) { }
    public void CommitField() { }
    public void PickModel(string id) { }
    }
}
