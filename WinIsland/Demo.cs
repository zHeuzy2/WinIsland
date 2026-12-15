using SkiaSharp;
using WinIsland.Services;

namespace WinIsland;

/// <summary>
/// Development aid: renders a scripted walkthrough of the island (with a
/// simulated cursor) using the real renderer, springs and layout, and streams
/// the frames straight into ffmpeg (raw BGRA over stdin) as a lossless video.
/// README stills are saved as PNG. Usage:
///   WinIsland.exe --demo &lt;out.mkv&gt; &lt;assetsDir&gt; &lt;stillsDir&gt;
/// assetsDir holds cover-a.jpg, cover-b.jpg and wallpaper.jpg. build-demo.ps1
/// turns the video into the README GIF.
/// </summary>
internal static class Demo
{
    private const float S = 1.5f;          // render scale (crisp text)
    private const float FrameW = 720, FrameH = 430; // logical output size
    private const int Fps = 25;            // saved frames per second
    private const int Substeps = 2;        // simulation steps per saved frame

    public static void Run(string outVideo, string assetsDir, string stillsDir)
    {
        Directory.CreateDirectory(stillsDir);

        var state = Snapshot.BuildState();
        state.Calendar = new CalendarSnapshot(); // idle pill shows weather + clock
        state.Settings.Style = IslandStyle.Attached;

        var coverA = LoadImage(Path.Combine(assetsDir, "cover-a.jpg"));
        var coverB = LoadImage(Path.Combine(assetsDir, "cover-b.jpg"));
        using var wallpaper = LoadImage(Path.Combine(assetsDir, "wallpaper.jpg"));

        var trackA = Track("Neon Skyline", "Midnight Avenue", coverA, 243);
        var trackB = Track("Blue Hours", "Luna Drift", coverB, 211);
        state.Media = new MediaSnapshot();

        var renderer = new Renderer(state, new Snapshot.NoopActions());

        int ww = (int)(Layout.WinW * S), wh = (int)(Layout.WinH * S);
        int fw = (int)(FrameW * S), fh = (int)(FrameH * S);
        float winOffX = (FrameW - Layout.WinW) / 2f; // logical x of the window inside the frame
        using var win = SKSurface.Create(new SKImageInfo(ww, wh, SKColorType.Bgra8888, SKAlphaType.Premul));
        var frameInfo = new SKImageInfo(fw, fh, SKColorType.Bgra8888, SKAlphaType.Premul);
        var pixels = new byte[fw * fh * 4];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        using var frame = SKSurface.Create(frameInfo, handle.AddrOfPinnedObject(), fw * 4);

        // Resample the wallpaper once; every frame then starts from a plain copy.
        using var background = SKSurface.Create(frameInfo);
        using (var wp = new SKPaint { FilterQuality = SKFilterQuality.High })
            background.Canvas.DrawImage(wallpaper, Cover(wallpaper, fw, fh), wp);
        using var bgImage = background.Snapshot();

        var ffmpeg = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ffmpeg",
            Arguments = $"-y -loglevel error -f rawvideo -pix_fmt bgra -s {fw}x{fh} -r {Fps} -i - -c:v ffv1 \"{outVideo}\"",
            RedirectStandardInput = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("ffmpeg not found on PATH");
        var pipe = ffmpeg.StandardInput.BaseStream;

        // Same feel as attached mode in the app.
        var sw = new Spring(250, 19); var sh = new Spring(250, 18); var sExp = new Spring(220, 23);
        bool expanded = false;
        var (c0w, c0h) = Layout.Compact(state);
        sw.Value = sw.Target = c0w * S; sh.Value = sh.Target = c0h * S;

        // ---- script ----
        var cursor = new List<(double t, float x, float y)>();
        var clicks = new List<double>();
        var events = new List<(double t, Action a)>();
        void At(double t, Action a) => events.Add((t, a));
        void Move(double t, float x, float y) => cursor.Add((t, x, y));
        void Click(double t) => clicks.Add(t);

        float cx = FrameW / 2f;              // island center x (logical frame coords)
        float NavY(ViewKind v) => Layout.Expanded(StateFor(state, v)).h - 27;
        // Same tab list and bar geometry as the renderer's nav (Settings always last).
        var navTabs = AppSettings.ToggleableTabs.Where(v => state.Settings.EnabledTabs.Contains(v)).Append(ViewKind.Settings).ToList();
        float TabX(ViewKind v)
        {
            float barW = Layout.ExpandedW - 20;
            return cx - barW / 2 + barW / navTabs.Count * (navTabs.IndexOf(v) + 0.5f);
        }

        Move(0.0, 610, 330);
        At(1.4, () => state.Media = trackA);
        // Alerts expire on wall-clock time, which runs differently from the
        // simulated clock here, so the bubble is kept alive per frame instead.
        var nowPlaying = new AlertInfo
        {
            Icon = "\uE8D6", Title = trackA.Title, Subtitle = trackA.Artist,
            Image = trackA.Art, Accent = trackA.ArtColor ?? new SKColor(10, 132, 255),
        };
        (double from, double to) alertWindow = (1.4, 4.1);
        Move(4.3, 610, 330);
        Move(5.0, cx + 40, 22);               // onto the compact pill (hover swell)
        Click(5.35);
        At(5.35, () => { expanded = true; state.View = ViewKind.Music; });
        Move(6.1, cx + 20, 120);              // hover the scrubber
        Move(6.7, cx + 80, 112);
        Move(7.2, cx + 139, 122);             // "next"
        Click(7.45);
        At(7.45, () => { state.SkipDir = 1; state.SkipTicks = DateTime.UtcNow.Ticks; state.Media = trackB; });
        Move(8.6, TabX(ViewKind.Timer), NavY(ViewKind.Music));
        Click(8.85);
        At(8.85, () => { state.View = ViewKind.Timer; state.TimerRunning = true; });
        Move(10.0, TabX(ViewKind.Tasks), NavY(ViewKind.Timer));
        Click(10.25);
        At(10.25, () => { state.View = ViewKind.Tasks; state.TimerRunning = false; });
        Move(10.9, cx + 40, 130);             // hover a task row
        Move(11.5, TabX(ViewKind.Monitor), NavY(ViewKind.Tasks));
        Click(11.75);
        At(11.75, () => state.View = ViewKind.Monitor);
        Move(12.9, TabX(ViewKind.Settings), NavY(ViewKind.Monitor));
        Click(13.15);
        At(13.15, () => state.View = ViewKind.Settings);
        Move(13.8, cx + 30, 220);
        At(14.0, () => state.Scroll[(int)ViewKind.Settings] = 150 * S);
        At(14.5, () => state.Scroll[(int)ViewKind.Settings] = 330 * S);
        Move(15.3, cx + 30, 240);
        At(15.4, () => state.Scroll[(int)ViewKind.Settings] = 0);
        Move(15.9, TabX(ViewKind.Music), NavY(ViewKind.Settings));
        Click(16.15);
        At(16.15, () => state.View = ViewKind.Music);
        Move(17.0, 650, 360);                 // away from the island
        Click(17.25);
        At(17.25, () => expanded = false);
        Move(19.0, 650, 360);
        const double duration = 19.0;

        var stills = new Dictionary<double, string>
        {
            [3.0] = "now-playing", [4.6] = "compact-music", [6.9] = "music",
            [9.9] = "timer", [11.3] = "tasks", [12.8] = "system", [14.9] = "settings",
        };

        // ---- simulate ----
        double dt = 1.0 / (Fps * Substeps);
        double t = 0, clock = 100;
        int frameNo = 0, step = 0, nextEvent = 0;
        events.Sort((a, b) => a.t.CompareTo(b.t));
        double lastSecond = 0;

        while (t <= duration)
        {
            while (nextEvent < events.Count && events[nextEvent].t <= t) events[nextEvent++].a();
            if (t >= alertWindow.from && t < alertWindow.to) state.SetAlert(nowPlaying, 60000);
            else if (state.GetActiveAlert() != null) state.SetAlert(nowPlaying, -1);

            // Live data that ticks on its own.
            if (state.Media.HasSession) state.Media.PositionSec += dt;
            state.Media.PosTicks = DateTime.UtcNow.Ticks;
            if (t - lastSecond >= 1)
            {
                lastSecond = t;
                if (state.TimerRunning && state.TimerRemaining > 0) state.TimerRemaining--;
                TickMonitor(state);
            }

            // Cursor + hover/press, in window physical pixels.
            var (px, py) = CursorAt(cursor, t);
            bool down = clicks.Any(c => t >= c && t < c + 0.12);
            float wx = (px - winOffX) * S, wy = py * S;

            var (cw, ch) = Layout.Compact(state);
            var (ew, eh) = Layout.Expanded(state);
            float curW = (float)sw.Value, curH = (float)sh.Value;
            var pill = new SKRect(ww / 2f - curW / 2, 0, ww / 2f + curW / 2, curH);
            bool inside = pill.Contains(wx, wy);
            state.PointerInside = inside;
            state.PointerX = wx; state.PointerY = wy;
            state.PointerDown = down && inside;

            float tw = expanded ? ew : cw + (inside && state.GetActiveAlert() == null ? 14 : 0);
            float th = expanded ? eh : ch + (inside && state.GetActiveAlert() == null ? 5 : 0);
            sw.Target = tw * S; sh.Target = th * S; sExp.Target = expanded ? 1 : 0;
            sw.Step(dt); sh.Step(dt); sExp.Step(dt);

            clock += dt;
            if (step++ % Substeps != 0) { t += dt; continue; }

            // Render the island window, then composite over the wallpaper.
            var rect = new SKRect(ww / 2f - (float)sw.Value / 2, 0, ww / 2f + (float)sw.Value / 2, (float)sh.Value);
            renderer.Render(win.Canvas, rect, S, (float)sExp.Value, new List<HitRegion>(), clock,
                new SKSize(cw * S, ch * S), new SKSize(ew * S, eh * S));
            win.Canvas.Flush();

            var fc = frame.Canvas;
            fc.DrawImage(bgImage, 0, 0);
            using (var island = win.Snapshot())
                fc.DrawImage(island, winOffX * S, 0);
            DrawCursor(fc, px * S, py * S, clicks, t);
            fc.Flush();

            // The frame is opaque (wallpaper), so premultiplied BGRA is plain BGRA.
            pipe.Write(pixels, 0, pixels.Length);
            foreach (var (st, name) in stills)
                if (Math.Abs(t - st) < 0.5 / Fps)
                    using (var img = frame.Snapshot())
                        Save(img, Path.Combine(stillsDir, name + ".png"));
            frameNo++;
            t += dt;
        }

        pipe.Close();
        ffmpeg.WaitForExit();
        Console.WriteLine($"Wrote {frameNo} frames to {Path.GetFullPath(outVideo)} (ffmpeg exit {ffmpeg.ExitCode})");

        // ---- extra stills: tabs the walkthrough doesn't visit ----
        void Still(string name, bool open, Action setup)
        {
            setup();
            var (scw, sch) = Layout.Compact(state);
            var (sew, seh) = Layout.Expanded(state);
            float w = (open ? sew : scw) * S, h = (open ? seh : sch) * S;
            var r = new SKRect(ww / 2f - w / 2, 0, ww / 2f + w / 2, h);
            // A second of frames so the renderer's own easing settles.
            for (int i = 0; i < 50; i++)
            {
                clock += 0.02;
                if (state.Media.HasSession) state.Media.PosTicks = DateTime.UtcNow.Ticks;
                win.Canvas.Clear(SKColors.Transparent);
                renderer.Render(win.Canvas, r, S, open ? 1 : 0, new List<HitRegion>(), clock,
                    new SKSize(scw * S, sch * S), new SKSize(sew * S, seh * S));
            }
            win.Canvas.Flush();
            var fc = frame.Canvas;
            fc.DrawImage(bgImage, 0, 0);
            using (var island = win.Snapshot()) fc.DrawImage(island, winOffX * S, 0);
            fc.Flush();
            using var img = frame.Snapshot();
            Save(img, Path.Combine(stillsDir, name + ".png"));
        }

        state.PointerInside = false;
        state.PointerX = state.PointerY = -1000;
        state.Media = trackB;
        state.Media.PositionSec = 80;

        var lrc = "[00:30.10] Waiting in a car\n[00:34.37] Waiting for a ride in the dark\n[00:38.88] The night city grows\n"
            + "[00:43.33] Look at the horizon glow\n[01:14.23] Waiting in a car\n[01:18.88] Waiting for a ride in the dark\n"
            + "[01:23.26] Drinking in the lounge\n[01:27.82] Following the neon signs\n[01:32.47] Waiting for a roar\n";
        Still("lyrics", true, () =>
        {
            state.View = ViewKind.Music;
            state.Lyrics = new LyricsSnapshot { Key = trackB.ArtKey, Status = LyricsStatus.Synced, Lines = LyricsService.ParseLrc(lrc) };
            state.LyricsOpen = true;
            state.Media.IsPlaying = false;
        });
        Still("compact-lyrics", false, () => { state.Media.IsPlaying = true; });
        state.LyricsOpen = false;
        state.Lyrics = new LyricsSnapshot();

        Still("agenda", true, () =>
        {
            // Fixed times, so the still reads the same whatever time it's rendered.
            var tomorrow = DateTime.Today.AddDays(1);
            state.View = ViewKind.Agenda;
            state.Calendar = new CalendarSnapshot
            {
                Status = CalendarStatus.Ok, LastSync = DateTime.Now,
                Events = new List<CalendarEvent>
                {
                    new() { Title = "Aniversário da Ana", Start = DateTime.Today, End = tomorrow, AllDay = true },
                    new() { Title = "Design review", Location = "Google Meet", Start = tomorrow.AddHours(9.5), End = tomorrow.AddHours(10.25) },
                    new() { Title = "Almoço com cliente", Location = "Restaurante Fasano", Start = tomorrow.AddHours(12.5), End = tomorrow.AddHours(14) },
                    new() { Title = "Planejamento da sprint", Location = "Sala 3", Start = tomorrow.AddHours(15), End = tomorrow.AddHours(16) },
                },
            };
        });
        state.Calendar = new CalendarSnapshot();
        Still("clipboard", true, () => state.View = ViewKind.Clipboard);
        Still("notifications", true, () => state.View = ViewKind.Notifications);

        var alert = new AlertInfo
        {
            Title = "Ana Souza", Subtitle = "Bora almoçar hoje? Tô saindo agora",
            Image = NotificationService.Monogram("WhatsApp"), AppIcon = true, Accent = new SKColor(48, 209, 88),
        };
        Still("compact-notification", false, () => state.SetAlert(alert, 60000));
        state.SetAlert(alert, -1);

        Still("tray", true, () =>
        {
            state.View = ViewKind.Tray;
            state.Tray = new TrayStore(() => { }, persist: false);
            string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
            state.Tray.Add(new[] { "README.md", "WinIsland\\demo\\assets\\cover-a.jpg", "WinIsland\\demo\\assets\\cover-b.jpg",
                "WinIsland\\logo.ico", "installer", "build-release.ps1" }.Select(p => Path.Combine(root, p)).Reverse());
            Thread.Sleep(1500); // thumbnails load in the background
        });
        Still("incoming", true, () => state.Incoming = new IncomingRequest
        {
            From = "Galaxy S23 do Gui", FileCount = 3, TotalBytes = 4_400_000, FirstName = "IMG_20261213_1830.jpg", Via = "Quick Share", Pin = "9250",
            Names = new List<string> { "IMG_20261213_1830.jpg", "VID_20261213_1832.mp4", "Comprovante.pdf" }, CreatedUtc = DateTime.UtcNow.AddSeconds(-6),
        });
        state.Incoming = null;

        Still("assistant", true, () =>
        {
            state.View = ViewKind.Assistant;
            state.Ai = new AiSnapshot
            {
                Messages = new[]
                {
                    new AiMessage(true, "Como faço pra listar arquivos grandes no PowerShell?"),
                    new AiMessage(false, "Use o **Get-ChildItem** com `-Recurse` e ordene pelo tamanho:\n\n```powershell\nGet-ChildItem -Recurse -File |\n  Sort-Object Length -Descending |\n  Select-Object -First 10 Name, Length\n```\n\n- `-File` ignora pastas\n- `-First 10` mostra os *10 maiores*"),
                },
            };
        });
        state.Ai = new AiSnapshot();
        handle.Free();
        Console.WriteLine("Wrote stills to " + Path.GetFullPath(stillsDir));
    }

