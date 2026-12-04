using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace WinNutNg.Core.Updates;

public sealed record UpdateInfo(string Version, string Name, Uri Page, bool IsPrerelease, DateTimeOffset? Published)
{
    /// <summary>The release's files, with the SHA-256 that GitHub computed when each was uploaded.</summary>
    public IReadOnlyList<UpdateAsset> Assets { get; init; } = [];
}

/// <summary>A file of a release. <see cref="Sha256"/> is lower-case hex, or null if GitHub didn't publish one.</summary>
public sealed record UpdateAsset(string Name, Uri Url, long Size, string? Sha256);

/// <summary>Looks for a newer release on GitHub. Sends no user data, only an anonymous API request.</summary>
public sealed class UpdateChecker(HttpClient http, string repository)
{
    /// <summary>
    /// Returns the newest release above <paramref name="currentVersion"/>, or null. Prereleases are offered when
    /// <paramref name="includePrereleases"/> is set or when the running version is itself a prerelease, so someone
    /// on an alpha still hears about the next alpha.
    /// </summary>
    public async Task<UpdateInfo?> CheckAsync(string currentVersion, bool includePrereleases, CancellationToken cancellationToken = default)
    {
        includePrereleases |= IsPrerelease(currentVersion);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://api.github.com/repos/{repository}/releases?per_page=30"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("WinNUT-ng", "3"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var releases = await response.Content.ReadFromJsonAsync<List<GitHubRelease>>(cancellationToken).ConfigureAwait(false) ?? [];

        return releases
            .Where(r => !r.Draft && (includePrereleases || !r.Prerelease) && !string.IsNullOrEmpty(r.TagName))
            .Where(r => CompareVersions(r.TagName!, currentVersion) > 0)
            .OrderByDescending(r => r.TagName!, Comparer<string>.Create(CompareVersions))
            .Select(r => new UpdateInfo(r.TagName!.TrimStart('v', 'V'), r.Name ?? r.TagName!, r.HtmlUrl!, r.Prerelease, r.PublishedAt)
            {
                Assets = [.. (r.Assets ?? []).Where(a => a.Name is not null && a.Url is not null)
                    .Select(a => new UpdateAsset(a.Name!, a.Url!, a.Size, Sha256Of(a.Digest)))],
            })
            .FirstOrDefault();
    }

    /// <summary>True for SemVer prereleases such as "3.0.0-alpha.1" (build metadata after '+' is ignored).</summary>
    public static bool IsPrerelease(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return (plus >= 0 ? version[..plus] : version).Contains('-', StringComparison.Ordinal);
    }

    /// <summary>Compares SemVer-style versions ("v3.1.0", "3.1.0-beta.2"); a release sorts above its prereleases.</summary>
    public static int CompareVersions(string a, string b)
    {
        var (coreA, preA) = Split(a);
        var (coreB, preB) = Split(b);

        for (var i = 0; i < Math.Max(coreA.Length, coreB.Length); i++)
        {
            var c = (i < coreA.Length ? coreA[i] : 0).CompareTo(i < coreB.Length ? coreB[i] : 0);
            if (c != 0)
            {
                return c;
            }
        }

        if (preA.Length == 0 || preB.Length == 0)
        {
            // No prerelease tag wins: 3.0.0 > 3.0.0-beta.
            return Math.Sign(preB.Length.CompareTo(preA.Length));
        }

        for (var i = 0; i < Math.Min(preA.Length, preB.Length); i++)
        {
            var numA = int.TryParse(preA[i], NumberStyles.None, CultureInfo.InvariantCulture, out var na);
            var numB = int.TryParse(preB[i], NumberStyles.None, CultureInfo.InvariantCulture, out var nb);
            var c = (numA, numB) switch
            {
                (true, true) => na.CompareTo(nb),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(preA[i], preB[i]),
            };
            if (c != 0)
            {
                return Math.Sign(c);
            }
        }

        return preA.Length.CompareTo(preB.Length);

        static (int[] Core, string[] Pre) Split(string version)
        {
            var v = version.Trim().TrimStart('v', 'V');
            var plus = v.IndexOf('+', StringComparison.Ordinal);
            if (plus >= 0)
            {
                v = v[..plus];
            }

            var dash = v.IndexOf('-', StringComparison.Ordinal);
            var core = dash >= 0 ? v[..dash] : v;
            var pre = dash >= 0 ? v[(dash + 1)..].Split('.') : [];
            var numbers = core.Split('.')
                .Select(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
                .ToArray();
            return (numbers, pre);
        }
    }

    /// <summary>GitHub writes an asset's digest as "sha256:&lt;hex&gt;".</summary>
    private static string? Sha256Of(string? digest) =>
        digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && digest.Length == 7 + 64
            ? digest[7..].ToLowerInvariant()
            : null;

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("html_url")]
        public Uri? HtmlUrl { get; set; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("draft")]
        public bool Draft { get; set; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; set; }

        [JsonPropertyName("assets")]
        public List<GitHubAsset>? Assets { get; set; }
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("browser_download_url")]
        public Uri? Url { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("digest")]
        public string? Digest { get; set; }
    }
}
