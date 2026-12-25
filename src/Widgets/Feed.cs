using System.Net.Http;

namespace DeskShelf;

/// <summary>
/// The only place DeskShelf talks to the network: https only, small answers, and only for widgets the
/// person has set up. Addresses can be private (a calendar link), so they are never logged.
/// </summary>
internal static class Feed
{
    private sealed class Entry
    {
        public DateTime At;
        public Task<string>? Task;
        public string? Good;
        public DateTime GoodAt;
        public bool Failed;
    }

    private static readonly Dictionary<string, Entry> Kept = new();
    private static readonly Lazy<HttpClient> Http = new(() =>
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 6_000_000 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DeskShelf/" + Installer.Version);
        return client;
    });

    /// <summary>How an address is fetched. Tests answer from memory instead.</summary>
    public static Func<Uri, Task<string>> Fetch = address => Http.Value.GetStringAsync(address);

    /// <summary>The time answers are dated by. Tests move it.</summary>
    public static Func<DateTime> Now = () => DateTime.UtcNow;

    public static Uri? Https(string address)
    {
        address = address.Trim();
        if (address.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) address = "https://" + address["webcal://".Length..];
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
    }

    /// <summary>The latest answer, asking again once it is older than <paramref name="fresh"/>. When asking
    /// fails, the last good answer stands, but no longer than <paramref name="keep"/>; null means there is none.</summary>
    public static async Task<(string? Text, bool Failed)> Read(Uri address, TimeSpan fresh, TimeSpan? keep = null)
    {
        var key = address.AbsoluteUri;
        if (!Kept.TryGetValue(key, out var entry))
        {
            // A few searches and links are worth keeping; a long list of them is not.
            if (Kept.Count >= 24) Kept.Remove(Kept.MinBy(p => p.Value.At).Key);
            Kept[key] = entry = new Entry();
        }
        var wait = entry.Failed ? TimeSpan.FromMinutes(1) : fresh; // try again soon after a failure
        try
        {
            if (entry.Task is null || (entry.Task.IsCompleted && (Now() - entry.At).Duration() >= wait)) // either way: clocks get set back
            {
                entry.At = Now();
                entry.Task = Fetch(address);
            }
            entry.Good = await entry.Task;
            (entry.GoodAt, entry.Failed) = (entry.At, false);
        }
        catch (Exception e)
        {
            if (!entry.Failed) Log.Write($"feed: {e.GetType().Name} {(e as HttpRequestException)?.StatusCode}");
            entry.Failed = true;
        }
        var tooOld = entry.Failed && keep is { } longest && (Now() - entry.GoodAt).Duration() > longest;
        return (tooOld ? null : entry.Good, entry.Failed);
    }

    public static void Forget() => Kept.Clear();
}
