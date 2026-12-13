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
        void Shot(string name, bool expanded, float morph = -1, Action? change = null, int after = 0)
        {
            int pw = (int)(Layout.WinW * Scale), ph = (int)(Layout.WinH * Scale);
            using var surface = SKSurface.Create(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Premul));
            var (cw, ch) = Layout.Compact(state);
            var (ew, eh) = Layout.Expanded(state);
            float e = morph >= 0 ? morph : (expanded ? 1f : 0f);
            float w = (cw + (ew - cw) * e) * Scale, h = (ch + (eh - ch) * e) * Scale;
            float cx = pw / 2f, top = Layout.Top(state) * Scale;
            var rect = new SKRect(cx - w / 2, top, cx + w / 2, top + h);

            // Let eased values settle (view fade, theme color, toggles).
            double t = clock;
            int frames = change != null ? 60 + after : 90;
            for (int i = 0; i < frames; i++)
            {
                if (change != null && i == 60) change();
                t += 1 / 60.0;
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
                     ViewKind.Monitor, ViewKind.Clipboard, ViewKind.Settings, ViewKind.Camera })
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

        state.View = ViewKind.Settings;
        state.Scroll[(int)ViewKind.Settings] = 380 * Scale;
        Shot("expanded-settings-scrolled", true);
        state.Scroll[(int)ViewKind.Settings] = 0;

        state.View = ViewKind.Music;
        Shot("morph-35", false, 0.35f);
        Shot("morph-70", false, 0.7f);
        Shot("compact-music", false);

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
        public void PasteCalendarUrl() { }
        public void DisconnectCalendar() { }
        public void SetCalendarReminders(bool enabled) { }
        public void UpdateAction() { }
    }
}
