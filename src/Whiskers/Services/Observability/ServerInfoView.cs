using Whiskers.Models;

namespace Whiskers.Services.Observability;

/// <summary>
/// What a page shows per server after a fresh fleet probe. A server whose probe ran out of time in Whiskers' own
/// queue (<see cref="ServerSystemInfo.LostInOwnQueue"/>) was not judged by it, so the page keeps the latest verdict it
/// has: a failure it already shows stays (a lost probe must not turn an observed outage back into "reachable"); a
/// success comes from the fleet cache, which every successful probe refreshes, with its age and its ten-minute expiry
/// (a reading kept on a page must neither look fresh nor live on indefinitely). With neither, the lost probe is shown
/// as it is. Every other result, reachable or not, replaces what was shown and has no age.
/// </summary>
public static class ServerInfoView
{
    /// <param name="probed">The fresh probe, per server id.</param>
    /// <param name="shown">What the page shows now.</param>
    /// <param name="cached">The fleet cache's last reading of a server (null once it is older than its expiry).</param>
    /// <param name="ages">The ages the page discloses, per server id: removed for fresh readings, set for cached ones.</param>
    public static Dictionary<string, ServerSystemInfo> Merge(IReadOnlyDictionary<string, ServerSystemInfo> probed,
        IReadOnlyDictionary<string, ServerSystemInfo> shown, Func<string, CachedServerInfo?> cached,
        IDictionary<string, TimeSpan> ages)
    {
        var result = new Dictionary<string, ServerSystemInfo>(probed.Count, StringComparer.Ordinal);
        foreach (var (id, info) in probed)
        {
            if (info.LostInOwnQueue)
            {
                // The latest verdict is a failure: it stands. Not a lost probe shown before — that was no verdict, and a
                // success the cache has learned since must be able to replace it.
                if (shown.TryGetValue(id, out var current) && !current.IsReachable && !current.LostInOwnQueue)
                {
                    result[id] = current;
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
