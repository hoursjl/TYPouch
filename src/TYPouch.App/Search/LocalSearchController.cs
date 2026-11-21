using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using TYPouch.App.Services;
using TYPouch.Core.Searching;
using TYPouch.Index.Everything;
using TYPouch.Index.Everything.Ipc;

namespace TYPouch.App.Search;

/// <summary>UI-thread search sessions with cancellation, ranked cursors and incremental results.</summary>
public sealed class LocalSearchController : IDisposable
{
    private const int DebounceMs = 40;
    private const uint PageSize = 200;
    private const uint RankingSnapshotSize = 512;
    private readonly IIndexProvider _provider;
    private readonly AppLog? _log;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _debounce;
    private SearchSession? _session;
    private string _pendingText = string.Empty;
    private bool _matchCase;
    private bool _matchFullName;
    private bool _disposed;
    private long _revision;

    public ObservableCollection<SearchHit> Hits { get; } = new();
    public string StatusText { get; private set; } = "正在初始化本地索引…";
    public bool HasResults => Hits.Count > 0;
    public bool HasMore => !_disposed && _session is { } session && session.Phase < session.Stages.Count;
    public bool IsLoading => _session?.Loading == true;
    internal bool IsSearching => _debounce.IsEnabled || IsLoading;
    internal bool CanRetry => HasMore && _session is { Failed: true, Loading: false };
    public event EventHandler? StateChanged;

    public LocalSearchController(Dispatcher dispatcher) : this(dispatcher, new EverythingIndexProvider()) { }

    internal LocalSearchController(Dispatcher dispatcher, AppLog? log)
        : this(dispatcher, new EverythingIndexProvider(log is null ? null : report => LogAttempt(log, report)), log) { }

    private static void LogAttempt(AppLog log, EverythingIpcDiagnostic report)
    {
        bool recovered = report.Attempt > 1 && report.Failure == EverythingIpcFailure.None;
        log.QueueWrite(recovered ? AppLogEvent.IndexQueryRecovered : AppLogEvent.IndexQueryAttempt,
            recovered ? AppLogLevel.Information : AppLogLevel.Debug, report.NativeError,
            report.ElapsedMilliseconds, ((int)report.Failure << 8) | report.Attempt);
    }

    internal LocalSearchController(Dispatcher dispatcher, IIndexProvider provider, AppLog? log = null)
    {
        _dispatcher = dispatcher;
        _provider = provider;
        _log = log;
        _debounce = new DispatcherTimer(DispatcherPriority.Input, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(DebounceMs)
        };
        _debounce.Tick += OnDebounceTick;
        _ = ProbeAsync();
    }

