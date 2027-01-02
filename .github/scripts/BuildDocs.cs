#:package AngleSharp@1.11.4

using System.Diagnostics;
using System.Formats.Tar;
using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Html.Parser;

var workspace = RequireEnvironment("GITHUB_WORKSPACE");
var runnerTemp = RequireEnvironment("RUNNER_TEMP");
var docfx = RequireEnvironment("DOCFX");
var isPullRequest = RequireEnvironment("GITHUB_EVENT_NAME") == "pull_request";
var mainCommit = ResolveCommit(workspace, "HEAD");
var channels = isPullRequest
    ? new Channel[] { new(".", "PR", mainCommit) }
    : ResolvePublishChannels(workspace, runnerTemp, mainCommit);

var site = Path.Combine(runnerTemp, "docs-site");
if (Path.Exists(site))
{
    throw new IOException($"Documentation output already exists: {site}");
}

var staging = Directory.CreateDirectory(Path.Combine(runnerTemp, $"meshia-docs-{Guid.NewGuid():N}"));
try
{
    foreach (var channel in channels)
    {
        Console.WriteLine($"Building {channel.Label}: {channel.Commit}");
        var source = staging.CreateSubdirectory(channel.Mount == "." ? "root" : channel.Mount);
        var archive = Path.Combine(source.FullName, "source.tar");
        Run("git", workspace, false, "archive", "-o", archive, channel.Commit, ".docfx", "Runtime");
        TarFile.ExtractToDirectory(archive, source.FullName, overwriteFiles: false);
        var docs = Path.Combine(source.FullName, ".docfx");
        var manifest = channel.Mount == "." ? "../versions.json" : "../../versions.json";
        if (!isPullRequest)
        {
            ConfigureVersionSelector(docs, manifest);
        }

        Run(docfx, runnerTemp, false, Path.Combine(docs, "docfx.json"));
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
        var versions = new JsonArray();
        foreach (var channel in channels)
        {
            versions.Add((JsonNode)new JsonObject { ["label"] = channel.Label, ["url"] = $"{channel.Mount}/" });
        }
        File.WriteAllText(Path.Combine(site, "versions.json"), versions.ToJsonString() + "\n");
    }
}
finally
{
    staging.Delete(recursive: true);
}

static Channel[] ResolvePublishChannels(string workspace, string runnerTemp, string mainCommit)
{
    var stable = ReadTagName(File.ReadAllText(Path.Combine(runnerTemp, "latest-release.json")));
    var preview = File.ReadLines(Path.Combine(runnerTemp, "releases.jsonl"))
        .Select(line =>
        {
            using var release = JsonDocument.Parse(line);
            return (Tag: GetTagName(release.RootElement), PublishedAt: release.RootElement.GetProperty("published_at").GetDateTimeOffset());
        })
        .MaxBy(release => release.PublishedAt);
    if (preview.Tag is null)
    {
        throw new InvalidDataException("No published prerelease found.");
    }

    return
    [
        new(".", $"Release {stable}", ResolveCommit(workspace, $"refs/tags/{stable}")),
        new("pre-release", $"Pre-release {preview.Tag}", ResolveCommit(workspace, $"refs/tags/{preview.Tag}")),
        new("main", "Main", mainCommit),
    ];
}

static string ReadTagName(string json)
{
    using var release = JsonDocument.Parse(json);
    return GetTagName(release.RootElement);
}

static string GetTagName(JsonElement release) => release.GetProperty("tag_name").GetString()
    ?? throw new InvalidDataException("Release is missing its tag name.");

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

static string ResolveCommit(string workspace, string reference) =>
    Run("git", workspace, true, "rev-parse", "--verify", "--end-of-options", $"{reference}^{{commit}}").Trim();

/// <summary>Inherits the console unless stdout is needed as a return value; fails on nonzero exit.</summary>
static string Run(string executable, string workingDirectory, bool captureOutput, params string[] arguments)
{
    var startInfo = new ProcessStartInfo(executable)
    {
        WorkingDirectory = workingDirectory,
        RedirectStandardOutput = captureOutput,
        UseShellExecute = false,
    };
    foreach (var argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }
    using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {executable}");
    var output = captureOutput ? process.StandardOutput.ReadToEnd() : "";
    process.WaitForExit();
    if (process.ExitCode != 0)
    {
        throw new InvalidOperationException($"{executable} exited with code {process.ExitCode}.");
    }
    return output;
}

static string RequireEnvironment(string name) => Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Missing environment variable: {name}");

readonly record struct Channel(string Mount, string Label, string Commit);
