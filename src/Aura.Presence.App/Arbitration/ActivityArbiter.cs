using Aura.Presence.Sdk;

namespace Aura.Presence.App.Arbitration;

public sealed record ActivityClaim(string SourceId, int Priority, PresenceActivity Activity, DateTimeOffset UpdatedAt);

public sealed class ActivityArbiter(Func<ActivityKind, int>? slotOf = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ActivityClaim> _claims = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _foreground = new(StringComparer.Ordinal);
    private readonly Dictionary<int, long> _otherGames = [];
    private HashSet<string> _steppingAside = [];
    private HashSet<string> _hiddenWhileWatching = [];
    private readonly Func<ActivityKind, int> _slotOf = slotOf ?? (_ => 0);

    private string[] _order = [];
    private string? _pinnedSourceId;
    private bool _oneAtATime;
    private long _foregroundCount;
    private ActivityClaim[] _shown = [];

    public event Action<IReadOnlyList<ActivityClaim>>? ShownChanged;

    public event Action<string, PresenceActivity?>? CardChanged;

    public IReadOnlyList<ActivityClaim> Shown
    {
        get
        {
            lock (_gate)
                return _shown;
        }
    }

    public string? PinnedSourceId
    {
        get
        {
            lock (_gate)
                return _pinnedSourceId;
        }
    }

    public bool OneAtATime
    {
        get
        {
            lock (_gate)
                return _oneAtATime;
        }
    }

    public bool Watching
    {
        get
        {
            lock (_gate)
                return _shown.Any(IsWatching);
        }
    }

    public int SlotOf(ActivityClaim claim) => _oneAtATime ? 0 : _slotOf(claim.Activity.Kind);

    public IReadOnlyList<ActivityClaim> Ranked()
    {
        lock (_gate)
            return Rank();
    }

    public void Submit(string sourceId, int priority, PresenceActivity activity)
    {
        UpdateAndNotify(() => _claims[sourceId] = new ActivityClaim(sourceId, priority, activity, DateTimeOffset.UtcNow));
        CardChanged?.Invoke(sourceId, activity);
    }

    public void Withdraw(string sourceId)
    {
        UpdateAndNotify(() => _claims.Remove(sourceId));
        CardChanged?.Invoke(sourceId, null);
    }

    public void Pin(string? sourceId)
    {
        UpdateAndNotify(() => _pinnedSourceId = sourceId);
    }

    public void SetOrder(IEnumerable<string> sourceIds)
    {
        UpdateAndNotify(() => _order = [.. sourceIds]);
    }

    public void SetOneAtATime(bool on)
    {
        UpdateAndNotify(() => _oneAtATime = on);
    }

    public void Foreground(string sourceId)
    {
        UpdateAndNotify(() => _foreground[sourceId] = ++_foregroundCount);
    }

    public void OtherGameInFront(int processId)
    {
        UpdateAndNotify(() => _otherGames[processId] = ++_foregroundCount);
    }

    public void OtherGameClosed(int processId)
    {
        UpdateAndNotify(() => _otherGames.Remove(processId));
    }

    public void SetSteppingAside(IEnumerable<string> sourceIds)
    {
        UpdateAndNotify(() => _steppingAside = [.. sourceIds]);
    }

    public void SetHiddenWhileWatching(IEnumerable<string> sourceIds)
    {
        UpdateAndNotify(() => _hiddenWhileWatching = [.. sourceIds]);
    }

    private void UpdateAndNotify(Action mutate)
    {
        ActivityClaim[] next;
        bool changed;

        lock (_gate)
        {
            mutate();
            next = [.. Rank().DistinctBy(SlotOf)];
            changed = !next.SequenceEqual(_shown);
            _shown = next;
        }

        if (changed)
            ShownChanged?.Invoke(next);
    }

    private List<ActivityClaim> Rank()
    {
        var otherGameAt = _otherGames.Values.DefaultIfEmpty().Max();
        var watching = _claims.Values.Any(IsWatching);
        var claims = _claims.Values.Where(claim => claim.SourceId == _pinnedSourceId ||
                                                   !(watching && _hiddenWhileWatching.Contains(claim.SourceId)) &&
                                                   (!_steppingAside.Contains(claim.SourceId) ||
                                                    _foreground.GetValueOrDefault(claim.SourceId) >= otherGameAt)).ToList();
        var gamesAt = claims.Where(IsGame).Select(claim => Position(claim.SourceId)).DefaultIfEmpty().Min();

        return [.. claims
            .OrderBy(claim => claim.SourceId == _pinnedSourceId ? 0 : 1)
            .ThenBy(claim => IsGame(claim) ? gamesAt : Position(claim.SourceId))
            .ThenByDescending(claim => _foreground.GetValueOrDefault(claim.SourceId))
            .ThenBy(claim => Position(claim.SourceId))
            .ThenByDescending(claim => claim.Priority)
            .ThenByDescending(claim => claim.UpdatedAt)];
    }

    private static bool IsWatching(ActivityClaim claim) => claim.Activity.Kind == ActivityKind.Watching;

    private bool IsGame(ActivityClaim claim) => _slotOf(claim.Activity.Kind) == 0;

    private int Position(string sourceId)
    {
        var index = Array.IndexOf(_order, sourceId);

        return index < 0 ? int.MaxValue : index;
    }
}
