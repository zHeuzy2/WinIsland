using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WinIsland.Services;

public enum AiStatus { Idle, Thinking, Streaming, Error }

/// <summary>One chat message. <see cref="Label"/> is a short display text for quick actions.</summary>
public sealed record AiMessage(bool User, string Text, string? Label = null);

/// <summary>Immutable view of the chat, swapped whole so the renderer reads it without locks.</summary>
public sealed class AiSnapshot
{
    public AiMessage[] Messages { get; init; } = Array.Empty<AiMessage>();
    /// <summary>Assistant text received so far for the running request.</summary>
    public string Partial { get; init; } = "";
    public AiStatus Status { get; init; }
    public string? Error { get; init; }
    /// <summary>Short status under "Thinking" (e.g. the pool moved to another account).</summary>
    public string? Note { get; init; }
    public bool Busy => Status is AiStatus.Thinking or AiStatus.Streaming;
}

/// <summary>
/// The island's AI assistant. Talks to a CLI the user already has installed
/// and signed in (Claude Code and Codex with their own one-shot JSON output;
/// Antigravity, OpenCode, Gemini CLI or any other agent over the Agent Client
/// Protocol), or to any OpenAI- or Anthropic-compatible chat API. Each request
/// sends the recent conversation, so the agents need no session state.
///
/// Every service has a pool of accounts: when one hits a usage limit or loses
/// its login, the request moves on to the next account (if enabled) and the
/// tired one rests for a while.
/// </summary>
public sealed class AiService
{
    private readonly AppState _state;
    private readonly Action _notify;
    private readonly object _lock = new();
    private readonly List<AiMessage> _messages = new();
    private readonly ConcurrentDictionary<string, DateTime> _cooldown = new();
    private CancellationTokenSource? _cts;
    private Process? _proc;

    /// <summary>How long an account that hit a limit (or lost its login) is skipped by the pool.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinIsland");
    private static string ChatFile => Path.Combine(Dir, "assistant.json");
    /// <summary>Empty working folder for the agents, so no project files or instructions get picked up.</summary>
    private static string WorkDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinIsland", "assistant");

    /// <summary>Raised on the worker thread when an answer finishes (text) or fails (null).</summary>
    public event Action<string?>? Finished;

    /// <summary>Raised (worker thread) when the chat route of an API account was found: (account id, url, route).</summary>
    public event Action<string, string, ApiRoute>? RouteDetected;

    /// <summary>Raised (worker thread) when the pool answered with another account: (service, account id).</summary>
    public event Action<AiProvider, string>? AccountSwitched;

