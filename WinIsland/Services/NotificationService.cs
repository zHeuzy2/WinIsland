using SkiaSharp;
using Windows.Storage.Streams;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace WinIsland.Services;

/// <summary>
/// Surfaces incoming Windows toast notifications as island alerts via
/// UserNotificationListener, with the sending app's own icon. Degrades
/// gracefully if access is denied (common for unpackaged dev builds).
/// </summary>
public sealed class NotificationService
{
    private readonly AppState _state;
    private readonly Action _notify;
    private readonly HashSet<uint> _seen = new();
    private bool _primed;

    public NotificationService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
    }

    public void Start() => _ = LoopAsync();

    private async Task LoopAsync()
    {
        UserNotificationListener listener;
        try
        {
            listener = UserNotificationListener.Current;
            var status = await listener.RequestAccessAsync();
            if (status != UserNotificationListenerAccessStatus.Allowed)
            {
                _state.NotifDenied = true;
                _notify();
                return; // graceful fallback: music/timer alerts still work
            }
        }
        catch { _state.NotifDenied = true; return; }

        while (true)
        {
            try { await PollAsync(listener); }
            catch { }
            await Task.Delay(1500);
        }
    }

    private async Task PollAsync(UserNotificationListener listener)
    {
        var notifications = await listener.GetNotificationsAsync(NotificationKinds.Toast);
        var current = new HashSet<uint>();

        foreach (var un in notifications)
        {
            uint id = un.Id;
            current.Add(id);
            // The first pass only learns what's already in the notification center.
            if (!_primed || _seen.Contains(id)) continue;

            string app = "", aumid = "";
            try { app = Renderer.StripInvisible(un.AppInfo?.DisplayInfo?.DisplayName ?? ""); } catch { }
            try { aumid = un.AppInfo?.AppUserModelId ?? ""; } catch { }

            string title = "", body = "";
            try
            {
                var binding = un.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (binding != null)
                {
                    var texts = binding.GetTextElements();
                    if (texts.Count > 0) title = Renderer.StripInvisible(texts[0].Text ?? "");
                    if (texts.Count > 1)
                        body = Renderer.StripInvisible(string.Join(" ", texts.Skip(1).Select(t => t.Text)));
                }
            }
            catch { }

            var icon = await IconAsync(un, aumid, app);
            string shownTitle = string.IsNullOrEmpty(title) ? (string.IsNullOrEmpty(app) ? "Notificação" : app) : title;
            string shownBody = string.IsNullOrEmpty(body) ? app : body;
            if (_state.Settings.EnabledTabs.Contains(ViewKind.Notifications))
                _state.Notifications?.Add(app, aumid, shownTitle, body);
            _state.SetAlert(new AlertInfo
            {
                Icon = "\uEA8F",
                Title = shownTitle,
                Subtitle = shownBody,
                Accent = (icon != null ? MediaService.ExtractVividColor(icon) : null) ?? new SKColor(10, 132, 255),
                Image = icon,
                AppIcon = icon != null,
                OnClick = aumid.Length > 0 ? () => AppLauncher.Activate(aumid) : null,
            }, 5000);
            _notify();
        }

        _primed = true;
        _seen.RemoveWhere(id => !current.Contains(id));
        foreach (var id in current) _seen.Add(id);
    }

    /// <summary>The app's logo from its registration, or a letter monogram when it has none.</summary>
    private async Task<SKImage?> IconAsync(UserNotification un, string aumid, string app)
    {
        string key = NotificationHistory.IconKey(aumid, app);
        var cache = _state.Notifications;
        if (cache != null && cache.TryGetIcon(key, out var cached)) return cached ?? Monogram(app);

        // The shell renders the same icon Start shows, for packaged and classic apps
        // alike; WinRT's logo is the fallback (it's empty for classic desktop apps).
        SKImage? img = aumid.Length > 0 ? await ShellIcon.FromAumidAsync(aumid, 64) : null;
        if (img == null)
        {
            try
            {
                var logo = un.AppInfo?.DisplayInfo?.GetLogo(new Windows.Foundation.Size(64, 64));
                if (logo != null) img = await LoadAsync(logo);
            }
            catch { img = null; }
        }
        cache?.PutIcon(key, img);
        return img ?? Monogram(app);
    }

    private static async Task<SKImage?> LoadAsync(RandomAccessStreamReference reference)
    {
        using var stream = await reference.OpenReadAsync();
        uint size = (uint)stream.Size;
        if (size == 0) return null;
        var reader = new DataReader(stream);
        await reader.LoadAsync(size);
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        return SKImage.FromEncodedData(bytes);
    }

    private static readonly SKColor[] MonoColors =
    {
        new(10, 132, 255), new(48, 209, 88), new(255, 159, 10), new(255, 55, 95),
        new(191, 90, 242), new(64, 200, 224), new(94, 92, 230), new(255, 69, 58),
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SKImage> _monograms = new();

    /// <summary>First letter of the app name on a colored rounded square (iOS-style fallback). Thread-safe.</summary>
    internal static SKImage? Monogram(string app)
    {
        string name = string.IsNullOrWhiteSpace(app) ? "?" : app.Trim();
        if (_monograms.TryGetValue(name, out var m)) return m;
        try
        {
            const int N = 64;
            using var surf = SKSurface.Create(new SKImageInfo(N, N, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surf == null) return null;
            int h = 0;
            foreach (char ch in name) h = h * 31 + ch;
            var color = MonoColors[(h & 0x7fffffff) % MonoColors.Length];
            using (var bg = new SKPaint { IsAntialias = true })
            {
                bg.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, N),
                    new[] { color.WithAlpha(255), new SKColor((byte)(color.Red * 0.75), (byte)(color.Green * 0.75), (byte)(color.Blue * 0.75)) },
                    null, SKShaderTileMode.Clamp);
                surf.Canvas.DrawRoundRect(new SKRect(0, 0, N, N), 15, 15, bg);
            }
            using var tf = SKTypeface.FromFamilyName("Segoe UI Variable Display", SKFontStyleWeight.SemiBold,
                SKFontStyleWidth.Normal, SKFontStyleSlant.Upright) ?? SKTypeface.Default;
            using var tp = new SKPaint { IsAntialias = true, Color = SKColors.White, Typeface = tf, TextSize = 32, TextAlign = SKTextAlign.Center };
            string letter = char.ToUpperInvariant(name[0]).ToString();
            var bounds = new SKRect();
            tp.MeasureText(letter, ref bounds);
            surf.Canvas.DrawText(letter, N / 2f, N / 2f - bounds.MidY, tp);
            m = surf.Snapshot();
            if (_monograms.Count > 32) _monograms.Clear();
            _monograms[name] = m;
            return m;
        }
        catch { return null; }
    }
}
