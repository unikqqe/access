namespace Access.Core.Windscribe;

/// <summary>How the server list is ordered. The numbers are saved in settings.json, so don't renumber.</summary>
public enum ServerSortMode
{
    /// <summary>The order Windscribe's server list comes in.</summary>
    Default = 0,
    /// <summary>Lowest latency first; servers that haven't answered a ping go last.</summary>
    Ping = 1,
    NameAscending = 2,
    NameDescending = 3,
}

public static class ServerSort
{
    static readonly StringComparer Names = StringComparer.InvariantCultureIgnoreCase;

    /// <summary>
    /// Orders countries or cities. <paramref name="index"/> is the item's position in Windscribe's list:
    /// the order for <see cref="ServerSortMode.Default"/> and the last tiebreak for the others, so the result is stable.
    /// </summary>
    public static IComparer<T> Comparer<T>(ServerSortMode mode, Func<T, string> name, Func<T, int?> ping, Func<T, int> index)
    {
        int ByIndex(T a, T b) => index(a).CompareTo(index(b));
        int ByName(T a, T b) { var r = Names.Compare(name(a), name(b)); return r != 0 ? r : ByIndex(a, b); }
        int ByPing(T a, T b)
        {
            var r = (ping(a), ping(b)) switch
            {
                (null, null) => 0,
                (null, _) => 1,
                (_, null) => -1,
                var (pa, pb) => pa!.Value.CompareTo(pb!.Value),
            };
            return r != 0 ? r : ByName(a, b);
        }

        Comparison<T> c = mode switch
        {
            ServerSortMode.Ping => ByPing,
            ServerSortMode.NameAscending => ByName,
            ServerSortMode.NameDescending => (a, b) => { var r = Names.Compare(name(b), name(a)); return r != 0 ? r : ByIndex(a, b); },
            _ => ByIndex,
        };
        return System.Collections.Generic.Comparer<T>.Create(c);
    }
}