    public AiService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
        LoadChat();
        Publish(AiStatus.Idle, "", null);
    }

    // =====================================================================
    // Models
    // =====================================================================

    private int _modelsGen;

    /// <summary>
    /// Lists the models of the selected service into AppState.AiModels, in the
    /// background (a newer call wins). APIs: finds the chat route (OpenAI or
    /// Anthropic) and reads /models. ACP agents: opens a session, which costs no
    /// tokens, and reads the models it offers. The other CLIs list none.
    /// </summary>
    public void RefreshModels()
    {
        var cfg = AiConfig.From(_state.Settings);
        int gen = Interlocked.Increment(ref _modelsGen);
        var acc = cfg.Accounts.FirstOrDefault();
        bool api = cfg.Info.Kind == AiKind.Api;
        if (cfg.Info.Kind == AiKind.Cli || acc == null || (api && string.IsNullOrWhiteSpace(acc.ApiUrl)))
        {
            _state.AiModels = Array.Empty<string>();
            _state.AiModelsStatus = "";
            _notify();
            return;
        }
        _state.AiModels = Array.Empty<string>();
        _state.AiModelsStatus = Loc.T(api && acc.Route == null ? "ai.route.testing" : "ai.models.loading");
        _notify();
        _ = Task.Run(async () =>
        {
            string[] list = Array.Empty<string>();
            string status;
            ApiRoute? route = acc.Route;
            try
            {
                if (!api)
                {
                    list = await ListAcpModels(cfg, acc);
                    status = list.Length == 0 ? Loc.T("ai.models.acpnone") : string.Format(Loc.T("ai.models.count"), list.Length);
                }
                else
                {
                    if (route == null)
                    {
                        route = await DetectRoute(acc.ApiUrl, acc.Key, CancellationToken.None);
                        if (gen != Volatile.Read(ref _modelsGen)) return;
                        if (route != null) RouteDetected?.Invoke(acc.Id, acc.ApiUrl, route);
                    }
                    if (route == null) status = Loc.T("ai.route.none");
                    else
                    {
                        if (gen == Volatile.Read(ref _modelsGen))
                        {
                            _state.AiModelsStatus = RouteName(route) + " · " + Loc.T("ai.models.loading");
                            _notify();
                        }
                        list = await FetchModels(route, acc.Key);
                        status = RouteName(route) + " · " + (list.Length == 0 ? Loc.T("ai.models.none") : string.Format(Loc.T("ai.models.count"), list.Length));
                    }
                }
            }
            catch (Exception ex)
            {
                status = (route != null ? RouteName(route) + " · " : "") + Loc.T("ai.models.failed") + ": " + Shorten(ex.Message);
                ErrorLog.Info("assistant", "models: " + ex.Message);
            }
            if (gen != Volatile.Read(ref _modelsGen)) return; // settings changed meanwhile
            _state.AiModels = list;
            _state.AiModelsStatus = status;
            _notify();
        });
    }

    private static string RouteName(ApiRoute r) => r.Anthropic ? "Anthropic" : "OpenAI";

    /// <summary>Forgets the listed models (another service or account was picked); a running listing is dropped.</summary>
    public void ResetModels()
    {
        Interlocked.Increment(ref _modelsGen);
        _state.AiModels = Array.Empty<string>();
        _state.AiModelsStatus = "";
        _notify();
    }

    /// <summary>
    /// Tries the chat endpoints the URL could mean ({url}/v1 or {url}, with
    /// /chat/completions or /messages) with an empty POST, which costs no
    /// tokens: a missing route answers 404, a real one 400/401 with its own
    /// error format. The best match wins.
    /// </summary>
    private static async Task<ApiRoute?> DetectRoute(string url, string key, CancellationToken ct)
    {
        string u = url.Trim().TrimEnd('/');
        foreach (var tail in new[] { "/chat/completions", "/messages", "/models" })
            if (u.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) { u = u[..^tail.Length]; break; }
        if (!Uri.TryCreate(u, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException(Loc.T("ai.err.badurl"));

        var bases = new List<string>();
        bool versioned = System.Text.RegularExpressions.Regex.IsMatch(u, @"/v\d+[a-z0-9]*(/openai)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!versioned) bases.Add(u + "/v1");
        bases.Add(u);

        var probes = new List<Task<(ApiRoute route, int score)>>();
        foreach (var b in bases)
        {
            probes.Add(Probe(new ApiRoute(b, false, false), key, ct));
            probes.Add(Probe(new ApiRoute(b, true, false), key, ct));
        }
        var results = await Task.WhenAll(probes);
        var best = results.Where(r => r.score > 0).OrderByDescending(r => r.score).Select(r => r.route).FirstOrDefault();
        if (best == null) return null;

        // Some Anthropic-style proxies want the key as a Bearer token instead of x-api-key.
        if (best.Anthropic && !string.IsNullOrEmpty(key))
        {
            var (code, _) = await PostEmpty(best, key, ct);
            if (code is 401 or 403)
            {
                var bearer = best with { Bearer = true };
                var (code2, _) = await PostEmpty(bearer, key, ct);
                if (code2 is not (401 or 403 or 404 or 405 or 0)) best = bearer;
            }
        }
        return best;
    }

    private static async Task<(ApiRoute, int)> Probe(ApiRoute r, string key, CancellationToken ct)
    {
        var (code, body) = await PostEmpty(r, key, ct);
        if (code is 0 or 404 or 405 or 501) return (r, 0);
        int score = 1;
        if (code is 400 or 422) score++;          // the route read the request
        var j = ParseJson(body) as JsonObject;
        bool anthropicShape = Str(j?["type"]) == "error" && j?["error"] is JsonObject;
        bool openaiShape = j?["error"] is JsonObject && j?["type"] == null;
        if (r.Anthropic && anthropicShape) score += 2;
        if (!r.Anthropic && openaiShape) score += 1;
        if (r.Anthropic && openaiShape) score -= 1;
        return (r, Math.Max(score, 1));
    }

    private static async Task<(int code, string body)> PostEmpty(ApiRoute r, string key, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, r.ChatUrl)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            AddAuth(req, r, key);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await Http.SendAsync(req, cts.Token);
            return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(cts.Token));
        }
        catch { return (0, ""); }
    }

    private static void AddAuth(HttpRequestMessage req, ApiRoute r, string key)
    {
        if (r.Anthropic)
        {
            req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            if (string.IsNullOrEmpty(key)) return;
            if (r.Bearer) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            else req.Headers.TryAddWithoutValidation("x-api-key", key);
        }
        else if (!string.IsNullOrEmpty(key))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
    }

    private static async Task<string[]> FetchModels(ApiRoute route, string key)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, route.Base + "/models");
        AddAuth(req, route, key);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var resp = await Http.SendAsync(req, cts.Token);
        string text = await resp.Content.ReadAsStringAsync(cts.Token);
        var root = ParseJson(text);
        if (!resp.IsSuccessStatusCode)
        {
            string msg = Str((root as JsonObject)?["error"]?["message"]);
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}" + (msg.Length > 0 ? " " + msg : ""));
        }
        // OpenAI style {"data":[{"id":...}]}, Ollama native {"models":[{"name":...}]}, or a bare array.
        JsonArray? arr = root switch
        {
            JsonArray a => a,
            JsonObject o => (o["data"] ?? o["models"]) as JsonArray,
            _ => null,
        };
        if (arr == null) throw new InvalidOperationException(Loc.T("ai.models.badjson"));
        var ids = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in arr)
        {
            string id = item is JsonValue ? Str(item) : Str(item?["id"]);
            if (id.Length == 0) id = Str(item?["name"]);
            if (id.StartsWith("models/")) id = id[7..]; // Gemini
            if (id.Length > 0) ids.Add(id);
        }
        return ids.ToArray();
    }

    // =====================================================================
    // Public API (UI thread)
    // =====================================================================

    public void Send(string text, string? label = null)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        lock (_lock)
        {
            if (_cts != null) return; // one request at a time
            _messages.Add(new AiMessage(true, text, label));
            _cts = new CancellationTokenSource();
        }
        SaveChat();
        var cfg = AiConfig.From(_state.Settings);
        var history = Snapshot();
        var ct = _cts.Token;
        Publish(AiStatus.Thinking, "", null);
        _ = Task.Run(() => RunAsync(cfg, history, ct));
    }

    /// <summary>Re-sends the last user message after an error.</summary>
    public void Retry()
    {
        AiMessage? last;
        lock (_lock)
        {
            if (_cts != null || _messages.Count == 0 || !_messages[^1].User) return;
            last = _messages[^1];
            _messages.RemoveAt(_messages.Count - 1);
        }
        Send(last.Text, last.Label);
    }

    public void Cancel()
    {
        CancellationTokenSource? cts;
        lock (_lock) cts = _cts;
        cts?.Cancel();
        KillProcess();
    }

    public void NewChat()
    {
        Cancel();
        lock (_lock) _messages.Clear();
        SaveChat();
        Publish(AiStatus.Idle, "", null);
    }

    public string? LastAnswer()
    {
        lock (_lock)
            for (int i = _messages.Count - 1; i >= 0; i--)
                if (!_messages[i].User) return _messages[i].Text;
        return null;
    }

    /// <summary>The user picked this account: it gets another chance right away.</summary>
    public void ClearCooldown(string accountId)
    {
        if (_cooldown.TryRemove(accountId, out _)) PublishCooldowns();
    }

    /// <summary>Path of the service's program, or null when it isn't installed (or the custom command is empty).</summary>
    public static string? FindCli(AiProvider p, string customCommand = "")
    {
        var info = AiCatalog.Get(p);
        if (p == AiProvider.Acp)
        {
            var (exe, _) = AiCatalog.SplitCommand(customCommand);
            return exe.Length == 0 ? null : FindExe(exe);
        }
        return info.Exe.Length == 0 ? null : FindExe(info.Exe);
    }

    /// <summary>Finds a program by name (PATH and the usual per-user install folders) or by full path.</summary>
    public static string? FindExe(string name)
    {
        name = name.Trim().Trim('"');
        if (name.Length == 0) return null;
        try
        {
            if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
        }
        catch { return null; }

        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        dirs.Add(Path.Combine(home, ".local", "bin"));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        dirs.Add(Path.Combine(home, ".bun", "bin"));
        dirs.Add(Path.Combine(home, "scoop", "shims"));
        dirs.Add(Path.Combine(local, "Programs", name));
        dirs.Add(Path.Combine(local, "Programs", name, "bin"));
        dirs.Add(Path.Combine(home, "." + name, "bin"));

        var exts = Path.HasExtension(name) ? new[] { "" } : new[] { ".exe", ".cmd", ".bat" };
        foreach (var ext in exts)
            foreach (var d in dirs)
            {
                try
                {
                    string f = Path.Combine(d.Trim().Trim('"'), name + ext);
                    if (File.Exists(f)) return f;
                }
                catch { /* bad PATH entry */ }
            }
        return null;
    }

    /// <summary>
    /// Opens a terminal window signed in as <paramref name="acc"/> (its own
    /// profile folder and key) running the service's login command, so the
    /// user can sign that account in. Returns an error message, or null.
    /// </summary>
    public static string? OpenLoginTerminal(AiAccount acc, string customCommand)
    {
        var info = AiCatalog.Get(acc.Provider);
        if (info.Kind == AiKind.Api) return null;
        string? exe = acc.Provider == AiProvider.Acp ? null : FindCli(acc.Provider);
        if (acc.Provider != AiProvider.Acp && exe == null)
            return string.Format(Loc.T("ai.err.notinstalled"), info.Name, info.Exe);

        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = false, // a GUI parent: the console gets its own window
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        psi.ArgumentList.Add("/d");
        psi.ArgumentList.Add("/k");
        if (exe != null)
        {
            psi.ArgumentList.Add(exe);
            foreach (var a in info.LoginArgs ?? Array.Empty<string>()) psi.ArgumentList.Add(a);
        }
        if (acc.Isolated)
        {
            string dir = AiCatalog.AccountDir(acc.Id);
            Directory.CreateDirectory(dir);
            AiCatalog.Isolate(acc.Provider, dir, psi.Environment);
            psi.WorkingDirectory = dir;
        }
        string key = UnprotectKey(acc.Key);
        if (key.Length > 0 && info.KeyEnv != null) psi.Environment[info.KeyEnv] = key;
        try
        {
            using var p = Process.Start(psi);
            return null;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("assistant login", ex);
            return ex.Message;
        }
    }

    /// <summary>Deletes an isolated account's profile folder (its login) in the background.</summary>
    public static void DeleteAccountData(string id)
    {
        // Ids are generated hex; anything else never names a folder of ours.
        if (id.Length == 0 || !id.All(char.IsAsciiLetterOrDigit)) return;
        string dir = AiCatalog.AccountDir(id);
        _ = Task.Run(() =>
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (Exception ex) { ErrorLog.Write("assistant account delete", ex); }
        });
    }

    // =====================================================================
    // Request
    // =====================================================================

    private async Task RunAsync(AiConfig cfg, AiMessage[] history, CancellationToken ct)
    {
        var sb = new StringBuilder();
        string? error = null;
        string? usedId = null;
        try
        {
            void OnText(string delta)
            {
                if (delta.Length == 0) return;
                sb.Append(delta);
                Publish(AiStatus.Streaming, sb.ToString(), null);
            }

            var pool = PoolOrder(cfg);
            if (pool.Length == 0) error = Loc.T("ai.err.noapi");
            for (int i = 0; i < pool.Length; i++)
            {
                var acc = pool[i];
                if (i > 0) Publish(AiStatus.Thinking, "", null, string.Format(Loc.T("ai.pool.switch"), acc.Name));
                usedId = acc.Id;
                try
                {
                    error = cfg.Info.Kind switch
                    {
                        AiKind.Api => await RunApi(acc, history, OnText, ct),
                        AiKind.Acp => await RunAcp(cfg, acc, history, OnText, ct),
                        _ when cfg.Provider == AiProvider.Codex => await RunCodex(cfg, acc, history, OnText, ct),
                        _ => await RunClaude(cfg, acc, history, OnText, sb, ct),
                    };
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    ErrorLog.Write("assistant", ex);
                    error = ex.Message;
                }
                finally { KillProcess(); }
                if (error == null && sb.ToString().Trim().Length == 0) error = Loc.T("ai.err.empty");
                if (error == null || ct.IsCancellationRequested) break;

                // Move on only when nothing was said yet and the failure is the account's.
                if (sb.Length > 0 || pool.Length < 2 || !IsAccountProblem(error)) break;
                ErrorLog.Info("assistant", $"{cfg.Provider} account {acc.Id}: {Shorten(error)}; trying the next one");
                _cooldown[acc.Id] = DateTime.UtcNow + Cooldown;
                PublishCooldowns();
            }
        }
        catch (OperationCanceledException) { error = null; }
        catch (Exception ex)
        {
            ErrorLog.Write("assistant", ex);
            error = ex.Message;
        }
        finally
        {
            KillProcess();
        }

        bool canceled = ct.IsCancellationRequested;
        string answer = sb.ToString().Trim();
        lock (_lock)
        {
            _cts = null;
            // A stopped answer keeps what arrived so far.
            if (answer.Length > 0 && (error == null || canceled)) _messages.Add(new AiMessage(false, answer));
        }
        SaveChat();
        if (canceled) { Publish(AiStatus.Idle, "", null); return; }
        if (error != null)
        {
            ErrorLog.Info("assistant", cfg.Provider + ": " + error);
            Publish(AiStatus.Error, "", error);
            Finished?.Invoke(null);
        }
        else
        {
            if (usedId != null && cfg.Accounts.Length > 0 && usedId != cfg.Accounts[0].Id)
                AccountSwitched?.Invoke(cfg.Provider, usedId);
            Publish(AiStatus.Idle, "", null);
            Finished?.Invoke(answer);
        }
    }

    /// <summary>
    /// Accounts to try, in order: the active one first, then the rest of the
    /// pool, skipping the resting ones (unless every account is resting).
    /// Without failover only the active account is used.
    /// </summary>
    private AiAccountCfg[] PoolOrder(AiConfig cfg)
    {
        if (cfg.Accounts.Length == 0) return Array.Empty<AiAccountCfg>();
        if (!cfg.Failover) return new[] { cfg.Accounts[0] };
        var now = DateTime.UtcNow;
        var ready = cfg.Accounts.Where(a => !(_cooldown.TryGetValue(a.Id, out var t) && t > now)).ToArray();
        return ready.Length > 0 ? ready : cfg.Accounts;
    }

    /// <summary>Usage limits, quota, billing and lost logins: problems another account may not have.</summary>
    internal static bool IsAccountProblem(string error)
    {
        string s = error.ToLowerInvariant();
        string[] hints =
        {
            "429", "rate limit", "rate_limit", "ratelimit", "usage limit", "limit reached", "hit your limit",
            "quota", "resource_exhausted", "exhausted", "credit", "billing", "insufficient", "payment",
            "401", "403", "unauthorized", "unauthenticated", "authentication", "not logged", "log in", "login",
            "sign in", "signed in", "expired", "invalid api key", "invalid x-api-key", "api key",
        };
        return hints.Any(s.Contains);
    }

    private string SystemPrompt()
    {
        bool pt = _state.Settings.Language == AppLanguage.Portuguese;
        return pt
            ? "Você é o assistente do WinIsland, uma Dynamic Island para Windows. Responda no idioma do usuário (português do Brasil por padrão), de forma direta e curta. Use Markdown simples quando ajudar: negrito, listas e blocos de código. Você não tem ferramentas: não tente rodar comandos, abrir ou editar arquivos nem navegar."
            : "You are the WinIsland assistant, a Dynamic Island for Windows. Reply in the user's language, briefly and directly. Use simple Markdown when it helps: bold, lists and code blocks. You have no tools: don't try to run commands, open or edit files or browse.";
    }

    /// <summary>The conversation as one prompt (for the agents, which get a single message).</summary>
    private string Transcript(AiMessage[] history, bool includeSystem)
    {
        var sb = new StringBuilder();
        if (includeSystem) sb.Append(SystemPrompt()).Append("\n\n");
        var recent = Recent(history);
        if (recent.Length > 1)
        {
            sb.Append("<conversation>\n");
            for (int i = 0; i < recent.Length - 1; i++)
                sb.Append(recent[i].User ? "User: " : "Assistant: ").Append(recent[i].Text).Append("\n\n");
            sb.Append("</conversation>\n\nReply to the user's new message:\n\n");
        }
        sb.Append(recent[^1].Text);
        return sb.ToString();
    }

    /// <summary>The last messages that fit a generous character budget.</summary>
    private static AiMessage[] Recent(AiMessage[] history)
    {
        int budget = 60_000, start = history.Length;
        while (start > 0 && budget - history[start - 1].Text.Length > 0 && history.Length - start < 24)
        {
            budget -= history[start - 1].Text.Length;
            start--;
        }
        if (start == history.Length) start = history.Length - 1; // always the new message
        return history[start..];
    }

    /// <summary>Points the process at the account: its own profile folder and API key.</summary>
    private static void ApplyAccount(ProcessStartInfo psi, AiConfig cfg, AiAccountCfg acc)
    {
        if (acc.Isolated)
        {
            string dir = AiCatalog.AccountDir(acc.Id);
            Directory.CreateDirectory(dir);
            AiCatalog.Isolate(cfg.Provider, dir, psi.Environment);
        }
        if (acc.Key.Length > 0 && cfg.Info.KeyEnv != null) psi.Environment[cfg.Info.KeyEnv] = acc.Key;
    }

    // ---- Claude Code CLI ----

    private async Task<string?> RunClaude(AiConfig cfg, AiAccountCfg acc, AiMessage[] history, Action<string> onText,
        StringBuilder sb, CancellationToken ct)
    {
        string? exe = FindCli(AiProvider.Claude);
        if (exe == null) return Loc.T("ai.err.noclaude");
        Directory.CreateDirectory(WorkDir);
        string spFile = Path.Combine(WorkDir, "system-prompt.txt");
        File.WriteAllText(spFile, SystemPrompt(), new UTF8Encoding(false));

        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            "--no-session-persistence", "--safe-mode", "--strict-mcp-config",
            "--system-prompt-file", spFile,
        };
        if (!string.IsNullOrWhiteSpace(cfg.Model)) { args.Add("--model"); args.Add(cfg.Model.Trim()); }
        args.Add("--tools"); args.Add(""); // no tools at all: a plain chat

        string? error = null, result = null;
        await RunProcess(exe, args, Transcript(history, includeSystem: false), line =>
        {
            var j = ParseJson(line);
            if (j == null) return;
            string type = Str(j["type"]);
            if (type == "stream_event")
            {
                var ev = j["event"];
                if (Str(ev?["type"]) == "content_block_delta" && Str(ev?["delta"]?["type"]) == "text_delta")
                    onText(Str(ev?["delta"]?["text"]));
            }
            else if (type == "result")
            {
                if (j["is_error"]?.GetValue<bool>() == true) error = Str(j["result"]);
                else result = Str(j["result"]);
            }
        }, psi => ApplyAccount(psi, cfg, acc), ct);

        if (error != null)
        {
            if (error.Contains("login", StringComparison.OrdinalIgnoreCase)) return Loc.T("ai.err.claudelogin");
            return error;
        }
        // Without partial messages (older CLI) the whole answer only comes in the result.
        if (sb.Length == 0 && !string.IsNullOrEmpty(result)) onText(result);
        return null;
    }

    // ---- Codex CLI ----

    private async Task<string?> RunCodex(AiConfig cfg, AiAccountCfg acc, AiMessage[] history, Action<string> onText, CancellationToken ct)
    {
        string? exe = FindCli(AiProvider.Codex);
        if (exe == null) return Loc.T("ai.err.nocodex");
        Directory.CreateDirectory(WorkDir);

        var args = new List<string>
        {
            "exec", "--json", "--skip-git-repo-check", "--sandbox", "read-only", "--ephemeral",
            "--color", "never", "-C", WorkDir,
        };
        if (!string.IsNullOrWhiteSpace(cfg.Model)) { args.Add("-m"); args.Add(cfg.Model.Trim()); }
        args.Add("-"); // prompt on stdin

        string? error = null;
        bool any = false;
        await RunProcess(exe, args, Transcript(history, includeSystem: true), line =>
        {
            var j = ParseJson(line);
            if (j == null) return;
            string type = Str(j["type"]);
            if (type == "item.completed" && Str(j["item"]?["type"]) == "agent_message")
            {
                onText((any ? "\n\n" : "") + Str(j["item"]?["text"]));
                any = true;
            }
            else if (type == "turn.failed")
            {
                error = Str(j["error"]?["message"]);
            }
        }, psi => ApplyAccount(psi, cfg, acc), ct);

        if (error != null)
        {
            if (error.Contains("401") || error.Contains("expired", StringComparison.OrdinalIgnoreCase)
                || error.Contains("login", StringComparison.OrdinalIgnoreCase))
                return Loc.T("ai.err.codexlogin") + "\n\n" + Shorten(error);
            return Shorten(error);
        }
        return null;
    }

    /// <summary>A process for a CLI; npm shims (.cmd/.bat) run through cmd.</summary>
    private static ProcessStartInfo BuildPsi(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = WorkDir,
        };
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            // The prompt never goes on the command line (stdin), so only fixed
            // flags, paths we control or the user's own custom command get here.
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
        }
        else psi.FileName = exe;
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["NO_COLOR"] = "1";
        return psi;
    }

    private async Task RunProcess(string exe, List<string> args, string stdin, Action<string> onLine,
        Action<ProcessStartInfo> setup, CancellationToken ct)
    {
        var psi = BuildPsi(exe, args);
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        setup(psi);

        var p = new Process { StartInfo = psi };
        p.Start();
        lock (_lock) _proc = p;

        var errTask = p.StandardError.ReadToEndAsync(ct);
        await using (var input = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)))
            await input.WriteAsync(stdin.AsMemory(), ct);

        while (await p.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (line.Length > 0) onLine(line);
        }
        await p.WaitForExitAsync(ct);
        string err = "";
        try { err = await errTask; } catch { }
        if (p.ExitCode != 0 && err.Trim().Length > 0) ErrorLog.Info("assistant", Path.GetFileName(exe) + " exit " + p.ExitCode + ": " + Shorten(err));
    }

    private void KillProcess()
    {
        Process? p;
        lock (_lock) { p = _proc; _proc = null; }
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        try { p.Dispose(); } catch { }
    }

    // ---- Agent Client Protocol (Antigravity, OpenCode, Gemini CLI, custom) ----

    private static (string? exe, List<string> args, string name) AcpCommand(AiConfig cfg)
    {
        if (cfg.Provider == AiProvider.Acp)
        {
            var (e, a) = AiCatalog.SplitCommand(cfg.Command);
            return (e.Length == 0 ? null : FindExe(e), a, e);
        }
        return (FindExe(cfg.Info.Exe), cfg.Info.Args.ToList(), cfg.Info.Exe);
    }

    private static string? AcpMissing(AiConfig cfg, string name)
    {
        if (cfg.Provider != AiProvider.Acp) return string.Format(Loc.T("ai.err.notinstalled"), cfg.Info.Name, cfg.Info.Exe);
        return name.Length == 0 ? Loc.T("ai.err.nocmd") : string.Format(Loc.T("ai.err.notfound"), name);
    }

    /// <summary>Starts the agent, negotiates the protocol and opens a session in the empty work folder.</summary>
    private async Task<(AcpClient acp, string sessionId, JsonObject session)> OpenAcpSession(
        AiConfig cfg, AiAccountCfg acc, string exe, List<string> args, CancellationToken ct)
    {
        Directory.CreateDirectory(WorkDir);
        var psi = BuildPsi(exe, args);
        ApplyAccount(psi, cfg, acc);
        var acp = AcpClient.Start(psi);
        try
        {
            // WinIsland offers no files or terminal: the agent can only talk.
            var init = await acp.Call("initialize", new JsonObject
            {
                ["protocolVersion"] = 1,
                ["clientCapabilities"] = new JsonObject
                {
                    ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                    ["terminal"] = false,
                },
                ["clientInfo"] = new JsonObject { ["name"] = "winisland", ["title"] = "WinIsland", ["version"] = AppVersion },
            }, ct, TimeSpan.FromSeconds(90)) as JsonObject;

            async Task<JsonObject> NewSession() =>
                await acp.Call("session/new", new JsonObject { ["cwd"] = WorkDir, ["mcpServers"] = new JsonArray() },
                    ct, TimeSpan.FromSeconds(90)) as JsonObject ?? new JsonObject();

            JsonObject session;
            try { session = await NewSession(); }
            catch (AcpException ex) when (IsAuthError(ex))
            {
                // An account with an API key can sign in through the agent's key method.
                string? keyMethod = acc.Key.Length == 0 ? null : (init?["authMethods"] as JsonArray)?
                    .Select(m => Str(m?["id"]))
                    .FirstOrDefault(id => id.Contains("api-key", StringComparison.OrdinalIgnoreCase)
                        || id.Contains("apikey", StringComparison.OrdinalIgnoreCase)
                        || id.Contains("api_key", StringComparison.OrdinalIgnoreCase));
                if (keyMethod == null) throw;
                await acp.Call("authenticate", new JsonObject { ["methodId"] = keyMethod }, ct, TimeSpan.FromSeconds(60));
                session = await NewSession();
            }
            string sessionId = Str(session["sessionId"]);
            if (sessionId.Length == 0) throw new InvalidOperationException(Loc.T("ai.err.acpexit"));
            return (acp, sessionId, session);
        }
        catch
        {
            acp.Dispose();
            throw;
        }
    }

    private static bool IsAuthError(AcpException ex) =>
        ex.Code == -32000 || ex.Message.Contains("auth", StringComparison.OrdinalIgnoreCase);

    private async Task<string?> RunAcp(AiConfig cfg, AiAccountCfg acc, AiMessage[] history, Action<string> onText, CancellationToken ct)
    {
        var (exe, args, name) = AcpCommand(cfg);
        if (exe == null) return AcpMissing(cfg, name);

        AcpClient acp;
        string sessionId;
        JsonObject session;
        try { (acp, sessionId, session) = await OpenAcpSession(cfg, acc, exe, args, ct); }
        catch (AcpException ex) when (IsAuthError(ex))
        {
            return string.Format(Loc.T("ai.err.acplogin"), cfg.Info.Kind == AiKind.Acp && cfg.Provider == AiProvider.Acp ? name : cfg.Info.Name)
                + "\n\n" + Shorten(ex.Message);
        }

        using (acp)
        {
            lock (_lock) _proc = acp.Process;
            var toolKinds = new ConcurrentDictionary<string, string>();
            string? stopped = null;
            bool refused = false;

            void Stop(string why)
            {
                if (stopped != null) return;
                stopped = why;
                try { acp.Notify("session/cancel", new JsonObject { ["sessionId"] = sessionId }); } catch { }
            }

            acp.OnUpdate = u =>
            {
                switch (Str(u["sessionUpdate"]))
                {
                    case "agent_message_chunk":
                        if (stopped == null && u["content"] is JsonObject c && Str(c["type"]) == "text") onText(Str(c["text"]));
                        break;
                    case "tool_call":
                    case "tool_call_update":
                    {
                        // Safety net: an agent set to run tools on its own is stopped
                        // the moment it starts changing files or running commands.
                        string id = Str(u["toolCallId"]);
                        string kind = Str(u["kind"]);
                        if (kind.Length > 0 && id.Length > 0) toolKinds[id] = kind;
                        else if (id.Length > 0) toolKinds.TryGetValue(id, out kind!);
                        string status = Str(u["status"]);
                        if (kind is "edit" or "delete" or "move" or "execute" && status is "in_progress" or "completed")
                            Stop(Loc.T("ai.err.tool"));
                        break;
                    }
                }
            };
            acp.OnRequest = (method, p) =>
            {
                if (method == "session/request_permission")
                {
                    refused = true;
                    return RefusePermission(p);
                }
                throw new AcpException(-32601, "Method not found: " + method);
            };

            await ApplySessionOptions(acp, sessionId, session, cfg.Model, ct);

            JsonObject? res;
            try
            {
                res = await acp.Call("session/prompt", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["prompt"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = Transcript(history, includeSystem: true) } },
                }, ct) as JsonObject;
            }
            catch (OperationCanceledException)
            {
                try { acp.Notify("session/cancel", new JsonObject { ["sessionId"] = sessionId }); } catch { }
                throw;
            }
            catch (AcpException ex) when (IsAuthError(ex))
            {
                return string.Format(Loc.T("ai.err.acplogin"), cfg.Info.Name) + "\n\n" + Shorten(ex.Message);
            }
            catch (AcpException ex) { return Shorten(ex.Message); }

            if (stopped != null) return stopped;
            string stop = Str(res?["stopReason"]);
            if (stop == "refusal") return Loc.T("ai.err.refusal");
            if (refused && stop != "end_turn") return Loc.T("ai.err.tool");
            return null;
        }
    }

    /// <summary>Picks a "reject" option for any tool the agent wants to run: the assistant only chats.</summary>
    private static JsonNode RefusePermission(JsonObject? p)
    {
        var opts = (p?["options"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
        var pick = opts.FirstOrDefault(o => Str(o["kind"]) == "reject_once")
            ?? opts.FirstOrDefault(o => Str(o["kind"]).StartsWith("reject", StringComparison.Ordinal));
        if (pick == null) return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
        return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = Str(pick["optionId"]) } };
    }

    /// <summary>
    /// Session settings: the most careful mode the agent offers (it asks
    /// before acting, and WinIsland says no) and the chosen model. Agents
    /// expose these as modes/models or as config options; failures are ignored.
    /// </summary>
    private static async Task ApplySessionOptions(AcpClient acp, string sessionId, JsonObject session, string model, CancellationToken ct)
    {
        async Task Try(string method, JsonObject args)
        {
            try { await acp.Call(method, args, ct, TimeSpan.FromSeconds(20)); }
            catch (Exception ex) when (ex is AcpException or TimeoutException) { ErrorLog.Info("acp", method + ": " + ex.Message); }
        }

        bool modeDone = false, modelDone = false;
        if (session["configOptions"] is JsonArray opts)
        {
            foreach (var o in opts.OfType<JsonObject>())
            {
                string cat = Str(o["category"]), id = Str(o["id"]), cur = Str(o["currentValue"]);
                var values = OptionValues(o["options"]);
                string? want = null;
                if (cat == "mode") { want = SafeMode(cur, values.Select(v => v.value).ToList()); modeDone = true; }
                else if (cat == "model" && model.Length > 0) { want = MatchModel(model, values); modelDone = true; }
                if (want != null && want != cur)
                    await Try("session/set_config_option", new JsonObject { ["sessionId"] = sessionId, ["configId"] = id, ["value"] = want });
            }
        }
        if (!modeDone && session["modes"] is JsonObject modes)
        {
            var ids = (modes["availableModes"] as JsonArray)?.Select(m => Str(m?["id"])).Where(x => x.Length > 0).ToList() ?? new();
            string? want = SafeMode(Str(modes["currentModeId"]), ids);
            if (want != null) await Try("session/set_mode", new JsonObject { ["sessionId"] = sessionId, ["modeId"] = want });
        }
        if (!modelDone && model.Length > 0 && session["models"] is JsonObject ms)
        {
            var values = (ms["availableModels"] as JsonArray)?.OfType<JsonObject>()
                .Select(m => (Str(m["modelId"]), Str(m["name"]))).ToList() ?? new();
            string? want = MatchModel(model, values);
            if (want != null && want != Str(ms["currentModelId"]))
                await Try("session/set_model", new JsonObject { ["sessionId"] = sessionId, ["modelId"] = want });
        }
    }

    /// <summary>Values of a select config option (flattening grouped options).</summary>
    private static List<(string value, string name)> OptionValues(JsonNode? options)
    {
        var list = new List<(string, string)>();
        if (options is not JsonArray arr) return list;
        foreach (var item in arr.OfType<JsonObject>())
        {
            if (item["options"] is JsonArray) list.AddRange(OptionValues(item["options"]));
            else
            {
                string v = Str(item["value"]);
                if (v.Length > 0) list.Add((v, Str(item["name"])));
            }
        }
        return list;
    }

    /// <summary>The most careful mode on offer, or null when the current one already is (or none fits).</summary>
    private static string? SafeMode(string current, List<string> ids)
    {
        string[] careful = { "default", "ask", "read-only", "readonly", "chat", "plan" };
        if (careful.Any(c => current.Equals(c, StringComparison.OrdinalIgnoreCase))) return null;
        foreach (var c in careful)
        {
            var hit = ids.FirstOrDefault(i => i.Equals(c, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>The model id matching what the user typed: exact, "provider/name", display name, or a single partial match.</summary>
    private static string? MatchModel(string typed, List<(string value, string name)> values)
    {
        typed = typed.Trim();
        var hit = values.FirstOrDefault(v => v.value.Equals(typed, StringComparison.OrdinalIgnoreCase));
        if (hit.value != null) return hit.value;
        hit = values.FirstOrDefault(v => v.value.EndsWith("/" + typed, StringComparison.OrdinalIgnoreCase)
            || v.name.Equals(typed, StringComparison.OrdinalIgnoreCase));
        if (hit.value != null) return hit.value;
        var partial = values.Where(v => v.value.Contains(typed, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (partial.Count == 1) return partial[0].value;
        ErrorLog.Info("acp", "model not offered: " + typed);
        return null;
    }

    /// <summary>Models an ACP agent offers in a new session (nothing is sent to the model).</summary>
    private async Task<string[]> ListAcpModels(AiConfig cfg, AiAccountCfg acc)
    {
        var (exe, args, name) = AcpCommand(cfg);
        if (exe == null) throw new InvalidOperationException(AcpMissing(cfg, name));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var (acp, _, session) = await OpenAcpSession(cfg, acc, exe, args, cts.Token);
        using (acp)
        {
            var ids = new List<string>();
            if (session["configOptions"] is JsonArray opts)
                foreach (var o in opts.OfType<JsonObject>().Where(o => Str(o["category"]) == "model"))
                    ids.AddRange(OptionValues(o["options"]).Select(v => v.value));
            if (ids.Count == 0 && session["models"] is JsonObject ms && ms["availableModels"] is JsonArray am)
                ids.AddRange(am.OfType<JsonObject>().Select(m => Str(m["modelId"])).Where(x => x.Length > 0));
            return ids.Distinct().ToArray();
        }
    }

    private static readonly string AppVersion =
        typeof(AiService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    // ---- chat API (OpenAI-compatible or Anthropic Messages) ----

    private async Task<string?> RunApi(AiAccountCfg acc, AiMessage[] history, Action<string> onText, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(acc.ApiUrl) || string.IsNullOrWhiteSpace(acc.ApiModel))
            return Loc.T("ai.err.noapi");
        var route = acc.Route;
        if (route == null)
        {
            route = await DetectRoute(acc.ApiUrl, acc.Key, ct);
            if (route == null) return Loc.T("ai.route.none");
            RouteDetected?.Invoke(acc.Id, acc.ApiUrl, route);
        }

        // Same-role turns in a row (an unanswered question) are merged: the
        // Anthropic API wants them alternating.
        var turns = new List<(bool user, string text)>();
        foreach (var m in Recent(history))
        {
            if (turns.Count > 0 && turns[^1].user == m.User) turns[^1] = (m.User, turns[^1].text + "\n\n" + m.Text);
            else turns.Add((m.User, m.Text));
        }
        if (turns.Count > 0 && !turns[0].user) turns.RemoveAt(0);

        var messages = new JsonArray();
        JsonObject body;
        if (route.Anthropic)
        {
            foreach (var (user, text) in turns)
                messages.Add(new JsonObject { ["role"] = user ? "user" : "assistant", ["content"] = text });
            body = new JsonObject
            {
                ["model"] = acc.ApiModel.Trim(), ["max_tokens"] = 4096, ["stream"] = true,
                ["system"] = SystemPrompt(), ["messages"] = messages,
            };
        }
        else
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = SystemPrompt() });
            foreach (var (user, text) in turns)
                messages.Add(new JsonObject { ["role"] = user ? "user" : "assistant", ["content"] = text });
            body = new JsonObject { ["model"] = acc.ApiModel.Trim(), ["stream"] = true, ["messages"] = messages };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, route.ChatUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        AddAuth(req, route, acc.Key);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            string text = await resp.Content.ReadAsStringAsync(ct);
            string msg = Str((ParseJson(text) as JsonObject)?["error"]?["message"]);
            if (msg.Length == 0) msg = Shorten(text);
            return $"HTTP {(int)resp.StatusCode}: {msg}";
        }

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:")) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") break;
            if (ParseJson(data) is not JsonObject j) continue;
            if (j["error"] is JsonObject e) return Str(e["message"]);
            if (route.Anthropic)
            {
                string type = Str(j["type"]);
                if (type == "content_block_delta" && Str(j["delta"]?["type"]) == "text_delta")
                    onText(Str(j["delta"]?["text"]));
                else if (type == "message_stop") break;
            }
            else
            {
                string delta = Str(j["choices"]?[0]?["delta"]?["content"]);
                if (delta.Length > 0) onText(delta);
            }
        }
        return null;
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private AiMessage[] Snapshot()
    {
        lock (_lock) return _messages.ToArray();
    }

    private void Publish(AiStatus status, string partial, string? error, string? note = null)
    {
        _state.Ai = new AiSnapshot { Messages = Snapshot(), Partial = partial, Status = status, Error = error, Note = note };
        _notify();
    }

    private void PublishCooldowns()
    {
        var now = DateTime.UtcNow;
        _state.AiCooldowns = _cooldown.Where(kv => kv.Value > now).ToDictionary(kv => kv.Key, kv => kv.Value);
        _notify();
    }

    private static JsonNode? ParseJson(string s)
    {
        try { return JsonNode.Parse(s); } catch { return null; }
    }

    private static string Str(JsonNode? n)
    {
        try { return n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : ""; }
        catch { return ""; }
    }

    private static string Shorten(string s)
    {
        s = s.Trim();
        return s.Length > 400 ? s[..400] + "…" : s;
    }

    private void LoadChat()
    {
        try
        {
            if (!File.Exists(ChatFile)) return;
            var list = JsonSerializer.Deserialize<List<AiMessage>>(File.ReadAllText(ChatFile));
            if (list != null) lock (_lock) _messages.AddRange(list.TakeLast(60));
        }
        catch { /* corrupt file: start fresh */ }
    }

    private void SaveChat()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            AiMessage[] copy = Snapshot();
            File.WriteAllText(ChatFile, JsonSerializer.Serialize(copy.TakeLast(60)));
        }
        catch (Exception ex) { ErrorLog.Write("assistant save", ex); }
    }

    // ---- API keys at rest (DPAPI, current Windows user) ----

    public static string ProtectKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(bytes);
    }

    public static string UnprotectKey(string blob)
    {
        if (string.IsNullOrEmpty(blob)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(blob), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch { return ""; }
    }

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WinIsland.assistant.v1");
}

