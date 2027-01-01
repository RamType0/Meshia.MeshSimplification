using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

const string VariableName = "UNITY_SUPPORTED_LTS_VERSIONS";
const string UnityReleasesUrl = "https://services.api.unity.com/unity/editor/release/v1/releases";
const string GameCiRegistry = "https://registry-1.docker.io/v2/unityci/editor";
const string GameCiTokenUrl = "https://auth.docker.io/token?service=registry.docker.io&scope=repository:unityci/editor:pull";
var versionPattern = new Regex(@"\A([0-9]+)\.([0-9]+)\.([0-9]+)f([0-9]+)\z");
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

try
{
    var latest = args is ["--latest"];
    if (args.Length != 0 && !latest)
    {
        throw new ArgumentException("Expected no arguments or --latest.");
    }

    var supportedSeries = ReadSupportedSeries();
    var pinned = supportedSeries.Select(series => series.PinnedVersion).ToArray();
    var selected = pinned;
    if (latest)
    {
        var officialReleases = await GetOfficialLtsReleasesAsync();
        selected = await ResolveGameCiVersionsAsync(officialReleases, supportedSeries);
    }

    Console.WriteLine($"Pinned: {string.Join(", ", pinned)}; selected: {string.Join(", ", selected)}");
    var outputPath = Environment.GetEnvironmentVariable("GITHUB_OUTPUT")
        ?? throw new InvalidOperationException("GITHUB_OUTPUT is not set.");
    await File.AppendAllLinesAsync(outputPath,
    [
        $"versions={JsonSerializer.Serialize(selected, UnityVersionJsonContext.Default.StringArray)}",
        $"changed={(selected.ToHashSet(StringComparer.Ordinal).SetEquals(pinned) ? "false" : "true")}",
    ]);
    return 0;
}
catch (JsonException exception)
{
    Console.Error.WriteLine($"Could not read Unity version JSON: {exception.Message}");
    return 1;
}
catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or HttpRequestException or IOException or TaskCanceledException or FormatException or OverflowException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

SupportedUnitySeries[] ReadSupportedSeries()
{
    var configured = Environment.GetEnvironmentVariable(VariableName);
    if (string.IsNullOrWhiteSpace(configured))
    {
        throw new ArgumentException($"Set the repository Actions variable {VariableName} to a JSON array of Unity versions.");
    }

    var pinned = JsonSerializer.Deserialize(configured, UnityVersionJsonContext.Default.StringArray);
    if (pinned is not { Length: > 0 } || pinned.Any(string.IsNullOrWhiteSpace))
    {
        throw new ArgumentException($"{VariableName} must be a nonempty JSON array of version strings.");
    }

    var series = pinned.Select(value => new SupportedUnitySeries(value, ParseVersion(value))).ToArray();
    if (series.Select(target => target.Series).Distinct().Count() != series.Length)
    {
        throw new ArgumentException("Pin exactly one version per Unity series.");
    }

    return series;
}

async Task<ILookup<UnitySeries, string>> GetOfficialLtsReleasesAsync()
{
    const int PageSize = 25;
    var releases = new HashSet<string>(StringComparer.Ordinal);
    var offset = 0;
    while (true)
    {
        var url = $"{UnityReleasesUrl}?stream=LTS&limit={PageSize}&offset={offset}";
        await using var stream = await http.GetStreamAsync(url);
        using var document = await JsonDocument.ParseAsync(stream);
        var response = document.RootElement;
        var results = response.GetProperty("results");
        foreach (var release in results.EnumerateArray())
        {
            var version = release.GetProperty("version").GetString()!;
            if (release.GetProperty("stream").GetString() == "LTS" && versionPattern.IsMatch(version))
            {
                releases.Add(version);
            }
        }

        offset += results.GetArrayLength();
        if (offset >= response.GetProperty("total").GetInt32())
        {
            break;
        }

        if (results.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("Unity's LTS release list ended before its reported total.");
        }
    }

    if (releases.Count == 0)
    {
        throw new InvalidOperationException("Unity's release API returned no stable LTS releases.");
    }

    var series = releases.ToLookup(release => UnitySeries.FromVersion(ParseVersion(release)));
    Console.WriteLine($"Unity official API: {releases.Count} stable LTS releases in {series.Count} series.");
    return series;
}