    public void OnQueryTextChanged(string text)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancelSession();
        _debounce.Stop();
        _pendingText = text;
        Hits.Clear();
        bool hasQuery = !string.IsNullOrWhiteSpace(text);
        if (hasQuery) _debounce.Start();
        SetStatus(hasQuery ? "正在搜索…" : "输入关键字搜索本机文件");
    }

    public void SetMatchOptions(bool matchCase, bool matchFullName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_matchCase == matchCase && _matchFullName == matchFullName) return;
        _matchCase = matchCase;
        _matchFullName = matchFullName;
        OnQueryTextChanged(_pendingText);
    }

    public void CancelRunning()
    {
        _debounce.Stop();
        CancelSession();
        if (!_disposed) StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Reset()
    {
        CancelRunning();
        _pendingText = string.Empty;
        Hits.Clear();
        SetStatus("输入关键字搜索本机文件");
    }

    // Scroll callers share the active page; a page adds at most 200 new paths.
    public Task LoadMoreAsync()
    {
        if (!_dispatcher.CheckAccess()) return _dispatcher.InvokeAsync(LoadMoreAsync).Task.Unwrap();
        if (_disposed || _session is not { } session || !HasMore) return Task.CompletedTask;
        if (session.Loading) return session.PageTask;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.PageTask = completion.Task;
        session.Loading = true;
        _ = LoadPageAsync(session, completion);
        return completion.Task;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounce.Stop();
        _debounce.Tick -= OnDebounceTick;
        CancelSession();
        _provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private void CancelSession()
    {
        _revision++;
        var previous = _session;
        _session = null;
        if (previous is null) return;
        // Detach first: even a backend ignoring cancellation cannot publish to the next session.
        previous.Cancellation.Cancel();
        if (!previous.Loading) previous.Cancellation.Dispose();
    }

    private bool IsCurrent(SearchSession session) => !_disposed && ReferenceEquals(_session, session) && !session.Token.IsCancellationRequested;

    private async Task ProbeAsync()
    {
        var revision = _revision;
        long started = Stopwatch.GetTimestamp();
        try
        {
            var status = await _provider.ProbeAsync().ConfigureAwait(true);
            if (_disposed || revision != _revision) return;
            SetStatus(status.State == IndexProviderState.Ready
                ? (status.EngineVersion is { } version ? $"本地索引就绪（Everything {version}）" : "本地索引就绪")
                : "未检测到本地索引引擎，请确认 Everything 已安装并运行");
        }
        catch (Exception ex)
        {
            if (!_disposed) LogFailure(AppLogEvent.IndexProbeFailed, ex, started);
            if (!_disposed && revision == _revision) SetStatus("本地索引探测暂未完成，仍可输入关键字查询");
        }
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        _debounce.Stop();
        if (_disposed || string.IsNullOrWhiteSpace(_pendingText)) return;
        _session = new SearchSession(BuildStages(_pendingText), _pendingText);
        _ = LoadMoreAsync();
    }

    private List<SearchStage> BuildStages(string text)
    {
        var broad = new SearchQuery { Text = text, MaxResults = PageSize, MatchCase = _matchCase };
        var literal = Regex.Escape(text.Trim());
        var exact = broad with { Text = "^" + literal + "$", Regex = true, MatchPath = false, MatchWholeWord = false };
        if (_matchFullName) return new() { new(exact) };
        if (text.IndexOfAny(['*', '?', '|', '<', '>', ':', '"', '\\', '/']) >= 0)
            return new() { new(broad) };
        return new()
        {
            new(exact),
            new(exact with { Text = "^" + literal + @"\.[^.]*$" }, stemOnly: true),
            new(exact with { Text = "^" + literal }),
            new(broad)
        };
    }

    private async Task LoadPageAsync(SearchSession session, TaskCompletionSource completion)
    {
        string? error = null;
        int added = 0;
        long started = Stopwatch.GetTimestamp();
        try
        {
            if (!IsCurrent(session)) return;
            SetStatus(ProgressText(session, loading: true));
            // Count the broad result once; rank subsets overlap and must never be added to that total.
            var broad = session.Stages[^1];
            bool snapshot = session.Stages.Count > 1 && !session.Text.Contains('!');
            if (session.BackendTotal is null)
            {
                if (!await ReadStageAsync(session, broad).ConfigureAwait(true)) return;
                if (snapshot && !broad.Exhausted && session.BackendTotal <= RankingSnapshotSize)
                {
                    var first = broad.Pending;
                    if (!await ReadStageAsync(session, broad, RankingSnapshotSize - broad.Offset).ConfigureAwait(true)) return;
                    broad.Pending = new Queue<SearchHit>(OrderHits(first.Concat(broad.Pending)));
                }
                // A complete bounded snapshot already contains every ranked subset.
                if (snapshot && broad.Exhausted)
                {
                    var comparison = broad.Query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                    string text = session.Text.Trim();
                    int Rank(SearchHit hit) => hit.Name.Equals(text, comparison) ? 0 :
                        !hit.IsFolder && Path.GetFileNameWithoutExtension(hit.Name).Equals(text, comparison) ? 1 :
                        hit.Name.StartsWith(text, comparison) ? 2 : 3;
                    broad.Pending = new Queue<SearchHit>(broad.Pending.OrderBy(Rank));
                    session.Stages.Clear(); session.Stages.Add(broad);
                }
            }
            while (added < PageSize && IsCurrent(session) && session.Phase < session.Stages.Count)
            {
                var stage = session.Stages[session.Phase];
                if (stage.Pending.Count == 0)
                {
                    if (stage.Exhausted) { session.Phase++; continue; }
                    if (!await ReadStageAsync(session, stage).ConfigureAwait(true)) return;
                    if (stage.Pending.Count == 0) continue;
                }
                added += AppendPendingHits(session, stage, (int)PageSize - added);
            }
            // Expose exhaustion immediately when the final buffered page ends exactly at 200.
            while (session.Phase < session.Stages.Count && session.Stages[session.Phase] is { Exhausted: true, Pending.Count: 0 })
                session.Phase++;
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent(session)) error = "本地查询已取消，可继续加载";
        }
        catch (Exception ex)
        {
            if (IsCurrent(session))
            {
                LogFailure(AppLogEvent.IndexQueryFailed, ex, started);
                // A failed ranking or continuation request cannot invalidate a fetched broad page.
                AppendPendingHits(session, session.Stages[^1], (int)PageSize - added);
                error = ex switch
                {
                    EngineNotAvailableException => "未检测到本地索引引擎，可在设置的常规页重试索引准备",
                    EverythingIpcException { Retryable: true } => "本地索引暂未响应 · 已自动重试 · 已加载结果保留",
                    EverythingIpcException { NativeError: 5 } => "本地索引拒绝访问 · 已加载结果保留",
                    EverythingIpcException => "本地索引通信异常 · 已加载结果保留",
                    InvalidDataException => "本地索引返回异常 · 已加载结果保留",
                    _ => "本地查询失败，请稍后重试；已加载结果保留"
                };
            }
        }
        finally
        {
            session.Failed = error is not null;
            session.Loading = false;
            if (IsCurrent(session)) SetStatus(error ?? ProgressText(session, loading: false));
            else session.Cancellation.Dispose();
            completion.TrySetResult();
        }
    }

    private int AppendPendingHits(SearchSession session, SearchStage stage, int limit)
    {
        int added = 0;
        var comparison = stage.Query.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        while (added < limit && IsCurrent(session) && stage.Pending.TryDequeue(out var hit))
        {
            if (stage.StemOnly && (hit.IsFolder || !Path.GetFileNameWithoutExtension(hit.Name).Equals(session.Text.Trim(), comparison))) continue;
            if (!session.Seen.Add(PathIdentity(hit.FullPath))) continue;
            Hits.Add(hit);
            added++;
        }
        return added;
    }

    private void LogFailure(AppLogEvent kind, Exception error, long started)
    {
        var ipc = error as EverythingIpcException;
        // Stable categories distinguish missing engine, malformed replies and unexpected errors.
        int detail = ipc is not null ? (int)ipc.Failure : error is EngineNotAvailableException ? 16 : error is InvalidDataException ? 17 : 18;
        _log?.QueueWrite(kind, AppLogLevel.Warning, ipc?.NativeError ?? error.HResult,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, detail);
    }

    // Canonicalize spelling only; distinct files with the same name remain separate results.
    private static string PathIdentity(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    private async Task<bool> ReadStageAsync(SearchSession session, SearchStage stage, uint? maximum = null)
    {
        var query = stage.Query with { Offset = stage.Offset, MaxResults = maximum ?? stage.Query.MaxResults };
        var batch = await _provider.SearchAsync(query, session.Token).ConfigureAwait(true);
        if (!IsCurrent(session)) return false;
        // Keep the cursor retryable if an inconsistent backend returns no rows before its declared end.
        if (batch.Hits.Count == 0 && stage.Offset < batch.TotalItems)
            throw new InvalidDataException("The index returned an empty page before the declared result count.");
        stage.Offset = (uint)Math.Min(uint.MaxValue, (ulong)stage.Offset + (uint)batch.Hits.Count);
        stage.Exhausted = batch.Hits.Count == 0 || stage.Offset >= batch.TotalItems;
        stage.Pending = new Queue<SearchHit>(OrderHits(batch.Hits));
        if (ReferenceEquals(stage, session.Stages[^1])) session.BackendTotal = batch.TotalItems;
        return true;
    }

    private static IOrderedEnumerable<SearchHit> OrderHits(IEnumerable<SearchHit> hits) => hits
        .OrderBy(hit => hit.Name.Length)
        .ThenBy(hit => hit.FullPath.Count(c => c is '\\' or '/'))
        .ThenBy(hit => hit.FullPath, StringComparer.OrdinalIgnoreCase);

    private string ProgressText(SearchSession session, bool loading)
    {
        if (session.Phase >= session.Stages.Count)
            return Hits.Count == 0 ? "无匹配结果（已加载 0 / 共 0 项）" : $"已加载 {Hits.Count} / 共 {Hits.Count} 项";
        if (session.BackendTotal is null) return "正在搜索…";
        var total = Math.Max((ulong)session.BackendTotal.Value, (ulong)Hits.Count);
        return $"已加载 {Hits.Count} / 共 {total} 项" + (loading ? "，正在加载…" : "");
    }

    private void SetStatus(string text)
    {
        StatusText = text;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class SearchStage(SearchQuery query, bool stemOnly = false)
    {
        public SearchQuery Query { get; } = query;
        public bool StemOnly { get; } = stemOnly;
        public uint Offset { get; set; }
        public bool Exhausted { get; set; }
        public Queue<SearchHit> Pending { get; set; } = new();
    }

    private sealed class SearchSession(List<SearchStage> stages, string text)
    {
        public List<SearchStage> Stages { get; } = stages;
        public string Text { get; } = text;
        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationToken Token => Cancellation.Token;
        public HashSet<string> Seen { get; } = new(StringComparer.OrdinalIgnoreCase);
        public uint? BackendTotal { get; set; }
        public int Phase { get; set; }
        public bool Loading { get; set; }
        public bool Failed { get; set; }
        public Task PageTask { get; set; } = Task.CompletedTask;
    }
}
