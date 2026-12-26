using System.Collections.ObjectModel;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgentWorkspace.Desktop.Services;

public sealed partial class NotificationItem : ObservableObject
{
    public required string Id { get; init; }
    public required string Key { get; init; }
    public NotificationSeverity Severity { get; init; }
    public required string Title { get; init; }
    public string Detail { get; init; } = "";
    public string Source { get; init; } = "";
    public DateTimeOffset FirstAt { get; init; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CountText)), NotifyPropertyChangedFor(nameof(HasCount))] private int _count = 1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TimeText))] private DateTimeOffset _lastAt;
    public DateTimeOffset ToastShownAt { get; set; }
    public string CountText => Count > 1 ? $"×{Count:N0}" : "";
    public bool HasCount => Count > 1;
    public string TimeText => LastAt.ToLocalTime().ToString("HH:mm:ss");
    public bool IsError => Severity == NotificationSeverity.Error;
    public bool IsWarning => Severity == NotificationSeverity.Warning;
    public bool IsInfo => Severity == NotificationSeverity.Info;
    public bool HasDetail => Detail.Length > 0;
    public string Glyph => Severity switch { NotificationSeverity.Error => "✖", NotificationSeverity.Warning => "▲", _ => "ℹ" };
    public NotificationRecord ToRecord(bool dismissed = false) => new() { Id = Id, Severity = Severity, Title = Title, Detail = Detail, Source = Source, Count = Count, Dismissed = dismissed, FirstAt = FirstAt, LastAt = LastAt };
}

/// <summary>
/// Notification pipeline. Producers call <see cref="Notify"/> from any thread at any rate; identical notifications are merged into one
/// entry with a count before anything reaches the UI. At most <see cref="MaxToasts"/> toasts are visible and the persistent centre is bounded,
/// so a storm of 10,000 errors costs one dictionary update each and a handful of UI updates in total.
/// </summary>
public sealed partial class NotificationService : ObservableObject, INotificationSink
{
    public const int MaxToasts = 3;
    public const int MaxCenterItems = 500;
    private const int MaxTitle = 200, MaxDetail = 2000;

    private sealed class Pending { public NotificationSeverity Severity; public string Title = "", Detail = "", Source = ""; public int Count; public DateTimeOffset First, Last; }

    private readonly IUiPump _pump; private readonly INotificationStore? _store; private readonly IClock _clock;
    private readonly object _gate = new();
    private Dictionary<string, Pending> _pending = new();
    private bool _flushScheduled;
    private readonly Dictionary<string, NotificationItem> _byKey = new();   // UI thread only
    private readonly HashSet<string> _known = [];                           // keys present in the centre; guarded by _gate
    private readonly Action<string>? _overflowLog;
    private int _overflowLogged;
    private const int MaxOverflowLogLines = 1000;

    public NotificationService(IUiPump pump, IClock clock, INotificationStore? store = null, Action<string>? overflowLog = null) { _pump = pump; _clock = clock; _store = store; _overflowLog = overflowLog; }

    /// <summary>Persistent centre, newest first. Bounded to <see cref="MaxCenterItems"/> distinct notifications.</summary>
    public ObservableCollection<NotificationItem> Center { get; } = [];
    /// <summary>Currently visible toasts. Never more than <see cref="MaxToasts"/>.</summary>
    public ObservableCollection<NotificationItem> Toasts { get; } = [];

