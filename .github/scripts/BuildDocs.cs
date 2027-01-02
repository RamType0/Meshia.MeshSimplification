#:package AngleSharp@1.11.4
#:package CliWrap@3.12.1

using System.Formats.Tar;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using CliWrap;
using CliWrap.Buffered;

var workspace = RequireEnvironment("GITHUB_WORKSPACE");
var runnerTemp = RequireEnvironment("RUNNER_TEMP");
var docfx = RequireEnvironment("DOCFX");
var isPullRequest = RequireEnvironment("GITHUB_EVENT_NAME") == "pull_request";
var mainCommit = await ResolveCommitAsync(workspace, "HEAD");
var channels = isPullRequest
    ? new Channel[] { new(".", "PR", mainCommit) }
    : await ResolvePublishChannelsAsync(workspace, runnerTemp, mainCommit);

var site = Path.Combine(runnerTemp, "docs-site");
if (Path.Exists(site))
{
    throw new IOException($"Documentation output already exists: {site}");
}

var logs = Directory.CreateDirectory(Path.Combine(runnerTemp, "docfx-logs"));
var missingReferenceDiagnostic = new Regex(
    @"^warning: .+\.cs\(\d+,\d+\): error CS0246:",
    RegexOptions.CultureInvariant);

var staging = Directory.CreateDirectory(Path.Combine(runnerTemp, $"meshia-docs-{Guid.NewGuid():N}"));
try
{
    foreach (var channel in channels)
    {
        Console.WriteLine($"Building {channel.Label}: {channel.Commit}");
        var source = staging.CreateSubdirectory(channel.Mount == "." ? "root" : channel.Mount);
        var archive = Path.Combine(source.FullName, "source.tar");
        var paths = new List<string> { ".docfx", "Runtime" };
        // Older release tags may not contain the Editor directory.
        var editorDirectory = await Git(workspace, "ls-tree", "--name-only", channel.Commit, "Editor").ExecuteBufferedAsync();
        if (!string.IsNullOrWhiteSpace(editorDirectory.StandardOutput))
        {
            paths.Add(editorDirectory.StandardOutput.Trim());
        }

        await Git(workspace, ["archive", "-o", archive, channel.Commit, .. paths]).ExecuteAsync();
        TarFile.ExtractToDirectory(archive, source.FullName, overwriteFiles: false);
        var docs = Path.Combine(source.FullName, ".docfx");
        var manifest = channel.Mount == "." ? "../versions.json" : "../../versions.json";
        if (!isPullRequest)
        {
            ConfigureVersionSelector(docs, manifest);
        }

        var logName = channel.Mount == "." ? "root" : channel.Mount;
        var logPath = Path.Combine(logs.FullName, $"{logName}.json");
        var suppressedDiagnostics = 0;
        void WriteDocfxLine(TextWriter writer, string line)
        {
            if (missingReferenceDiagnostic.IsMatch(line))
            {
                Interlocked.Increment(ref suppressedDiagnostics);
                return;
            }

            writer.WriteLine(line);
        }

        // Unity compilation is checked separately. Keep the full DocFX log for troubleshooting.
        await Cli.Wrap(docfx)
            .WithWorkingDirectory(runnerTemp)
            .WithArguments([Path.Combine(docs, "docfx.json"), "--log", logPath])
            .WithStandardOutputPipe(PipeTarget.ToDelegate(line => WriteDocfxLine(Console.Out, line)))
            .WithStandardErrorPipe(PipeTarget.ToDelegate(line => WriteDocfxLine(Console.Error, line)))
            .ExecuteAsync();
        Console.WriteLine($"DocFX: hid {suppressedDiagnostics} CS0246 diagnostics (full log: {logPath})");
        var output = Path.Combine(docs, "_site");
        VerifySite(output);
        if (!isPullRequest && !File.ReadAllText(Path.Combine(output, "public", "main.js")).Contains(manifest, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{channel.Label}: version selector configuration is missing");
        }

        Directory.Move(output, channel.Mount == "." ? site : Path.Combine(site, channel.Mount));
    }

    if (!isPullRequest)
    {
        var versions = channels.Select(channel => new SiteVersion(channel.Label, $"{channel.Mount}/")).ToArray();
        var manifestJson = JsonSerializer.Serialize(versions, DocsJsonContext.Default.SiteVersionArray);
        File.WriteAllText(Path.Combine(site, "versions.json"), manifestJson + "\n");
    }
}
finally
{
    staging.Delete(recursive: true);
}

static async Task<Channel[]> ResolvePublishChannelsAsync(string workspace, string runnerTemp, string mainCommit)
{
    var stable = ReadRelease(File.ReadAllText(Path.Combine(runnerTemp, "latest-release.json")));
    var preview = File.ReadLines(Path.Combine(runnerTemp, "releases.jsonl"))
        .Select(ReadRelease)
        .MaxBy(release => release.PublishedAt)
        ?? throw new InvalidDataException("No published prerelease found.");

    return
    [
        new(".", $"Release {stable.Tag}", await ResolveCommitAsync(workspace, $"refs/tags/{stable.Tag}")),
        new("pre-release", $"Pre-release {preview.Tag}", await ResolveCommitAsync(workspace, $"refs/tags/{preview.Tag}")),
        new("main", "Main", mainCommit),
    ];
}

static GitHubRelease ReadRelease(string json)
{
    var release = JsonSerializer.Deserialize(json, DocsJsonContext.Default.GitHubRelease);
    return release is { Tag.Length: > 0 }
        ? release
        : throw new InvalidDataException("Release is missing its tag name.");
}

/// <summary>Adds the selector template to an extracted copy, leaving the source revision unchanged.</summary>
static void ConfigureVersionSelector(string docs, string manifest)
{
    var configPath = Path.Combine(docs, "docfx.json");
    var config = JsonNode.Parse(File.ReadAllText(configPath))!;
    config["build"]!["template"]!.AsArray().Add((JsonNode?)JsonValue.Create("channel-selector"));
    File.WriteAllText(configPath, config.ToJsonString());
    var template = Directory.CreateDirectory(Path.Combine(docs, "channel-selector", "public"));
    File.WriteAllText(Path.Combine(template.FullName, "main.js"),
        $"export default {{ versions: new URL('{manifest}', import.meta.url).href }}\n");
}

static void VerifySite(string site)
{
    foreach (var filename in new[] { "index.html", "index.json", "xrefmap.yml" })
    {
        var file = new FileInfo(Path.Combine(site, filename));
        if (!file.Exists || file.Length == 0)
        {
            throw new InvalidDataException($"Missing or empty documentation output: {file.FullName}");
        }
    }

    var parser = new HtmlParser();
    var apiDirectory = Path.Combine(site, "api") + Path.DirectorySeparatorChar;
    foreach (var language in new[] { "en", "ja" })
    {
        var guide = Path.Combine(site, "docs", language, "csharp-api", "getting-started.html");
        var guideUri = new Uri($"https://docs.invalid/docs/{language}/csharp-api/getting-started.html");
        using var page = parser.ParseDocument(File.ReadAllText(guide));
        var count = 0;
        foreach (var anchor in page.QuerySelectorAll("a[href]"))
        {
            var href = anchor.GetAttribute("href")!;
            if (!Uri.TryCreate(href, UriKind.Relative, out var relativeLink) || href.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }
            var target = new Uri(guideUri, relativeLink);
            var targetPath = Path.GetFullPath(Path.Combine(site, Uri.UnescapeDataString(target.AbsolutePath[1..])));
            if (!targetPath.StartsWith(apiDirectory, StringComparison.Ordinal))
            {
                continue;
            }

            using var apiPage = parser.ParseDocument(File.ReadAllText(targetPath));
            if (target.Fragment.Length > 1 && apiPage.GetElementById(Uri.UnescapeDataString(target.Fragment[1..])) is null)
            {
                throw new InvalidDataException($"{guide}: missing API anchor in {href}");
            }
            count++;
        }
        if (count == 0)
        {
            throw new InvalidDataException($"{guide}: no local API links");
        }
        Console.WriteLine($"{language}: verified {count} API links");
    }
}

static async Task<string> ResolveCommitAsync(string workspace, string reference)
{
    var result = await Git(workspace, "rev-parse", "--verify", "--end-of-options", $"{reference}^{{commit}}")
        .ExecuteBufferedAsync();
    return result.StandardOutput.Trim();
}

static Command Git(string workspace, params string[] arguments) => Cli.Wrap("git")
    .WithWorkingDirectory(workspace)
    .WithArguments(arguments)
    .WithStandardErrorPipe(PipeTarget.ToDelegate(Console.Error.WriteLine));

static string RequireEnvironment(string name) => Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Missing environment variable: {name}");

readonly record struct Channel(string Mount, string Label, string Commit);

sealed record GitHubRelease(
    [property: JsonPropertyName("tag_name")] string Tag,
    [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt);

sealed record SiteVersion(string Label, string Url);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(GitHubRelease))]
[JsonSerializable(typeof(SiteVersion[]))]
partial class DocsJsonContext : JsonSerializerContext;