    private static AppState StateFor(AppState s, ViewKind v)
    {
        var tmp = new AppState { View = v };
        tmp.Settings = s.Settings;
        return tmp;
    }

    private static MediaSnapshot Track(string title, string artist, SKImage art, double dur) => new()
    {
        HasSession = true, IsPlaying = true, Title = title, Artist = artist,
        ArtKey = title + "|" + artist, Art = art, ArtColor = MediaService.ExtractVividColor(art),
        PositionSec = 48, DurationSec = dur, PosTicks = DateTime.UtcNow.Ticks, SourceApp = "Spotify.exe",
    };

    private static void TickMonitor(AppState s)
    {
        var m = s.Monitor;
        var rnd = Random.Shared;
        float[] Shift(float[] a, float v) { var n = new float[a.Length]; Array.Copy(a, 1, n, 0, a.Length - 1); n[^1] = v; return n; }
        float cpu = Math.Clamp(m.CpuPercent + rnd.Next(-6, 7), 8, 60);
        float down = (float)(rnd.NextDouble() * 1_400_000);
        float up = (float)(rnd.NextDouble() * 180_000);
        s.Monitor = new MonitorSnapshot
        {
            HasData = true, CpuPercent = cpu, RamPercent = m.RamPercent, RamUsedGb = m.RamUsedGb, RamTotalGb = m.RamTotalGb,
            NetDownBps = down, NetUpBps = up,
            CpuHistory = Shift(m.CpuHistory, cpu), RamHistory = m.RamHistory,
            DownHistory = Shift(m.DownHistory, down), UpHistory = Shift(m.UpHistory, up),
        };
    }

