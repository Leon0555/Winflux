using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

// This runs in the ordinary desktop process. It has no service or installer capabilities.
internal sealed class ReleaseCheck : IDisposable
{
    const string Project = "Leon0555/Winflux";
    internal const string Repository = "https://github.com/" + Project;
    const string Feed = "https://api.github.com/repos/" + Project + "/releases?per_page=100";

    // Only the product's stable and RC tags are eligible. Date-based installer builds
    // and unrelated Git tags do not belong to this version sequence.
    internal sealed record Release(string Tag, Version Core, int? Rc)
    {
        internal string Label => Tag.TrimStart('v', 'V');
        internal string Page => Repository + "/releases/tag/" + Tag;

        internal static Release? Parse(string? tag)
        {
            if (tag is null || tag.Length > 80)
                return null;
            var match = Regex.Match(tag,
                @"\A[vV]?((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))(?:-rc\.(0|[1-9][0-9]*))?\z",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var core))
                return null;
            if (!match.Groups[2].Success)
                return new(tag, core, null);
            return int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int rc)
                ? new(tag, core, rc) : null;
        }

        internal bool NewerThan(Release other) =>
            Core > other.Core || Core == other.Core && other.Rc.HasValue && (!Rc.HasValue || Rc > other.Rc);
    }

    internal sealed record Result(string Status, Release? Target = null);
    readonly HttpClient client;
    readonly object gate = new();
    Task<Result>? query;
    volatile Release? available;
    internal string? AvailablePage => available?.Page;

    internal ReleaseCheck(HttpMessageHandler? handler = null)
    {
        client = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false
        })
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Winflux");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2026-03-10");
        _ = Check();
    }

    // Startup reads once, including when the user reopens the window. A manual check
    // starts a fresh request unless one is already in progress.
    internal Task<Result> Check(bool manual = false)
    {
        lock (gate)
        {
            if (query is null || (manual && query.IsCompleted))
                query = Task.Run(ReadAsync);
            return query;
        }
    }

    internal static Result Select(string current, JsonElement list)
    {
        if (Release.Parse(current) is not { } installed || list.ValueKind != JsonValueKind.Array)
            return new("unavailable");
        bool any = false;
        Release? best = null;
        foreach (var row in list.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !row.TryGetProperty("prerelease", out var preview) || preview.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !row.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String ||
                Release.Parse(tag.GetString()) is not { } candidate)
                continue;
            // A stable install stays on stable releases. Do not advertise an
            // unfinished release under a tag that looks like the final version.
            if ((candidate.Rc.HasValue && !installed.Rc.HasValue) || (!candidate.Rc.HasValue && preview.GetBoolean()))
                continue;
            any = true;
            if (candidate.NewerThan(best ?? installed))
                best = candidate;
        }
        return best is not null ? new("available", best) : new(any ? "current" : "empty");
    }

    async Task<Result> ReadAsync()
    {
        // A temporary outage should not remove an already verified link.
        Result Unavailable() => new("unavailable", available);
        try
        {
            using var version = typeof(ReleaseCheck).Assembly.GetManifestResourceStream("Winflux.Release");
            if (version is null)
                return Unavailable();
            using var reader = new StreamReader(version);
            var current = reader.ReadToEnd().Trim();
            if (Release.Parse(current) is null)
                return Unavailable();
            // The latest-only endpoint omits RCs. Never follow a URL supplied by the feed.
            using var response = await client.GetAsync(Feed).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                return Unavailable();
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
            var result = Select(current, document.RootElement);
            if (result.Status == "unavailable")
                return Unavailable();
            available = result.Target;
            return result;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException
                                    or JsonException or InvalidOperationException or NotSupportedException)
        {
            return Unavailable();
        }
    }

    public void Dispose() => client.Dispose();
}
