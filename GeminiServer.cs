using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace NaxTranslate;

public sealed class GeminiNotFoundException() : Exception("The agy CLI (agy.exe) was not found.");
public sealed class GeminiSignInException() : Exception(Loc.StatusGeminiNotSignedIn);

/// <summary>One running "agy acp" process, spoken to with the Agent Client Protocol (JSON-RPC over stdio).</summary>
internal interface IGeminiConnection : IDisposable
{
    bool HasExited { get; }
    /// <summary>Sends a request and returns its result. Notifications that arrive meanwhile are kept in order.</summary>
    Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct);
    /// <summary>Takes the notifications received so far, oldest first.</summary>
    IReadOnlyList<JsonElement> TakeNotifications();
    /// <summary>True once the agent asked the app for anything (a permission, a file, a terminal). That never happens for a translation.</summary>
    bool AgentAskedForSomething { get; }
    /// <summary>Removes what the agy CLI stored for one finished session.</summary>
    void ForgetSession(string sessionId);
    /// <summary>Registers a live callback for incoming session notifications while a prompt is streaming.</summary>
    void SetNotificationHandler(Action<JsonElement>? handler) { }
}

/// <summary>
/// Translates with Gemini through the installed agy CLI and its Google sign-in. One process
/// is kept ready while Gemini is picked; every text gets a new session with the app's own agent,
/// which has no tools, rules, skills, plugins or MCP servers and replaces the general coding prompt.
/// Sessions are saved in the app's own isolated folder and removed after each translation.
/// </summary>
public sealed class GeminiServer : IGeminiClient
{
    /// <summary>Gemini Helium with low thinking: the fastest available tier for low-latency translation.</summary>
    public const string DefaultModel = "gemini-helium-low";

    /// <summary>
    /// Waits until every stopped agy process has ended and its files are gone. A program
    /// calls this after Stop and before it exits, because the removal runs in the background.
    /// </summary>
    public static void WaitForCleanup(TimeSpan limit) => GeminiConnection.WaitForCleanup(limit);