    private static (float x, float y) CursorAt(List<(double t, float x, float y)> path, double t)
    {
        if (t <= path[0].t) return (path[0].x, path[0].y);
        for (int i = 1; i < path.Count; i++)
        {
            if (t > path[i].t) continue;
            var (t0, x0, y0) = path[i - 1];
            var (t1, x1, y1) = path[i];
            float k = (float)((t - t0) / Math.Max(1e-6, t1 - t0));
            k = k * k * (3 - 2 * k); // smoothstep: eases in and out like a hand
            return (x0 + (x1 - x0) * k, y0 + (y1 - y0) * k);
        }
        return (path[^1].x, path[^1].y);
    }

    /// <summary>macOS-like arrow cursor with a click ripple.</summary>
    private static void DrawCursor(SKCanvas c, float x, float y, List<double> clicks, double t)
    {
        foreach (var ct in clicks)
        {
            double age = t - ct;
            if (age < 0 || age > 0.35) continue;
            float k = (float)(age / 0.35);
            using var rp = new SKPaint
            {
                IsAntialias = true, IsStroke = true, StrokeWidth = 2 * S,
                Color = SKColors.White.WithAlpha((byte)(200 * (1 - k))),
            };
            c.DrawCircle(x, y, (6 + 14 * k) * S, rp);
        }

        using var path = new SKPath();
        float u = S * 1.05f;
        path.MoveTo(x, y);
        path.LineTo(x, y + 17 * u);
        path.LineTo(x + 4.2f * u, y + 13.2f * u);
        path.LineTo(x + 7 * u, y + 19.5f * u);
        path.LineTo(x + 9.6f * u, y + 18.4f * u);
        path.LineTo(x + 6.9f * u, y + 12.2f * u);
        path.LineTo(x + 12.2f * u, y + 12.2f * u);
        path.Close();
        using (var sh = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 90), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 2 * S) })
        {
            c.Save(); c.Translate(1 * S, 2 * S); c.DrawPath(path, sh); c.Restore();
        }
        using (var fill = new SKPaint { IsAntialias = true, Color = SKColors.White })
            c.DrawPath(path, fill);
        using (var stroke = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1.2f * S, Color = SKColors.Black, StrokeJoin = SKStrokeJoin.Round })
            c.DrawPath(path, stroke);
    }

    private static SKRect Cover(SKImage img, float w, float h)
    {
        // Zoom in and frame the brighter middle band of the wallpaper so the
        // black island reads clearly against it.
        float k = Math.Max(w / img.Width, h / img.Height) * 1.45f;
        float iw = img.Width * k, ih = img.Height * k;
        float top = -ih * 0.26f;
        return new SKRect((w - iw) / 2, top, (w + iw) / 2, top + ih);
    }

    private static SKImage LoadImage(string path)
    {
        using var data = SKData.Create(path) ?? throw new FileNotFoundException(path);
        return SKImage.FromEncodedData(data) ?? throw new InvalidDataException(path);
    }

    private static void Save(SKImage img, string path)
    {
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }
}