    [ObservableProperty] private int _errorCount;
    [ObservableProperty] private int _warningCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasItems))] private int _totalCount;
    public bool HasItems => TotalCount > 0;
    public bool ToastsEnabled { get; set; } = true;
    public NotificationSeverity ToastMinSeverity { get; set; } = NotificationSeverity.Warning;
    public int ToastSeconds { get; set; } = 8;
    /// <summary>Total number of Notify calls received (diagnostics and tests).</summary>
    public long Received => Interlocked.Read(ref _received);
    private long _received;

    public void Notify(NotificationSeverity severity, string title, string detail = "", string source = "")
    {
        Interlocked.Increment(ref _received);
        title = Clip(title, MaxTitle); detail = Clip(detail, MaxDetail);
        var key = $"{severity}|{source}|{title}|{detail}";
        var now = _clock.UtcNow;
        bool schedule; string? overflowed = null;
        lock (_gate)
        {
            if (!_pending.TryGetValue(key, out var p))
            {
                // A storm of distinct notifications is bounded as well: beyond the centre's capacity, notifications that are
                // not already listed are counted in one overflow entry (and written to the log, up to a limit per burst).
                if (_pending.Count >= MaxCenterItems && !_known.Contains(key))
                {
                    if (_overflowLog != null && _overflowLogged < MaxOverflowLogLines) { _overflowLogged++; overflowed = $"suppressed notification [{severity}] {source}: {title} {detail}"; }
                    key = OverflowKey;
                    if (!_pending.TryGetValue(key, out p)) _pending[key] = p = new Pending { Severity = NotificationSeverity.Warning, Title = "More notifications were suppressed", Detail = $"Too many different notifications arrived at once. They are counted here; the first {MaxOverflowLogLines:N0} of a burst are written to the application log.", Source = "notifications", First = now };
                }
                else _pending[key] = p = new Pending { Severity = severity, Title = title, Detail = detail, Source = source, First = now };
            }
            p.Count++; p.Last = now;
            schedule = !_flushScheduled;
            _flushScheduled = true;
        }
        if (overflowed != null) _overflowLog!(overflowed);
        if (schedule) _pump.Post(Flush);
    }

    private const string OverflowKey = "overflow";
    private void Known(string key, bool present) { lock (_gate) { if (present) _known.Add(key); else _known.Remove(key); } }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private void Flush()
    {
        Dictionary<string, Pending> batch;
        lock (_gate) { batch = _pending; _pending = new(); _flushScheduled = false; _overflowLogged = 0; }
        foreach (var (key, p) in batch)
        {
            if (_byKey.TryGetValue(key, out var item))
            {
                item.Count += p.Count; item.LastAt = p.Last;
                var idx = Center.IndexOf(item);
                if (idx > 0) Center.Move(idx, 0);
            }
            else
            {
                item = new NotificationItem { Id = Ids.New("ntf"), Key = key, Severity = p.Severity, Title = p.Title, Detail = p.Detail, Source = p.Source, FirstAt = p.First, Count = p.Count, LastAt = p.Last };
                _byKey[key] = item; Known(key, true);
                Center.Insert(0, item);
                while (Center.Count > MaxCenterItems)
                {
                    // Evict the oldest entry that occurred only once; repeated notifications (the "×10,000" kind) are the ones worth keeping.
                    var at = Center.Count - 1;
                    for (var i = Center.Count - 1; i > 0; i--) if (Center[i].Count <= 1) { at = i; break; }
                    var old = Center[at];
                    Center.RemoveAt(at); _byKey.Remove(old.Key); Known(old.Key, false); Toasts.Remove(old);
                    _ = _store?.UpsertAsync(old.ToRecord(dismissed: true));
                }
            }
            if (ToastsEnabled && p.Severity >= ToastMinSeverity && !Toasts.Contains(item))
            {
                item.ToastShownAt = _clock.UtcNow;
                Toasts.Insert(0, item);
                while (Toasts.Count > MaxToasts) Toasts.RemoveAt(Toasts.Count - 1);
            }
            else if (Toasts.Contains(item)) item.ToastShownAt = _clock.UtcNow;
            _ = _store?.UpsertAsync(item.ToRecord());
        }
        Recount();
    }

    private void Recount()
    {
        int e = 0, w = 0;
        foreach (var i in Center) { if (i.IsError) e++; else if (i.IsWarning) w++; }
        ErrorCount = e; WarningCount = w; TotalCount = Center.Count;
    }

    /// <summary>Loads the persisted, not yet dismissed notifications into the centre. No toasts are shown for old entries.</summary>
    public async Task LoadAsync()
    {
        if (_store == null) return;
        var records = await _store.ListAsync(MaxCenterItems).ConfigureAwait(false);
        _pump.Post(() =>
        {
            foreach (var r in records.Where(r => !r.Dismissed).OrderBy(r => r.LastAt))
            {
                if (_byKey.ContainsKey(r.DedupKey)) continue;
                var item = new NotificationItem { Id = r.Id, Key = r.DedupKey, Severity = r.Severity, Title = r.Title, Detail = r.Detail, Source = r.Source, FirstAt = r.FirstAt, Count = r.Count, LastAt = r.LastAt };
                _byKey[item.Key] = item; Known(item.Key, true); Center.Insert(0, item);
            }
            Recount();
        });
    }

    public void DismissToast(NotificationItem item) => Toasts.Remove(item);

    public void Dismiss(NotificationItem item)
    {
        Toasts.Remove(item);
        if (Center.Remove(item)) { _byKey.Remove(item.Key); Known(item.Key, false); _ = _store?.UpsertAsync(item.ToRecord(dismissed: true)); }
        Recount();
    }

    public void DismissAll()
    {
        Toasts.Clear(); Center.Clear(); _byKey.Clear();
        lock (_gate) _known.Clear();
        _ = _store?.DismissAllAsync();
        Recount();
    }

    /// <summary>Expires toasts. Called by a UI timer; the centre keeps every entry until it is dismissed.</summary>
    public void ExpireToasts()
    {
        if (Toasts.Count == 0) return;
        var now = _clock.UtcNow;
        for (var i = Toasts.Count - 1; i >= 0; i--)
        {
            var t = Toasts[i];
            var life = TimeSpan.FromSeconds(Math.Max(2, ToastSeconds) * (t.IsError ? 3 : 1));
            if (now - t.ToastShownAt > life) Toasts.RemoveAt(i);
        }
    }
}