/// <summary>A detected chat endpoint: base URL (…/v1), Anthropic Messages or OpenAI format, and key style.</summary>
public sealed record ApiRoute(string Base, bool Anthropic, bool Bearer)
{
    public string ChatUrl => Base + (Anthropic ? "/messages" : "/chat/completions");
}

/// <summary>One account as captured at send time (key decrypted, route resolved).</summary>
internal sealed record AiAccountCfg(string Id, string Name, bool Isolated, string Key, string ApiUrl, string ApiModel, ApiRoute? Route);

/// <summary>Settings captured at send time (the request runs off the UI thread).</summary>
internal sealed record AiConfig(AiProvider Provider, AiServiceInfo Info, AiAccountCfg[] Accounts, string Model,
    string Command, bool Failover)
{
    /// <summary>The selected service with its accounts in pool order: the active one first, then the ones after it.</summary>
    public static AiConfig From(AppSettings s)
    {
        var p = s.AiProvider;
        var info = AiCatalog.Get(p);
        var list = AiCatalog.AccountsFor(s, p);
        var active = AiCatalog.ActiveAccount(s, p);
        int start = active == null ? 0 : Math.Max(0, list.IndexOf(active));
        var ordered = list.Skip(start).Concat(list.Take(start)).Select(a => new AiAccountCfg(
            a.Id, AiCatalog.DisplayName(a, list.IndexOf(a)), a.Isolated, AiService.UnprotectKey(a.Key),
            a.ApiUrl, a.ApiModel,
            // The saved route only counts for the URL it was detected on.
            a.RouteUrl == a.ApiUrl && a.RouteBase.Length > 0 ? new ApiRoute(a.RouteBase, a.RouteAnthropic, a.RouteBearer) : null))
            .ToArray();
        s.AiServiceModels.TryGetValue(p.ToString(), out var model);
        return new(p, info, ordered, model ?? "", s.AiAcpCommand, s.AiFailover);
    }
}
