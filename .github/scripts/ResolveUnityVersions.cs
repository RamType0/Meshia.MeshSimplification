using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

const string VariableName = "UNITY_SUPPORTED_LTS_VERSIONS";
const string TagsUrl = "https://hub.docker.com/v2/repositories/unityci/editor/tags/";
var versionPattern = new Regex(@"\A([0-9]+)\.([0-9]+)\.([0-9]+)f([0-9]+)\z");
var tagPattern = new Regex(@"\Aubuntu-([0-9]+\.[0-9]+\.[0-9]+f[0-9]+)-linux-il2cpp-4\z");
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
    var selected = latest ? await ResolveGameCiVersionsAsync(supportedSeries) : pinned;

    Console.WriteLine($"Pinned: {string.Join(", ", pinned)}; selected: {string.Join(", ", selected)}");
    var outputPath = Environment.GetEnvironmentVariable("GITHUB_OUTPUT")
        ?? throw new InvalidOperationException("GITHUB_OUTPUT is not set.");
    await File.AppendAllLinesAsync(outputPath,
    [
        $"versions={JsonSerializer.Serialize(selected, UnityVersionJsonContext.Default.StringArray)}",
        $"changed={(selected.SequenceEqual(pinned) ? "false" : "true")}",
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

async Task<string[]> ResolveGameCiVersionsAsync(SupportedUnitySeries[] supportedSeries)
{
    var selected = new string[supportedSeries.Length];
    for (var index = 0; index < supportedSeries.Length; index++)
    {
        var target = supportedSeries[index];
        var newest = (await GetGameCiImagesAsync(target.Series))
            .MaxBy(image => image.Version);
        if (newest is null || newest.Version < target.MinimumVersion)
        {
            throw new InvalidOperationException($"No GameCI image at or above pinned version {target.PinnedVersion}.");
        }

        selected[index] = newest.EditorVersion;
    }

    return selected;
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

async Task<List<GameCiImage>> GetGameCiImagesAsync(UnitySeries series)
{
    var images = new List<GameCiImage>();
    await foreach (var tag in GetTagsAsync($"ubuntu-{series.Major}.{series.Minor}."))
    {
        var match = tagPattern.Match(tag.GetProperty("name").GetString()!);
        if (!match.Success)
        {
            continue;
        }

        var editorVersion = match.Groups[1].Value;
        var version = ParseVersion(editorVersion);
        if (version.Major == series.Major && version.Minor == series.Minor &&
            tag.GetProperty("images").EnumerateArray().Any(image =>
                image.GetProperty("os").GetString() == "linux" && image.GetProperty("architecture").GetString() == "amd64"))
        {
            images.Add(new GameCiImage(editorVersion, version));
        }
    }

    return images;
}

async IAsyncEnumerable<JsonElement> GetTagsAsync(string prefix, bool split = false)
{
    for (var page = 1; page <= 10; page++)
    {
        var url = $"{TagsUrl}?name={Uri.EscapeDataString(prefix)}&page_size=100&page={page}";
        await using var stream = await http.GetStreamAsync(url);
        using var document = await JsonDocument.ParseAsync(stream);
        var result = document.RootElement;
        if (result.GetProperty("count").GetInt32() > 1000)
        {
            if (split)
            {
                throw new InvalidOperationException($"Too many GameCI tags for {prefix}.");
            }

            // Anonymous Docker Hub requests cannot enumerate beyond offset 900.
            foreach (var digit in "0123456789")
            {
                await foreach (var tag in GetTagsAsync(prefix + digit, split: true))
                {
                    yield return tag;
                }
            }
            yield break;
        }

        foreach (var tag in result.GetProperty("results").EnumerateArray())
        {
            yield return tag;
        }

        if (result.GetProperty("next").ValueKind == JsonValueKind.Null)
        {
            yield break;
        }
    }

    throw new InvalidOperationException($"Too many GameCI tag pages for {prefix}.");
}

internal readonly record struct UnitySeries(int Major, int Minor);

internal readonly record struct SupportedUnitySeries(string PinnedVersion, Version MinimumVersion)
{
    public UnitySeries Series => new(MinimumVersion.Major, MinimumVersion.Minor);
}

internal sealed record GameCiImage(string EditorVersion, Version Version);

[JsonSerializable(typeof(string[]))]
internal partial class UnityVersionJsonContext : JsonSerializerContext;
