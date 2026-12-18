namespace MomentFinder.Memories;

/// <summary>
/// The order shots are shown in when the show must never stand and wait: the next one is prepared while the
/// current one plays, and when its turn comes and it is not ready (a file still coming from the cloud), one that
/// can be shown in a moment plays in its place and the late one comes right after it. One that is late twice
/// is left out (Dropped), so a file that never comes does not hold the show.
/// </summary>
public sealed class PlayQueue<T> where T : class
{
    /// <summary>Late this many times: left out.</summary>
    public const int MaxMisses = 2;
    /// <summary>How far ahead one that can play in place of a late one is looked for.</summary>
    private const int Look = 8;

    private readonly List<T> _pending;
    private readonly List<T> _played = [];
    private readonly Dictionary<T, int> _misses = new(ReferenceEqualityComparer.Instance);

    private readonly Func<T, bool>? _patient;

    /// <param name="patient">Shots worth waiting for (made while the show plays): never left out for being late, they come later.</param>
    public PlayQueue(IEnumerable<T> shots, Func<T, bool>? patient = null)
    {
        _pending = shots.ToList();
        _patient = patient;
    }

    /// <summary>The one on screen.</summary>
    public T? Current => _played.Count > 0 ? _played[^1] : null;
    /// <summary>The one whose turn comes next: prepared ahead.</summary>
    public T? Next => _pending.Count > 0 ? _pending[0] : null;
    public bool IsDone => _pending.Count == 0;
    /// <summary>Which one is on screen, counted from one.</summary>
    public int Position => _played.Count;
    /// <summary>How many there are to show altogether (without the ones left out).</summary>
    public int Count => _played.Count + _pending.Count;
    public bool CanGoBack => _played.Count > 1;
    /// <summary>The ones left out: late twice, or could not be opened.</summary>
    public List<T> Dropped { get; } = [];

    /// <summary>The next few in their order: what is worth fetching ahead.</summary>
    public IEnumerable<T> Ahead(int count) => _pending.Take(count);

    /// <summary>
    /// The current shot is over: which one comes. ready says a shot is prepared and can be shown at once, quick that
    /// it can be prepared in a moment (a file on this computer). Not waited yet: only the next one, when it is
    /// ready; null asks to hold the current one a little. Waited: when the next one is still not ready and will not
    /// be soon, the first quick one after it plays in its place (prepared: false, it has to be prepared first);
    /// null when there is nothing to play yet.
    /// </summary>
    public T? Take(Func<T, bool> ready, Func<T, bool> quick, bool waited, out bool prepared)
    {
        prepared = false;
        while (_pending.Count > 0)
        {
            var first = _pending[0];
            if (ready(first))
            {
                prepared = true;
                return Show(0);
            }
            // Coming in a moment by itself: nothing plays in its place.
            if (!waited || quick(first)) return null;
            var other = -1;
            for (var i = 1; i < _pending.Count && i <= Look; i++)
                if (quick(_pending[i]))
                {
                    other = i;
                    break;
                }
            if (other < 0) return null;
            if (_patient?.Invoke(first) == true) return Show(other);
            var misses = _misses.GetValueOrDefault(first) + 1;
            _misses[first] = misses;
            if (misses >= MaxMisses)
            {
                // Late again: left out for good.
                Drop(first);
                other--;
            }
            return Show(other);
        }
        return null;
    }

    private T Show(int index)
    {
        var shot = _pending[index];
        _pending.RemoveAt(index);
        _played.Add(shot);
        return shot;
    }

    /// <summary>The next one now, ready or not (the user asked for it): it becomes the current one.</summary>
    public T? Skip() => _pending.Count > 0 ? Show(0) : null;

    /// <summary>The one before the current one comes again: both wait for their turn, that one first.</summary>
    public bool Back()
    {
        if (_played.Count < 2) return false;
        _pending.Insert(0, _played[^1]);
        _pending.Insert(0, _played[^2]);
        _played.RemoveRange(_played.Count - 2, 2);
        return true;
    }

    /// <summary>It cannot be shown (the file does not open): left out.</summary>
    public void Drop(T shot)
    {
        if (_pending.Remove(shot) || _played.Remove(shot)) Dropped.Add(shot);
    }
}