    internal static string NormalizeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return DefaultModel;
        var trimmed = model.Trim();
        // Retired Gemini 3.8 models and earlier slower defaults migrate to Helium Low.
        if (trimmed.StartsWith("gemini-3.8-", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("gemini-4-neon-low", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("gemini-4-hydrogen-low", StringComparison.OrdinalIgnoreCase))
            return DefaultModel;
        return trimmed;
    }

    /// <summary>
    /// Picks the requested model when the agy CLI offers it, or falls back to the best available
    /// low-thinking Gemini model so future model retirements never break translation.
    /// </summary>
    internal static string ResolveModel(string requested, IReadOnlyList<string> available)
    {
        if (available.Count == 0) return requested;
        if (available.Contains(requested, StringComparer.OrdinalIgnoreCase)) return requested;
        if (available.Contains(DefaultModel, StringComparer.OrdinalIgnoreCase)) return DefaultModel;
        return available.FirstOrDefault(m => m.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                             && !m.Contains("orchestrator", StringComparison.OrdinalIgnoreCase)
                                             && m.EndsWith("-low", StringComparison.OrdinalIgnoreCase))
            ?? available.FirstOrDefault(m => m.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                             && !m.Contains("orchestrator", StringComparison.OrdinalIgnoreCase))
            ?? available[0];
    }

    readonly Func<IGeminiConnection> _factory;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly object _state = new();
    readonly TimeSpan _timeout, _agentWait;
    readonly LinkedList<CacheEntry> _cache = new();
    int _cacheChars;
    CancellationTokenSource _generation = new();
    IGeminiConnection? _connection;

    const int MaxCacheEntries = 32;
    const int MaxCacheChars = 100_000;

    readonly record struct CacheKey(string Text, string Target, string Source, string Model, string Tone, bool Explain);
    readonly record struct CacheEntry(CacheKey Key, string Translation, string? DetectedLang, string? Explanation, int Chars);

    // A session started ahead of time on the current connection, with its model already set, so a
    // translation does not wait for the agy CLI to start the session's worker process.
    string? _readySession;
    string _readyModel = DefaultModel;
    string _lastModel = DefaultModel;
    IReadOnlyList<string> _availableModels = [];

    public GeminiServer() : this(() => new GeminiConnection()) { }
    internal GeminiServer(Func<IGeminiConnection> factory, TimeSpan? timeout = null, TimeSpan? agentWait = null)
    {
        _factory = factory;
        _timeout = timeout ?? TimeSpan.FromSeconds(90);
        // In a live run the command list arrived about 30 ms after the session started.
        _agentWait = agentWait ?? TimeSpan.FromSeconds(5);
    }

    CancellationToken Generation { get { lock (_state) return _generation.Token; } }

    public void WarmUp()
    {
        var generation = Generation;
        _ = WarmUpAsync(generation);
    }

    async Task WarmUpAsync(CancellationToken generation)
    {
        try { await CheckAuthAsync(generation); }
        catch (Exception) { } // A menu check or translation reports the failure.
    }

    public void Stop()
    {
        IGeminiConnection? connection;
        lock (_state)
        {
            var previous = _generation;
            _generation = new();
            connection = _connection;
            _connection = null;
            _readySession = null;
            _availableModels = [];
            _cache.Clear();
            _cacheChars = 0;
            // Cancelled inside the lock so no request outlives the disconnect unnoticed.
            previous.Cancel();
        }
        connection?.Dispose();
    }

    bool TryGetCached(CacheKey key, out (string Text, string? DetectedLang, string? Explanation) value)
    {
        lock (_state)
        {
            for (var node = _cache.First; node != null; node = node.Next)
            {
                if (node.Value.Key != key) continue;
                _cache.Remove(node);
                _cache.AddLast(node);
                value = (node.Value.Translation, node.Value.DetectedLang, node.Value.Explanation);
                return true;
            }
        }
        value = default;
        return false;
    }

    void RememberCached(CacheKey key, string translation, string? detectedLang, string? explanation, CancellationToken generation)
    {
        var chars = key.Text.Length + translation.Length + (explanation?.Length ?? 0);
        if (chars > MaxCacheChars) return;
        lock (_state)
        {
            if (generation.IsCancellationRequested) return;
            for (var node = _cache.First; node != null; node = node.Next)
            {
                if (node.Value.Key != key) continue;
                _cacheChars -= node.Value.Chars;
                _cache.Remove(node);
                break;
            }
            _cache.AddLast(new CacheEntry(key, translation, detectedLang, explanation, chars));
            _cacheChars += chars;
            while (_cache.Count > MaxCacheEntries || _cacheChars > MaxCacheChars)
            {
                var oldest = _cache.First!;
                _cacheChars -= oldest.Value.Chars;
                _cache.RemoveFirst();
            }
        }
    }

    void DropConnection()
    {
        IGeminiConnection? connection;
        lock (_state) { connection = _connection; _connection = null; _readySession = null; _availableModels = []; }
        connection?.Dispose();
    }

    /// <summary>
    /// Starts a session and sets its model, without sending any text. Null when not signed in. A
    /// session is only used once it is confirmed to run the app's agent, see ConfirmTranslationAgentAsync.
    /// When this throws, the caller drops the connection, which also removes the session's files.
    /// </summary>
    async Task<string?> PrepareSessionAsync(IGeminiConnection connection, string model, CancellationToken ct)
    {
        var session = await NewSessionAsync(connection, GeminiConnection.WorkingDirectoryOf(connection), ct);
        if (session == null) return null;
        var (sessionId, available) = session.Value;
        var effectiveModel = ResolveModel(model, available);
        await connection.RequestAsync("session/set_model", new { sessionId, modelId = effectiveModel }, ct);
        await ConfirmTranslationAgentAsync(connection, sessionId, _agentWait, ct);
        lock (_state)
        {
            _readySession = sessionId;
            _readyModel = effectiveModel;
            if (available.Count > 0) _availableModels = available;
        }
        return sessionId;
    }

    /// <summary>
    /// The commands agy 1.5.9+ offers in a session of the app's agent. Its default coding agent
    /// offers more, such as goal, compact, schedule and browser, which come with its built-in tools.
    /// </summary>
    internal static readonly IReadOnlySet<string> TranslationAgentCommands = new HashSet<string>(["plan", "grill-me", "learn"]);

    /// <summary>
    /// The session/new answer does not name the agent or its tools, so the app checks the command
    /// list the agy CLI announces right after a session starts. Text is only sent when that list
    /// arrived and holds nothing beyond the commands of the app's agent. A session of the default
    /// coding agent, or one whose list never arrives, is refused.
    /// </summary>
    internal static async Task ConfirmTranslationAgentAsync(IGeminiConnection connection, string sessionId, TimeSpan wait, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(wait);
        while (true)
        {
            foreach (var note in connection.TakeNotifications())
            {
                if (CommandsOf(sessionId, note) is not { } commands) continue;
                if (commands.All(TranslationAgentCommands.Contains)) return;
                throw new Exception(Loc.StatusGeminiAgentUnconfirmed);
            }
            try { await Task.Delay(20, limit.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new Exception(Loc.StatusGeminiAgentUnconfirmed); }
        }
    }

    static IReadOnlyList<string>? CommandsOf(string sessionId, JsonElement note)
    {
        if (!note.TryGetProperty("method", out var method) || method.GetString() != "session/update"
            || !note.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object
            || !p.TryGetProperty("sessionId", out var sid) || sid.GetString() != sessionId
            || !p.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object
            || !update.TryGetProperty("sessionUpdate", out var kind) || kind.GetString() != "available_commands_update"
            || !update.TryGetProperty("availableCommands", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        var names = new List<string>();
        foreach (var command in list.EnumerateArray())
            // A command without a readable name counts as unknown, which refuses the session.
            names.Add(command.ValueKind == JsonValueKind.Object && command.TryGetProperty("name", out var n)
                      && n.ValueKind == JsonValueKind.String ? n.GetString()! : "");
        return names;
    }

    /// <summary>
    /// Closes a finished or cancelled session in the background so the UI receives completed
    /// translations immediately, and optionally prepares the next session while idle.
    /// </summary>
    async Task FinishSessionAsync(IGeminiConnection connection, string? sessionId, bool prepareNext, CancellationToken generation)
    {
        try
        {
            await _gate.WaitAsync(generation);
            try
            {
                IGeminiConnection? current;
                string model;
                lock (_state) { current = _connection; model = _lastModel; }
                if (!ReferenceEquals(current, connection) || connection.HasExited) return;
                if (sessionId != null) await CloseSessionAsync(connection, sessionId);
                if (!prepareNext) return;
                lock (_state) if (_readySession != null) return;
                if (connection.HasExited) return;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(generation);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                try { await PrepareSessionAsync(connection, model, timeout.Token); }
                // A failed or timed-out preparation may have left a session behind, and its process
                // is in an unknown state. Dropping it, as every other failure path does, removes both;
                // the next translation starts a new process. After a disconnect Stop has done that already.
                catch (Exception) when (!generation.IsCancellationRequested) { DropConnection(); }
            }
            finally { _gate.Release(); }
        }
        catch (Exception) { } // Nothing is waiting for this; the next translation reports any problem.
    }

    async Task<IGeminiConnection> ReadyAsync(CancellationToken ct)
    {
        IGeminiConnection? connection;
        lock (_state) connection = _connection;
        if (connection is { HasExited: false }) return connection;
        DropConnection();
        // The data folder of a process that was just stopped is still being removed. A new process
        // starts only after that, so the removal cannot delete the new process's settings or session.
        await GeminiConnection.PendingCleanup.WaitAsync(ct);
        lock (_state)
        {
            ct.ThrowIfCancellationRequested();
            connection = _connection = _factory();
        }
        await connection.RequestAsync("initialize", new
        {
            protocolVersion = 1,
            // The app offers no file or terminal access, so the agent cannot ask for any.
            clientCapabilities = new { fs = new { readTextFile = false, writeTextFile = false }, terminal = false },
        }, ct);
        return connection;
    }

    async Task WaitForGateAsync(CancellationToken timeout, CancellationToken ct, CancellationToken generation, string message)
    {
        try { await _gate.WaitAsync(timeout); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !generation.IsCancellationRequested)
        { throw new TimeoutException(message); }
    }

    /// <summary>Starts a session, which needs a valid sign-in but makes no model request.</summary>
    static async Task<(string SessionId, IReadOnlyList<string> AvailableModels)?> NewSessionAsync(IGeminiConnection connection, string cwd, CancellationToken ct)
    {
        try
        {
            var result = await connection.RequestAsync("session/new", new { cwd, mcpServers = Array.Empty<object>() }, ct);
            if (!result.TryGetProperty("sessionId", out var id) || id.GetString() is not { Length: > 0 } sessionId)
                return null;
            var available = new List<string>();
            if (result.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Object
                && models.TryGetProperty("availableModels", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("modelId", out var mid)
                        && mid.ValueKind == JsonValueKind.String && mid.GetString() is { Length: > 0 } m)
                        available.Add(m);
            }
            return (sessionId, available);
        }
        catch (GeminiRequestException ex) when (ex.IsSignInRequired) { return null; }
    }

    static async Task CloseSessionAsync(IGeminiConnection connection, string sessionId)
    {
        // The close request itself is cancelled after five seconds. A reply that arrives later finds
        // no request waiting for it and is dropped, so it can never reach the next request.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await connection.RequestAsync("session/close", new { sessionId }, limit.Token); }
        catch (Exception) { } // Closing only frees memory early; the files are removed either way.
        connection.ForgetSession(sessionId);
    }

    public async Task<bool> CheckAuthAsync(CancellationToken ct = default)
    {
        var generation = Generation;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, generation);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        await WaitForGateAsync(timeout.Token, ct, generation, Loc.StatusGeminiAuthTimeout);
        try
        {
            var connection = await ReadyAsync(timeout.Token);
            // A session can only be started while signed in. It becomes the ready session for the
            // first translation, so the check costs nothing extra.
            lock (_state) if (_readySession != null) return true;
            string model;
            lock (_state) model = _lastModel;
            if (await PrepareSessionAsync(connection, model, timeout.Token) == null) { DropConnection(); return false; }
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !generation.IsCancellationRequested)
        { DropConnection(); throw new TimeoutException(Loc.StatusGeminiAuthTimeout); }
        catch (GeminiRequestException ex) when (ex.IsSignInRequired) { DropConnection(); return false; }
        catch { DropConnection(); throw; }
        finally { _gate.Release(); }
    }

    public async Task<(string Text, string? DetectedLang, string? Explanation)> TranslateAsync(string text, string target,
        string source, string? model, string tone, CancellationToken ct, Action<string>? onPartial = null, bool explain = false)
    {
        ct.ThrowIfCancellationRequested();
        if (text.Length > DeepLApi.MaxChars) throw new ArgumentException($"Text exceeds {DeepLApi.MaxChars} characters.", nameof(text));
        model = NormalizeModel(model);
        tone = TranslationPrompt.NormalizeTone(tone);
        var effectiveExplain = explain && TranslationPrompt.IsWordOrPhrase(text);
        var cacheKey = new CacheKey(text, target, source, model, tone, effectiveExplain);
        if (TryGetCached(cacheKey, out var cached)) return cached;

        var generation = Generation;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, generation);
        timeout.CancelAfter(_timeout);
        await WaitForGateAsync(timeout.Token, ct, generation, Loc.StatusGeminiTimeout);
        var translated = false;
        IGeminiConnection? activeConnection = null;
        string? sessionToClose = null;
        try
        {
            var connection = await ReadyAsync(timeout.Token);
            activeConnection = connection;
            string? sessionId;
            string readyModel;
            IReadOnlyList<string> availableModels;
            lock (_state) { sessionId = _readySession; readyModel = _readyModel; availableModels = _availableModels; _readySession = null; _lastModel = model; }
            if (sessionId == null)
            {
                sessionId = await PrepareSessionAsync(connection, model, timeout.Token) ?? throw new GeminiSignInException();
                lock (_state) { readyModel = _readyModel; availableModels = _availableModels; }
            }
            lock (_state) if (_readySession == sessionId) _readySession = null;
            sessionToClose = sessionId;
            if (connection is GeminiConnection real) GeminiConnection.SweepSessions(real.DataDir, [sessionId]);
            var effectiveModel = ResolveModel(model, availableModels);
            if (!string.Equals(readyModel, effectiveModel, StringComparison.OrdinalIgnoreCase))
                await connection.RequestAsync("session/set_model", new { sessionId, modelId = effectiveModel }, timeout.Token);
            connection.TakeNotifications();

            var streamed = onPartial != null ? new StringBuilder() : null;
            var timeoutToken = timeout.Token;
            var promptDone = 0;
            if (onPartial != null)
            {
                connection.SetNotificationHandler(note =>
                {
                    if (Volatile.Read(ref promptDone) != 0 || timeoutToken.IsCancellationRequested) return;
                    if (TryExtractTextChunk(sessionId, note) is not { Length: > 0 } chunk) return;
                    streamed!.Append(chunk);
                    if (Volatile.Read(ref promptDone) == 0 && TranslationPrompt.VisiblePart(streamed.ToString()) is { } visible)
                        onPartial(visible);
                });
            }
            JsonElement result;
            try
            {
                result = await connection.RequestAsync("session/prompt", new
                {
                    sessionId,
                    prompt = new[] { new { type = "text", text = TranslationPrompt.BuildPrompt(text, target, source, tone, effectiveExplain) } },
                }, timeoutToken);
            }
            finally
            {
                Interlocked.Exchange(ref promptDone, 1);
                if (onPartial != null) connection.SetNotificationHandler(null);
            }
            var answer = CollectAnswer(sessionId, connection.TakeNotifications(), connection.AgentAskedForSomething);
            if (!result.TryGetProperty("stopReason", out var stop) || stop.GetString() != "end_turn")
                throw new Exception(Loc.StatusGeminiFailed);
            var parsed = TranslationPrompt.ParseReplyWithNote(answer);
            translated = true;
            RememberCached(cacheKey, parsed.Text, parsed.DetectedLang, parsed.Explanation, generation);
            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !generation.IsCancellationRequested)
        {
            // Keep the warm agy acp parent process alive only when a confirmed session was already
            // running and can be closed cleanly in the background. If cancellation interrupted
            // initialize or session preparation, drop the connection so nothing uninitialized leaks.
            if (sessionToClose == null || activeConnection is not { HasExited: false })
            {
                sessionToClose = null;
                DropConnection();
            }
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !generation.IsCancellationRequested)
        { sessionToClose = null; DropConnection(); throw new TimeoutException(Loc.StatusGeminiTimeout); }
        catch (UnusableReplyException) { throw; } // the connection is fine; the window asks once more
        // A sign-in that ran out while the app was open shows up on the prompt, not on session/new.
        catch (GeminiRequestException ex) when (ex.IsSignInRequired) { sessionToClose = null; DropConnection(); throw new GeminiSignInException(); }
        catch { sessionToClose = null; DropConnection(); throw; } // no model retry; the request may already count against usage
        finally
        {
            _gate.Release();
            if (activeConnection is { HasExited: false } && (sessionToClose != null || translated) && !generation.IsCancellationRequested)
                _ = FinishSessionAsync(activeConnection, sessionToClose, prepareNext: translated, generation);
        }
    }

    /// <summary>
    /// Joins the answer chunks of one session. Any sign of a tool, or the agent asking the app for
    /// something, ends the translation without showing the answer.
    /// </summary>
    internal static string CollectAnswer(string sessionId, IReadOnlyList<JsonElement> notifications, bool agentAsked)
    {
        if (agentAsked) throw new Exception(Loc.StatusGeminiUnexpectedTool);
        var answer = new StringBuilder();
        foreach (var n in notifications)
        {
            if (n.ValueKind != JsonValueKind.Object) continue;
            if (!n.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String || method.GetString() != "session/update") continue;
            if (!n.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object) continue;
            if (!p.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String || sid.GetString() != sessionId) continue;
            if (!p.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object) continue;
            var kind = update.TryGetProperty("sessionUpdate", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            if (kind is "tool_call" or "tool_call_update") throw new Exception(Loc.StatusGeminiUnexpectedTool);
            if (kind == "agent_message_chunk" && update.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object
                && content.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "text"
                && content.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                answer.Append(text.GetString());
        }
        return answer.ToString();
    }

    static string? TryExtractTextChunk(string sessionId, JsonElement n)
    {
        if (n.ValueKind != JsonValueKind.Object) return null;
        if (!n.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String || method.GetString() != "session/update") return null;
        if (!n.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object) return null;
        if (!p.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String || sid.GetString() != sessionId) return null;
        if (!p.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object) return null;
        if (!update.TryGetProperty("sessionUpdate", out var k) || k.ValueKind != JsonValueKind.String || k.GetString() != "agent_message_chunk") return null;
        if (!update.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object) return null;
        if (!content.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "text") return null;
        return content.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
    }
}

/// <summary>An error answer to a JSON-RPC request.</summary>
internal sealed class GeminiRequestException(int? code, string message) : Exception(message)
{
    /// <summary>The Agent Client Protocol's error code for "Authentication required".</summary>
    internal const int AuthRequiredCode = -32000;
    /// <summary>How agy words a missing sign-in in its own log.</summary>
    internal const string NotSignedInText = "not logged into";
    public int? Code { get; } = code;
    public bool IsSignInRequired => Code == AuthRequiredCode || Message.Contains(NotSignedInText, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// JSON-RPC over the agent's standard input and output. One loop reads everything the agent sends:
/// replies go to the waiting request with the same id, notifications are queued in order, and a
/// reply whose request already gave up is dropped. A tool call or a request from the agent ends
/// the channel at once and calls onToolUse, which stops the process, so a tool is not left running
/// until the turn ends.
/// </summary>
internal sealed class AcpChannel
{
    const int MaxNotifications = 4096;
    const int MaxLineLength = 1_000_000;

    readonly TextReader _output;
    readonly TextWriter _input;
    readonly Action _onToolUse;
    readonly SemaphoreSlim _write = new(1, 1);
    readonly object _lock = new();
    readonly Dictionary<int, TaskCompletionSource<JsonElement>> _pending = [];
    readonly Queue<JsonElement> _notifications = new();
    string? _closed;
    int _id;
    volatile bool _agentAsked;
    Action<JsonElement>? _onNotification;

    public AcpChannel(TextReader output, TextWriter input, Action onToolUse)
    {
        _output = output; _input = input; _onToolUse = onToolUse;
        _ = Task.Run(ReadLoopAsync);
    }

    public bool AgentAskedForSomething => _agentAsked;
    public bool IsClosed { get { lock (_lock) return _closed != null; } }
    public void SetNotificationHandler(Action<JsonElement>? handler) => Volatile.Write(ref _onNotification, handler);

    public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int id;
        lock (_lock)
        {
            if (_closed != null) throw new Exception(_closed);
            id = ++_id;
            _pending[id] = reply;
        }
        try
        {
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, ct);
            return await reply.Task.WaitAsync(ct);
        }
        finally { lock (_lock) _pending.Remove(id); }
    }

    public IReadOnlyList<JsonElement> TakeNotifications()
    {
        lock (_lock)
        {
            var all = _notifications.ToArray();
            _notifications.Clear();
            return all;
        }
    }

    async Task WriteAsync(object message, CancellationToken ct)
    {
        var line = JsonSerializer.Serialize(message);
        await _write.WaitAsync(ct);
        try
        {
            await _input.WriteLineAsync(line.AsMemory(), ct);
            await _input.FlushAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // A write that stopped halfway leaves the agent with a broken line, so the channel is not used again.
            Close(Loc.StatusGeminiFailed);
            if (ex is OperationCanceledException) throw;
            throw new Exception(Loc.StatusGeminiFailed);
        }
        finally { _write.Release(); }
    }

    async Task ReadLoopAsync()
    {
        try
        {
            while (await _output.ReadLineAsync() is { } line)
            {
                if (line.Length > MaxLineLength) break;
                if (line.Length == 0) continue;
                JsonElement message;
                try { using var doc = JsonDocument.Parse(line); message = doc.RootElement.Clone(); }
                catch (JsonException) { continue; } // a stray log line
                if (message.ValueKind != JsonValueKind.Object) continue;
                var hasMethod = message.TryGetProperty("method", out _);
                var hasId = message.TryGetProperty("id", out var id);
                if (hasMethod && hasId)
                {
                    // The agent asks the app for something (a permission, a file, a terminal). That
                    // never belongs to a translation, so the agent is stopped instead of answered.
                    _agentAsked = true;
                    ToolUsed();
                    continue;
                }
                if (hasMethod)
                {
                    var isTool = IsToolUpdate(message);
                    if (isTool) ToolUsed();
                    bool full;
                    lock (_lock) { full = _notifications.Count >= MaxNotifications; if (!full) _notifications.Enqueue(message); }
                    if (!isTool && !full && Volatile.Read(ref _onNotification) is { } notify)
                        try { notify(message); } catch (Exception) { }
                    if (full) break;
                    continue;
                }
                if (!hasId || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var number)) continue;
                TaskCompletionSource<JsonElement>? waiting;
                lock (_lock) _pending.Remove(number, out waiting);
                if (waiting == null) continue; // its request gave up, so the late reply goes nowhere
                if (message.TryGetProperty("error", out var error))
                    waiting.TrySetException(new GeminiRequestException(
                        error.TryGetProperty("code", out var code) && code.TryGetInt32(out var c) ? c : null,
                        error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : ""));
                else
                    waiting.TrySetResult(message.TryGetProperty("result", out var result) ? result : default);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        Close(Loc.StatusGeminiFailed);
    }

    static bool IsToolUpdate(JsonElement message) =>
        message.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
        && p.TryGetProperty("update", out var update) && update.ValueKind == JsonValueKind.Object
        && update.TryGetProperty("sessionUpdate", out var kind) && kind.GetString() is "tool_call" or "tool_call_update";

    void ToolUsed()
    {
        Close(Loc.StatusGeminiUnexpectedTool);
        try { _onToolUse(); } catch (Exception) { }
    }

    /// <summary>Fails every waiting request and every later one with the first reason given.</summary>
    void Close(string reason)
    {
        TaskCompletionSource<JsonElement>[] waiting;
        lock (_lock)
        {
            _closed ??= reason;
            reason = _closed;
            waiting = [.. _pending.Values];
            _pending.Clear();
        }
        foreach (var request in waiting) request.TrySetException(new Exception(reason));
    }
}

/// <summary>
/// A private "agy acp" process. It runs in its own working folder that holds only the app's agent
/// definition, keeps its data in an isolated folder, and never opens a socket.
/// </summary>
internal sealed class GeminiConnection : IGeminiConnection
{
    internal const string AgentName = "nax-translate";
    /// <summary>The agy data subfolder for the app. It only ever holds the app's sessions.</summary>
    internal const string DataFolderName = "nax-translate-agy";

    internal static string DataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", DataFolderName);

    /// <summary>
    /// The app's agent. excludeDefaultComponents drops the CLI's built-in tools and coding prompt,
    /// and the empty lists stop rules, skills, plugins, hooks, subagents and MCP servers from being
    /// inherited. The text after the heading is the whole system prompt.
    /// </summary>
    internal static string AgentDefinition =>
        "---\n" +
        $"name: {AgentName}\n" +
        "description: Translation engine for Nax-Translate. Translates the given text and does nothing else.\n" +
        "excludeDefaultComponents: true\n" +
        "tools: []\nskills: []\nrules: []\nagents: []\nplugins: []\nhooks: []\n" +
        "inheritMcp: false\nsubagent: false\nmainAgent: true\n" +
        "---\n" +
        "# Translation engine\n" +
        TranslationPrompt.Instructions + "\n";

    /// <summary>
    /// --process-per-session serves every session from its own worker, which ends when the session
    /// is closed. --gemini-dir points the agy CLI at an empty private folder inside the working
    /// directory so globally installed user plugins, rules, hooks and MCP servers in %USERPROFILE%\.gemini
    /// are never loaded, while the Google sign-in in the Windows credential store still works.
    /// </summary>
    internal static IReadOnlyList<string> BuildArgs(string geminiDir) =>
    [
        "acp", "--agent", AgentName, "--disable-telemetry",
        "--include-default-customizations=false", "--gemini-dir=" + geminiDir,
        "--app-data-dir=" + DataFolderName, "--process-per-session",
    ];

    /// <summary>Removes API keys and gateway settings, so translations always use the Google sign-in.</summary>
    internal static void PrepareEnvironment(IDictionary<string, string?> env)
    {
        foreach (var key in env.Keys.ToArray())
            if (key.StartsWith("GEMINI_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("GOOGLE_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("AGY_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase)) env.Remove(key);
    }

    internal static string? FindExecutable()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try { var path = Path.Combine(dir.Trim('"'), "agy.exe"); if (File.Exists(path)) return path; }
            catch (ArgumentException) { }
        }
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
        return File.Exists(installed) ? installed : null;
    }

    /// <summary>
    /// Deletes the app's legacy agy data folder: the sessions of a run that ended without cleaning up,
    /// for example after a crash. Called at start and after the process is stopped.
    /// </summary>
    internal static void WipeData(string? root = null)
    {
        root ??= DataRoot;
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Settings for the app's isolated agy data folder. "strict" makes agy ask the app
    /// before every tool action, file reads included, and the app never allows one: a request ends
    /// the process. Checked with agy 1.5.9 on 2026-11-15: even its default coding agent then asked
    /// before writing or reading a file, and nothing was written while the request was unanswered.
    /// Without this setting, the default agent wrote a file before the app heard about the tool call.
    /// </summary>
    internal const string Settings = """{ "toolPermission": "strict" }""";

    /// <summary>Writes the settings. A process is only started once they are in place.</summary>
    internal static void WriteSettings(string? root = null)
    {
        root ??= DataRoot;
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "settings.json"), Settings, new UTF8Encoding(false));
    }

    static readonly object CleanupLock = new();
    static Task _pendingCleanup = Task.CompletedTask;

    /// <summary>Finishes when every stopped process has ended and its files have been removed.</summary>
    internal static Task PendingCleanup { get { lock (CleanupLock) return _pendingCleanup; } }

    /// <summary>Waits for the cleanup at exit, so the app's Gemini files do not outlive it.</summary>
    internal static void WaitForCleanup(TimeSpan limit)
    {
        try { PendingCleanup.Wait(limit); } catch (Exception) { }
    }

    internal static string WorkingDirectoryOf(IGeminiConnection connection) =>
        connection is GeminiConnection real ? real._directory : Path.GetTempPath();

    readonly Process _process;
    readonly string _directory;
    internal string DataDir { get; }
    readonly AcpChannel _channel;
    int _disposed;
    public bool AgentAskedForSomething => _channel.AgentAskedForSomething;
    public bool HasExited
    {
        get
        {
            if (_channel.IsClosed) return true;
            try { return _process.HasExited; } catch (InvalidOperationException) { return true; }
        }
    }

    internal GeminiConnection()
    {
        var exe = FindExecutable() ?? throw new GeminiNotFoundException();
        _directory = TempWork.NewFolder();
        var geminiDir = Path.Combine(_directory, ".gemini");
        DataDir = Path.Combine(geminiDir, DataFolderName);
        WriteSettings(DataDir);
        var agents = Path.Combine(_directory, ".agents", "agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, AgentName + ".md"), AgentDefinition, new UTF8Encoding(false));
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = _directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        PrepareEnvironment(start.Environment);
        foreach (var arg in BuildArgs(geminiDir)) start.ArgumentList.Add(arg);
        _process = new Process { StartInfo = start };
        try { _process.Start(); }
        catch (Win32Exception) { _process.Dispose(); TempWork.Remove(_directory); throw new GeminiNotFoundException(); }
        _channel = new AcpChannel(_process.StandardOutput, _process.StandardInput, KillNow);
        _ = DrainErrorsAsync();
    }

    /// <summary>Ends the process and its session workers at once, which also ends any tool they started.</summary>
    void KillNow()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException) { }
    }

    async Task DrainErrorsAsync()
    {
        try { while (await _process.StandardError.ReadLineAsync() != null) { } }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    public Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct) =>
        _channel.RequestAsync(method, parameters, ct);

    public IReadOnlyList<JsonElement> TakeNotifications() => _channel.TakeNotifications();
    public void SetNotificationHandler(Action<JsonElement>? handler) => _channel.SetNotificationHandler(handler);

    /// <summary>
    /// Deletes a closed session's saved conversation and side files. The session's worker releases
    /// them a moment after the close, so what is still locked is retried in the background for a few seconds.
    /// </summary>
    public void ForgetSession(string sessionId)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(sessionId, @"\A[A-Za-z0-9-]+\z")) return;
        if (!TryDeleteSession(DataDir, sessionId)) _ = RetryDeleteAsync(DataDir, sessionId);
    }

    static async Task RetryDeleteAsync(string root, string sessionId)
    {
        for (var i = 0; i < 25; i++)
        {
            await Task.Delay(200);
            if (TryDeleteSession(root, sessionId)) return;
        }
    }

    /// <summary>Deletes every file the agy CLI keeps for one session. True when none is left.</summary>
    internal static bool TryDeleteSession(string root, string sessionId)
    {
        var done = true;
        foreach (var path in new[]
        {
            Path.Combine(root, "conversations", sessionId + ".db"),
            Path.Combine(root, "conversations", sessionId + ".db-wal"),
            Path.Combine(root, "conversations", sessionId + ".db-shm"),
            Path.Combine(root, "annotations", sessionId + ".pbtxt"),
        })
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { done = false; }
        try { var brain = Path.Combine(root, "brain", sessionId); if (Directory.Exists(brain)) Directory.Delete(brain, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { done = false; }
        return done;
    }

    /// <summary>
    /// Deletes the saved conversations of every session except the given ones, which are still in
    /// use. Catches anything an earlier cleanup could not remove, for example after a cancelled request.
    /// </summary>
    internal static void SweepSessions(string root, IReadOnlyCollection<string> keep)
    {
        try
        {
            var dir = Path.Combine(root, "conversations");
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*.db"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (!keep.Contains(id)) TryDeleteSession(root, id);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        KillNow();
        // Waiting for the process to end and deleting its files can take a second, so it runs in the
        // background instead of holding up the window. The next process waits for it, see PendingCleanup.
        lock (CleanupLock) _pendingCleanup = _pendingCleanup.ContinueWith(_ => Cleanup(), TaskScheduler.Default);
    }

    void Cleanup()
    {
        try { _process.WaitForExit(2000); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        _process.Dispose();
        TempWork.Remove(_directory);
        // The agy CLI also keeps summaries and caches of the sessions; none of it is needed again.
        WipeData();
    }
}

/// <summary>
/// Private working folders for the Gemini engine, %TEMP%\Nax-Translate\&lt;id&gt;. Nothing of the
/// owner's is ever in them, so leftovers can be removed without asking.
/// </summary>
internal static class TempWork
{
    internal static string Root => Path.Combine(Path.GetTempPath(), "Nax-Translate");

    internal static string NewFolder()
    {
        var dir = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Deletes the folder and, once it is the last one, the Nax-Translate folder too. True when it is gone.</summary>
    internal static bool Remove(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            var parent = Path.GetDirectoryName(dir);
            if (parent != null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return !Directory.Exists(dir); }
    }

    /// <summary>
    /// Removes the folders a crashed or killed earlier run left behind. Called once at start, before
    /// the first Gemini connection, so no folder in use is touched.
    /// </summary>
    internal static void RemoveLeftovers(string? root = null)
    {
        root ??= Root;
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.EnumerateDirectories(root)) Remove(dir);
            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
