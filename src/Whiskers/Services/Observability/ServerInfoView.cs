using Whiskers.Models;

namespace Whiskers.Services.Observability;

/// <summary>
/// What a page shows per server after a fresh fleet probe. A server whose probe ran out of time in Whiskers' own
/// queue (<see cref="ServerSystemInfo.LostInOwnQueue"/>) was not judged: the page keeps what it last knew of it — the
/// reading it already shows, else the fleet cache with its age — instead of calling it unreachable. Every other
/// result, reachable or not, replaces what was shown.
/// </summary>
public static class ServerInfoView
{
    /// <param name="probed">The fresh probe, per server id.</param>
    /// <param name="shown">What the page shows now.</param>
    /// <param name="cached">The fleet cache's last reading of a server, or null.</param>
    /// <param name="ages">The ages the page discloses, per server id: cleared for fresh readings, set for cached ones.</param>
    public static Dictionary<string, ServerSystemInfo> Merge(IReadOnlyDictionary<string, ServerSystemInfo> probed,
        IReadOnlyDictionary<string, ServerSystemInfo> shown, Func<string, CachedServerInfo?> cached,
        IDictionary<string, TimeSpan> ages)
    {
        var result = new Dictionary<string, ServerSystemInfo>(probed.Count, StringComparer.Ordinal);
        foreach (var (id, info) in probed)
        {
            if (info.LostInOwnQueue)
            {
                if (shown.TryGetValue(id, out var current) && current.IsReachable)
                {
                    result[id] = current;   // its age, if any, stays as it was
                    continue;
                }
                if (cached(id) is { Info.IsReachable: true } snapshot)
                {
                    result[id] = snapshot.Info;
                    ages[id] = snapshot.Age;
                    continue;
                }
            }
            result[id] = info;
            ages.Remove(id);   // a fresh reading (or a real failure) has no age to disclose
        }
        return result;
    }
}
