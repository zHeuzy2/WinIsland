namespace WinIsland;

/// <summary>
/// Tiny append-only error log at %LocalAppData%\WinIsland\errors.log, for
/// failures that are otherwise swallowed (kept under ~256 KB).
/// </summary>
internal static class ErrorLog
{
    private static readonly object Gate = new();

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinIsland", "errors.log");

    public static void Write(string context, Exception ex)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 256 * 1024) fi.Delete();
                var msg = new System.Text.StringBuilder($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {context}: ");
                for (var e = ex; e != null; e = e.InnerException)
                    msg.Append(e == ex ? "" : " <- ").Append(e.GetType().Name).Append(": ").Append(e.Message);
                File.AppendAllText(FilePath, msg + Environment.NewLine);
            }
        }
        catch { }
    }

    /// <summary>A plain trace line (protocol steps worth seeing when something fails).</summary>
    public static void Info(string context, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 256 * 1024) fi.Delete();
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {context}: {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
