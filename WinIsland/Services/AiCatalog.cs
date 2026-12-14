using System.Text.Json.Serialization;

namespace WinIsland.Services;

/// <summary>
/// Where the assistant's answers come from. The names are persisted (string
/// enum in settings.json), so existing values must keep their names.
/// </summary>
public enum AiProvider { Claude, Codex, Api, Antigravity, OpenCode, Gemini, Acp }

/// <summary>How WinIsland talks to a service.</summary>
public enum AiKind
{
    /// <summary>A CLI with its own one-shot JSON output (Claude Code, Codex).</summary>
    Cli,
    /// <summary>An Agent Client Protocol server over stdio (agy acp, opencode acp…).</summary>
    Acp,
    /// <summary>An OpenAI- or Anthropic-compatible HTTP API.</summary>
    Api,
}

/// <summary>Static facts about one service: how to start it, log in and keep accounts apart.</summary>
public sealed record AiServiceInfo(
    AiProvider Provider,
    string Name,
    AiKind Kind,
    /// <summary>Executable looked up on PATH (empty for the API and the custom ACP command).</summary>
    string Exe,
    string[] Args,
    /// <summary>Arguments that sign in, run in a terminal window (null = just open the CLI).</summary>
    string[]? LoginArgs,
    /// <summary>Environment variable an account's API key goes into (null = the service has none).</summary>
    string? KeyEnv,
    string Glyph,
    uint Color)
{
    public bool UsesProcess => Kind != AiKind.Api;
}

public static class AiCatalog
{
    /// <summary>Display order in the assistant settings.</summary>
    public static readonly AiServiceInfo[] All =
    {
        new(AiProvider.Claude, "Claude Code", AiKind.Cli, "claude", Array.Empty<string>(), Array.Empty<string>(), "ANTHROPIC_API_KEY", "\uE99A", 0xFFD97757),
        new(AiProvider.Codex, "Codex", AiKind.Cli, "codex", Array.Empty<string>(), new[] { "login" }, "CODEX_API_KEY", "\uE943", 0xFF10A37F),
        new(AiProvider.Antigravity, "Antigravity", AiKind.Acp, "agy", new[] { "acp" }, new[] { "login" }, "GEMINI_API_KEY", "\uE945", 0xFF4285F4),
        new(AiProvider.OpenCode, "OpenCode", AiKind.Acp, "opencode", new[] { "acp" }, new[] { "auth", "login" }, null, "\uE756", 0xFF6E6E73),
        new(AiProvider.Gemini, "Gemini CLI", AiKind.Acp, "gemini", new[] { "--acp" }, Array.Empty<string>(), "GEMINI_API_KEY", "\uE734", 0xFF8E75FF),
        new(AiProvider.Api, "API", AiKind.Api, "", Array.Empty<string>(), null, null, "\uE774", 0xFF0A84FF),
        new(AiProvider.Acp, "ACP", AiKind.Acp, "", Array.Empty<string>(), null, null, "\uE71D", 0xFF5E5CE6),
    };

    public static AiServiceInfo Get(AiProvider p) => All.FirstOrDefault(s => s.Provider == p) ?? All[0];

    /// <summary>Folder that holds an isolated account's own login and settings.</summary>
    public static string AccountDir(string id) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinIsland", "accounts", id);

    /// <summary>
    /// Points a CLI at an isolated account's folder. Each CLI keeps its login
    /// under a folder it can be told about; the ones without a dedicated
    /// variable read the home folder, so that is moved instead.
    /// </summary>
    public static void Isolate(AiProvider p, string dir, IDictionary<string, string?> env)
    {
        switch (p)
        {
            case AiProvider.Claude: env["CLAUDE_CONFIG_DIR"] = dir; break;
            case AiProvider.Codex: env["CODEX_HOME"] = dir; break;
            case AiProvider.OpenCode: env["XDG_DATA_HOME"] = Path.Combine(dir, "data"); break;
            default:
                env["USERPROFILE"] = dir;
                env["HOME"] = dir;
                break;
        }
    }

    /// <summary>The synthesized "this PC's login" account a CLI service has until accounts are added.</summary>
    public static AiAccount DefaultAccount(AiProvider p) =>
        new() { Id = "pc-" + p.ToString().ToLowerInvariant(), Provider = p, Name = "", Isolated = false };

    /// <summary>Accounts of a service in pool order. CLI services always have at least the PC's own login.</summary>
    public static List<AiAccount> AccountsFor(AppSettings s, AiProvider p)
    {
        var list = s.AiAccounts.Where(a => a.Provider == p).ToList();
        if (list.Count == 0 && Get(p).Kind != AiKind.Api) list.Add(DefaultAccount(p));
        return list;
    }

    public static AiAccount? ActiveAccount(AppSettings s, AiProvider p)
    {
        var list = AccountsFor(s, p);
        s.AiActive.TryGetValue(p.ToString(), out var id);
        return list.FirstOrDefault(a => a.Id == id) ?? list.FirstOrDefault();
    }

    /// <summary>Label shown for an account ("Este PC" for the unnamed PC login).</summary>
    public static string DisplayName(AiAccount a, int index)
    {
        if (!string.IsNullOrWhiteSpace(a.Name)) return a.Name.Trim();
        if (!a.Isolated && a.Provider != AiProvider.Api) return Loc.T("ai.acc.pc");
        return string.Format(Loc.T("ai.acc.n"), index + 1);
    }

    /// <summary>
    /// Splits a command line into the program and its arguments (double
    /// quotes group words). Used for the custom ACP command.
    /// </summary>
    public static (string exe, List<string> args) SplitCommand(string line)
    {
        var parts = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        foreach (char c in line.Trim())
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (sb.Length > 0 || any) { parts.Add(sb.ToString()); sb.Clear(); any = false; }
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0 || any) parts.Add(sb.ToString());
        if (parts.Count == 0) return ("", new List<string>());
        return (parts[0], parts.Skip(1).ToList());
    }
}

/// <summary>
/// One account in a service's pool. CLI/ACP accounts are either the PC's own
/// login or an isolated profile folder signed in separately (optionally with an
/// API key); API accounts carry their own URL, key and model.
/// </summary>
public sealed class AiAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public AiProvider Provider { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Uses its own profile folder (<see cref="AiCatalog.AccountDir"/>) instead of the PC's login.</summary>
    public bool Isolated { get; set; }
    /// <summary>API key encrypted with DPAPI for the current Windows user (base64).</summary>
    public string Key { get; set; } = "";

    // ---- API accounts ----
    public string ApiUrl { get; set; } = "";
    public string ApiModel { get; set; } = "";
    /// <summary>Chat route detected for <see cref="RouteUrl"/>.</summary>
    public string RouteUrl { get; set; } = "";
    public string RouteBase { get; set; } = "";
    public bool RouteAnthropic { get; set; }
    public bool RouteBearer { get; set; }

    [JsonIgnore]
    public bool IsDefault => Id.StartsWith("pc-", StringComparison.Ordinal);
}