async Task<string[]> ResolveGameCiVersionsAsync(
    ILookup<UnitySeries, string> officialReleases, SupportedUnitySeries[] supportedSeries)
{
    var selected = new List<GameCiImage>();
    var pinnedBySeries = supportedSeries.ToDictionary(target => target.Series);
    foreach (var series in pinnedBySeries.Keys)
    {
        if (!officialReleases.Contains(series))
        {
            throw new InvalidOperationException($"Pinned Unity series {series.Major}.{series.Minor} is not in the official LTS list.");
        }
    }

    using var tokenDocument = await GetJsonAsync(GameCiTokenUrl);
    var token = tokenDocument.RootElement.GetProperty("token").GetString()!;
    foreach (var releases in officialReleases)
    {
        var series = releases.Key;
        var newest = await FindLatestGameCiImageAsync(series, releases, token);
        if (pinnedBySeries.TryGetValue(series, out var target) &&
            (newest is null || newest.Version < target.MinimumVersion))
        {
            throw new InvalidOperationException($"No official LTS release with a GameCI image at or above pinned version {target.PinnedVersion}.");
        }

        if (newest is null)
        {
            Console.WriteLine($"Skipping LTS series {series.Major}.{series.Minor}: no matching GameCI image.");
            continue;
        }

        selected.Add(newest);
        Console.WriteLine($"LTS series {series.Major}.{series.Minor}: {newest.EditorVersion} has a matching GameCI image.");
    }

    return selected.OrderBy(image => image.Version).Select(image => image.EditorVersion).ToArray();
}

Version ParseVersion(string value)
{
    var match = versionPattern.Match(value);
    if (!match.Success)
    {
        throw new ArgumentException($"Not a stable Unity version: {value}");
    }

    return Version.Parse($"{match.Groups[1]}.{match.Groups[2]}.{match.Groups[3]}.{match.Groups[4]}");
}

async Task<GameCiImage?> FindLatestGameCiImageAsync(UnitySeries series, IEnumerable<string> releases, string token)
{
    var tags = await GetGameCiTagsAsync($"ubuntu-{series.Major}.{series.Minor}.", token);
    foreach (var release in releases.Select(value => new GameCiImage(value, ParseVersion(value)))
        .OrderByDescending(image => image.Version))
    {
        var tag = $"ubuntu-{release.EditorVersion}-linux-il2cpp-4";
        if (!tags.Contains(tag))
        {
            continue;
        }

        const string IndexMediaTypes = "application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json";
        using var manifest = await GetJsonAsync($"{GameCiRegistry}/manifests/{tag}", token, IndexMediaTypes);
        if (manifest.RootElement.GetProperty("manifests").EnumerateArray().Any(image =>
            image.TryGetProperty("platform", out var platform) &&
            platform.GetProperty("os").GetString() == "linux" &&
            platform.GetProperty("architecture").GetString() == "amd64"))
        {
            return release;
        }
    }

    return null;
}

async Task<HashSet<string>> GetGameCiTagsAsync(string prefix, string token)
{
    const int PageSize = 10_000;
    var matching = new HashSet<string>(StringComparer.Ordinal);
    // Tags are listed lexically. Start at this series and stop at the next prefix.
    var cursor = prefix;
    while (true)
    {
        using var document = await GetJsonAsync($"{GameCiRegistry}/tags/list?n={PageSize}&last={Uri.EscapeDataString(cursor)}", token);
        var page = document.RootElement.GetProperty("tags");
        if (page.ValueKind == JsonValueKind.Null || page.GetArrayLength() == 0)
        {
            return matching;
        }

        foreach (var value in page.EnumerateArray())
        {
            var tag = value.GetString()!;
            if (!tag.StartsWith(prefix, StringComparison.Ordinal))
            {
                return matching;
            }

            if (tag.EndsWith("-linux-il2cpp-4", StringComparison.Ordinal))
            {
                matching.Add(tag);
            }
        }

        var nextCursor = page[page.GetArrayLength() - 1].GetString()!;
        if (string.CompareOrdinal(nextCursor, cursor) <= 0)
        {
            throw new InvalidOperationException($"GameCI tag pagination did not advance for {prefix}.");
        }
        cursor = nextCursor;
    }
}

async Task<JsonDocument> GetJsonAsync(string url, string? token = null, string? accept = null)
{
    for (var attempt = 0; ; attempt++)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        if (accept is not null)
        {
            request.Headers.Accept.ParseAdd(accept);
        }

        using var response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2)
        {
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(10 * (attempt + 1));
            if (delay <= TimeSpan.FromMinutes(1))
            {
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
                continue;
            }
        }
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync();
        return await JsonDocument.ParseAsync(stream);
    }
}

internal readonly record struct UnitySeries(int Major, int Minor)
{
    public static UnitySeries FromVersion(Version version) => new(version.Major, version.Minor);
}

internal readonly record struct SupportedUnitySeries(string PinnedVersion, Version MinimumVersion)
{
    public UnitySeries Series => UnitySeries.FromVersion(MinimumVersion);
}

internal sealed record GameCiImage(string EditorVersion, Version Version);

[JsonSerializable(typeof(string[]))]
internal partial class UnityVersionJsonContext : JsonSerializerContext;
