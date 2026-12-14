using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WinIsland.Services;

public enum AiProvider { Claude, Codex, Api }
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
    public bool Busy => Status is AiStatus.Thinking or AiStatus.Streaming;
}

/// <summary>
/// The island's AI assistant. Talks to the Claude Code or Codex CLI the user
/// already has installed and signed in (run without tools, prompt on stdin),
/// or to any OpenAI-compatible chat API. Each request sends the recent
/// conversation, so the CLIs need no session state.
/// </summary>
public sealed class AiService
{
    private readonly AppState _state;
    private readonly Action _notify;
    private readonly object _lock = new();
    private readonly List<AiMessage> _messages = new();
    private CancellationTokenSource? _cts;
    private Process? _proc;

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinIsland");
    private static string ChatFile => Path.Combine(Dir, "assistant.json");
    /// <summary>Empty working folder for the CLIs, so no project files or instructions get picked up.</summary>
    private static string WorkDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinIsland", "assistant");

    /// <summary>Raised on the worker thread when an answer finishes (text) or fails (null).</summary>
    public event Action<string?>? Finished;

    private int _modelsGen;

    /// <summary>
    /// Finds which chat route the configured URL speaks (OpenAI or Anthropic)
    /// and lists its models into AppState.AiModels. Runs in the background;
    /// a newer call wins.
    /// </summary>
    public void RefreshModels()
    {
        var cfg = AiConfig.From(_state.Settings);
        int gen = Interlocked.Increment(ref _modelsGen);
        if (string.IsNullOrWhiteSpace(cfg.ApiUrl))
        {
            _state.AiModels = Array.Empty<string>();
            _state.AiModelsStatus = "";
            _notify();
            return;
        }
        _state.AiModelsStatus = Loc.T(cfg.Route == null ? "ai.route.testing" : "ai.models.loading");
        _notify();
        _ = Task.Run(async () =>
        {
            string[] list = Array.Empty<string>();
            string status;
            ApiRoute? route = cfg.Route;
            try
            {
                if (route == null)
                {
                    route = await DetectRoute(cfg.ApiUrl, cfg.ApiKey, CancellationToken.None);
                    if (gen != Volatile.Read(ref _modelsGen)) return;
                    if (route != null) RouteDetected?.Invoke(cfg.ApiUrl, route);
                }
                if (route == null) status = Loc.T("ai.route.none");
                else
                {
                    if (gen == Volatile.Read(ref _modelsGen))
                    {
                        _state.AiModelsStatus = RouteName(route) + " · " + Loc.T("ai.models.loading");
                        _notify();
                    }
                    list = await FetchModels(route, cfg.ApiKey);
                    status = RouteName(route) + " · " + (list.Length == 0 ? Loc.T("ai.models.none") : string.Format(Loc.T("ai.models.count"), list.Length));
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

    /// <summary>Raised (worker thread) when the chat route of a URL was found: (url, route).</summary>
    public event Action<string, ApiRoute>? RouteDetected;

    private static string RouteName(ApiRoute r) => r.Anthropic ? "Anthropic" : "OpenAI";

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

    public AiService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
        LoadChat();
        Publish(AiStatus.Idle, "", null);
    }

    // ---- public API (UI thread) ----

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

    /// <summary>Path of the CLI for a provider, or null when it isn't installed.</summary>
    public static string? FindCli(AiProvider p)
    {
        string name = p == AiProvider.Claude ? "claude" : p == AiProvider.Codex ? "codex" : "";
        if (name.Length == 0) return null;
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        dirs.Add(Path.Combine(home, ".local", "bin"));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        foreach (var ext in new[] { ".exe", ".cmd" })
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

    // ---- request ----

    private async Task RunAsync(AiConfig cfg, AiMessage[] history, CancellationToken ct)
    {
        var sb = new StringBuilder();
        string? error = null;
        try
        {
            void OnText(string delta)
            {
                sb.Append(delta);
                Publish(AiStatus.Streaming, sb.ToString(), null);
            }
            switch (cfg.Provider)
            {
                case AiProvider.Claude: error = await RunClaude(cfg, history, OnText, sb, ct); break;
                case AiProvider.Codex: error = await RunCodex(cfg, history, OnText, ct); break;
                default: error = await RunApi(cfg, history, OnText, ct); break;
            }
            if (error == null && sb.ToString().Trim().Length == 0) error = Loc.T("ai.err.empty");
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
            Publish(AiStatus.Idle, "", null);
            Finished?.Invoke(answer);
        }
    }

    private string SystemPrompt()
    {
        bool pt = _state.Settings.Language == AppLanguage.Portuguese;
        return pt
            ? "Você é o assistente do WinIsland, uma Dynamic Island para Windows. Responda no idioma do usuário (português do Brasil por padrão), de forma direta e curta. Use Markdown simples quando ajudar: negrito, listas e blocos de código. Você não tem ferramentas: não tente rodar comandos, abrir arquivos nem navegar."
            : "You are the WinIsland assistant, a Dynamic Island for Windows. Reply in the user's language, briefly and directly. Use simple Markdown when it helps: bold, lists and code blocks. You have no tools: don't try to run commands, open files or browse.";
    }

    /// <summary>The conversation as one prompt (for the CLIs, which get a single message).</summary>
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

    // ---- Claude Code CLI ----

    private async Task<string?> RunClaude(AiConfig cfg, AiMessage[] history, Action<string> onText,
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
        if (!string.IsNullOrWhiteSpace(cfg.ClaudeModel)) { args.Add("--model"); args.Add(cfg.ClaudeModel.Trim()); }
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
        }, ct);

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

    private async Task<string?> RunCodex(AiConfig cfg, AiMessage[] history, Action<string> onText, CancellationToken ct)
    {
        string? exe = FindCli(AiProvider.Codex);
        if (exe == null) return Loc.T("ai.err.nocodex");
        Directory.CreateDirectory(WorkDir);

        var args = new List<string>
        {
            "exec", "--json", "--skip-git-repo-check", "--sandbox", "read-only", "--ephemeral",
            "--color", "never", "-C", WorkDir,
        };
        if (!string.IsNullOrWhiteSpace(cfg.CodexModel)) { args.Add("-m"); args.Add(cfg.CodexModel.Trim()); }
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
        }, ct);

        if (error != null)
        {
            if (error.Contains("401") || error.Contains("expired", StringComparison.OrdinalIgnoreCase)
                || error.Contains("login", StringComparison.OrdinalIgnoreCase))
                return Loc.T("ai.err.codexlogin") + "\n\n" + Shorten(error);
            return Shorten(error);
        }
        return null;
    }

    private async Task RunProcess(string exe, List<string> args, string stdin, Action<string> onLine, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = WorkDir,
        };
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            // npm shims: run through cmd. Every argument is a fixed flag or a
            // path we control (the prompt goes on stdin), so quoting is safe.
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
        }
        else psi.FileName = exe;
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["NO_COLOR"] = "1";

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

    // ---- chat API (OpenAI-compatible or Anthropic Messages) ----

    private async Task<string?> RunApi(AiConfig cfg, AiMessage[] history, Action<string> onText, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.ApiUrl) || string.IsNullOrWhiteSpace(cfg.ApiModel))
            return Loc.T("ai.err.noapi");
        var route = cfg.Route;
        if (route == null)
        {
            route = await DetectRoute(cfg.ApiUrl, cfg.ApiKey, ct);
            if (route == null) return Loc.T("ai.route.none");
            RouteDetected?.Invoke(cfg.ApiUrl, route);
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
                ["model"] = cfg.ApiModel.Trim(), ["max_tokens"] = 4096, ["stream"] = true,
                ["system"] = SystemPrompt(), ["messages"] = messages,
            };
        }
        else
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = SystemPrompt() });
            foreach (var (user, text) in turns)
                messages.Add(new JsonObject { ["role"] = user ? "user" : "assistant", ["content"] = text });
            body = new JsonObject { ["model"] = cfg.ApiModel.Trim(), ["stream"] = true, ["messages"] = messages };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, route.ChatUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        AddAuth(req, route, cfg.ApiKey);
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

    // ---- helpers ----

    private AiMessage[] Snapshot()
    {
        lock (_lock) return _messages.ToArray();
    }

    private void Publish(AiStatus status, string partial, string? error)
    {
        _state.Ai = new AiSnapshot { Messages = Snapshot(), Partial = partial, Status = status, Error = error };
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

    // ---- API key at rest (DPAPI, current Windows user) ----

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

/// <summary>Settings captured at send time (the request runs off the UI thread).</summary>
internal sealed record AiConfig(AiProvider Provider, string ApiUrl, string ApiModel, string ApiKey,
    string ClaudeModel, string CodexModel, ApiRoute? Route)
{
    public static AiConfig From(AppSettings s) => new(s.AiProvider, s.AiApiUrl, s.AiApiModel,
        AiService.UnprotectKey(s.AiApiKey), s.AiClaudeModel, s.AiCodexModel,
        // The saved route only counts for the URL it was detected on.
        s.AiApiRouteUrl == s.AiApiUrl && s.AiApiRouteBase.Length > 0
            ? new ApiRoute(s.AiApiRouteBase, s.AiApiRouteAnthropic, s.AiApiRouteBearer) : null);
}
