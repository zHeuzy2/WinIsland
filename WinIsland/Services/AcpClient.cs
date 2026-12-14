using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace WinIsland.Services;

/// <summary>A JSON-RPC error answered by an ACP agent.</summary>
public sealed class AcpException : Exception
{
    public int Code { get; }
    public AcpException(int code, string message) : base(message) { Code = code; }
}

/// <summary>
/// Minimal Agent Client Protocol client: newline-delimited JSON-RPC 2.0 over
/// the agent's stdin/stdout (https://agentclientprotocol.com). The agent's
/// own requests (permission prompts, file reads…) go to <see cref="OnRequest"/>,
/// session/update notifications to <see cref="OnUpdate"/>.
/// </summary>
public sealed class AcpClient : IDisposable
{
    private readonly Process _p;
    private readonly StreamWriter _in;
    private readonly object _writeLock = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly StringBuilder _stderr = new();
    private long _nextId;
    private volatile bool _closed;

    /// <summary>session/update params (on the reader thread).</summary>
    public Action<JsonObject>? OnUpdate;
    /// <summary>Answers a request from the agent: (method, params) → result. Throw AcpException to answer an error.</summary>
    public Func<string, JsonObject?, JsonNode?>? OnRequest;

    public Process Process => _p;

    private AcpClient(Process p)
    {
        _p = p;
        _in = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        _ = Task.Run(ReadLoop);
        _ = Task.Run(ReadErrors);
    }

    /// <summary>Starts the agent. <paramref name="psi"/> gets the stdio redirection set here.</summary>
    public static AcpClient Start(ProcessStartInfo psi)
    {
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        var p = new Process { StartInfo = psi };
        p.Start();
        return new AcpClient(p);
    }

    /// <summary>The last few lines the agent wrote to stderr (for error messages).</summary>
    public string StderrTail
    {
        get
        {
            lock (_stderr)
            {
                string s = _stderr.ToString().Trim();
                return s.Length > 600 ? s[^600..] : s;
            }
        }
    }

    public async Task<JsonNode?> Call(string method, JsonObject args, CancellationToken ct, TimeSpan? timeout = null)
    {
        long id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = args });
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout is { } t) cts.CancelAfter(t);
            try
            {
                return await tcs.Task.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException(method + ": " + Loc.T("ai.err.timeout"));
            }
        }
        finally { _pending.TryRemove(id, out _); }
    }

    public void Notify(string method, JsonObject args) =>
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = args });

    private void Send(JsonObject msg)
    {
        if (_closed) throw new InvalidOperationException(ExitMessage());
        string line = msg.ToJsonString();
        lock (_writeLock)
        {
            try { _in.WriteLine(line); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw new InvalidOperationException(ExitMessage());
            }
        }
    }

    private async Task ReadLoop()
    {
        try
        {
            while (await _p.StandardOutput.ReadLineAsync() is { } line)
            {
                line = line.Trim();
                if (line.Length == 0 || line[0] != '{') continue; // stray log output
                JsonObject? msg;
                try { msg = JsonNode.Parse(line) as JsonObject; } catch { continue; }
                if (msg == null) continue;
                try { Dispatch(msg); }
                catch (Exception ex) { ErrorLog.Info("acp", "dispatch: " + ex.Message); }
            }
        }
        catch { /* process killed */ }
        _closed = true;
        // Let stderr finish so the failure message has the agent's last words.
        try { await Task.Run(() => _p.WaitForExit(1500)); } catch { }
        var err = new InvalidOperationException(ExitMessage());
        foreach (var kv in _pending) kv.Value.TrySetException(err);
    }

    private void Dispatch(JsonObject msg)
    {
        var idNode = msg["id"];
        string? method = msg["method"] is JsonValue mv && mv.TryGetValue(out string? m) ? m : null;

        if (method == null)
        {
            // A response to one of our calls.
            if (idNode is not JsonValue iv || !iv.TryGetValue(out long id)) return;
            if (!_pending.TryGetValue(id, out var tcs)) return;
            if (msg["error"] is JsonObject e)
            {
                int code = e["code"] is JsonValue cv && cv.TryGetValue(out int c) ? c : 0;
                string text = e["message"] is JsonValue tv && tv.TryGetValue(out string? t) ? t ?? "" : "";
                string data = e["data"] switch
                {
                    JsonValue dv when dv.TryGetValue(out string? d) => d ?? "",
                    JsonObject dobj => dobj["message"]?.ToString() ?? dobj.ToJsonString(),
                    _ => "",
                };
                if (data.Length > 0 && !text.Contains(data)) text = text.Length > 0 ? text + ": " + data : data;
                tcs.TrySetException(new AcpException(code, text.Length > 0 ? text : "error " + code));
            }
            else tcs.TrySetResult(msg["result"]?.DeepClone());
            return;
        }

        var args = msg["params"] as JsonObject;
        if (idNode == null)
        {
            if (method == "session/update" && args?["update"] is JsonObject u) OnUpdate?.Invoke(u);
            return;
        }

        // A request from the agent: always answer, or it waits forever.
        JsonObject reply = new() { ["jsonrpc"] = "2.0", ["id"] = idNode.DeepClone() };
        try
        {
            if (OnRequest == null) throw new AcpException(-32601, "Method not found");
            reply["result"] = OnRequest(method, args) ?? new JsonObject();
        }
        catch (AcpException ex)
        {
            reply["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message };
        }
        catch (Exception ex)
        {
            reply["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message };
        }
        try { Send(reply); } catch { }
    }

    private async Task ReadErrors()
    {
        try
        {
            var buf = new char[1024];
            int n;
            while ((n = await _p.StandardError.ReadAsync(buf, 0, buf.Length)) > 0)
                lock (_stderr)
                {
                    _stderr.Append(buf, 0, n);
                    if (_stderr.Length > 8000) _stderr.Remove(0, _stderr.Length - 4000);
                }
        }
        catch { }
    }

    private string ExitMessage()
    {
        string tail = StderrTail;
        string code = "";
        try { if (_p.HasExited) code = " (" + _p.ExitCode + ")"; } catch { }
        return Loc.T("ai.err.acpexit") + code + (tail.Length > 0 ? ": " + LastLines(tail, 3) : "");
    }

    private static string LastLines(string s, int n)
    {
        var lines = s.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", lines.Skip(Math.Max(0, lines.Length - n))).Trim();
    }

    public void Dispose()
    {
        _closed = true;
        try { _in.Dispose(); } catch { }
        try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); } catch { }
        try { _p.Dispose(); } catch { }
    }
}
