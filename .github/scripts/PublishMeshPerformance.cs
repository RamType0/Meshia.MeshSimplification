using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

const string marker = "<!-- mesh-performance -->";
const int maxResultBytes = 16 * 1024;
var stampPattern = new Regex(@"\A<!-- mesh-performance -->\n<!-- run:([1-9][0-9]{0,17}):([1-9][0-9]{0,17}) -->\n");
var json = CommentJsonContext.Default;

try
{
    string repository = Require("GITHUB_REPOSITORY");
    string repo = $"repos/{repository}";
    long pullNumber = ReadId("PULL_NUMBER");
    string headSha = ReadSha("HEAD_SHA");
    string baseSha = ReadSha("BASE_SHA");
    string testedSha = ReadSha("TESTED_SHA");
    string headRepository = Require("HEAD_REPOSITORY");
    string baseRef = Require("BASE_REF");
    long runId = ReadId("GITHUB_RUN_ID");
    long runNumber = ReadId("GITHUB_RUN_NUMBER");
    long runAttempt = ReadId("GITHUB_RUN_ATTEMPT");
    string pullEndpoint = $"{repo}/pulls/{pullNumber}";
    string commentsEndpoint = $"{repo}/issues/{pullNumber}/comments";

    if (!Matches(await GetAsync(pullEndpoint, json.PullRequest)))
    {
        Console.WriteLine("Skipping comment: PR is no longer open at the measured head.");
        return 0;
    }

    string[] versions = (JsonSerializer.Deserialize(Require("UNITY_SUPPORTED_VERSIONS"), json.StringArray)
        ?? throw new InvalidDataException("Missing Unity versions.")).Append("2022.3.22f1").Distinct().ToArray();
    if (versions.Length > 10 || versions.Any(version => version is null || version.Length > 32 ||
        !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+[abfp][0-9]+\z")))
    {
        throw new InvalidDataException("Invalid Unity matrix for the performance comment.");
    }

    var pages = await GetAsync($"{repo}/actions/runs/{runId}/artifacts?per_page=100", json.ArtifactPages, paginated: true);
    var artifacts = pages.SelectMany(page => page.Artifacts).ToLookup(artifact => artifact.Name, StringComparer.Ordinal);
    var rows = new StringBuilder();
    var missing = new List<string>();
    var workloads = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["akane-all-meshes"] = "Akane (all meshes)",
        ["grid"] = "Grid",
        ["grid-uv-seam"] = "Grid (UV seam)",
    };
    foreach (string version in versions)
    {
        if (artifacts[$"mesh-performance-comment-{runAttempt}-{version}"].ToArray() is not
            [{ Expired: false, SizeInBytes: > 0 and <= maxResultBytes } artifact])
        {
            missing.Add(version);
            continue;
        }

        using var data = await ReadApiAsync($"{repo}/actions/artifacts/{artifact.Id}/zip", maxBytes: maxResultBytes);
        BenchmarkResult result = ReadResult(data, version, workloads);
        foreach (var row in result.Rows)
        {
            string change = row.TimeChange is { } delta ? FormattableString.Invariant($"{delta:+0.0;-0.0;+0.0}%") : "—";
            rows.AppendLine(CultureInfo.InvariantCulture,
                $"| `{version}` | {workloads[row.Name]} | {row.BaselineTriangles:N0} → {row.CandidateTriangles:N0} | {row.BaselineMilliseconds:F3} → {row.CandidateMilliseconds:F3} | {change} | {row.BaselineRms:G5} → {row.CandidateRms:G5} | {row.BaselineMax:G5} → {row.CandidateMax:G5} |");
        }
    }

    string runUrl = $"{Require("GITHUB_SERVER_URL")}/{repository}/actions/runs/{runId}/attempts/{runAttempt}";
    var body = new StringBuilder();
    body.AppendLine($"{marker}\n<!-- run:{runNumber}:{runAttempt} -->");
    body.AppendLine("### Mesh simplification performance").AppendLine();
    body.AppendLine($"PR head: `{headSha[..12]}` · Tested: `{testedSha[..12]}` · Baseline: `{baseSha[..12]}` · [Actions run and artifacts]({runUrl})");
    if (rows.Length > 0)
    {
        body.AppendLine().AppendLine("| Unity | Workload | Output triangles | Median (ms) | Time change | Surface RMS | Sampled surface max |");
        body.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: |");
        body.Append(rows).AppendLine().AppendLine("Values are baseline → candidate. Negative time changes are faster; `—` means output triangle counts or unchanged-mesh counts differ. Surface errors use mesh-local units.");
    }
    if (missing.Count > 0)
    {
        body.AppendLine().AppendLine($"No comparison in this attempt for: {string.Join(", ", missing.Select(version => $"`{version}`"))}. See the run for details.");
    }

    var comments = await GetAsync($"{commentsEndpoint}?per_page=100", json.CommentPages, paginated: true);
    var matches = comments.SelectMany(page => page).Where(comment => comment.User?.Login == "github-actions[bot]" &&
        comment.Body?.StartsWith(marker + "\n", StringComparison.Ordinal) == true).Take(2).ToArray();
    if (matches.Length > 1)
    {
        throw new InvalidDataException("Multiple bot comments already have the performance marker.");
    }
    var existing = matches.SingleOrDefault();
    if (existing?.Body is { } previous)
    {
        Match stamp = stampPattern.Match(previous);
        if (!stamp.Success)
        {
            throw new InvalidDataException("Existing performance comment is missing its run stamp.");
        }
        var previousRun = (long.Parse(stamp.Groups[1].Value), long.Parse(stamp.Groups[2].Value));
        if (previousRun.CompareTo((runNumber, runAttempt)) >= 0)
        {
            Console.WriteLine("Skipping comment: this run or a newer one has already been published.");
            return 0;
        }
    }

    // GitHub comments are PR-scoped, not SHA-scoped. Recheck immediately before the write and label its SHA in the body.
    if (!Matches(await GetAsync(pullEndpoint, json.PullRequest)))
    {
        Console.WriteLine("Skipping comment: PR changed before publication.");
        return 0;
    }

    using var response = await ReadApiAsync(existing is null ? commentsEndpoint : $"{repo}/issues/comments/{existing.Id}",
        method: existing is null ? "POST" : "PATCH",
        payload: JsonSerializer.Serialize(new CommentBody(body.ToString()), json.CommentBody));
    Console.WriteLine(existing is null ? "Posted performance comment." : "Updated performance comment.");
    return 0;

    bool Matches(PullRequest pull) => pull.State == "open" && pull.Head.Sha == headSha && pull.Base.Ref == baseRef &&
        string.Equals(pull.Head.Repo?.FullName, headRepository, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(pull.Base.Repo?.FullName, repository, StringComparison.OrdinalIgnoreCase);
}
catch (Exception error) when (error is IOException or InvalidDataException or JsonException or InvalidOperationException or FormatException)
{
    Console.Error.WriteLine($"Unable to publish performance comment: {error.Message}");
    return 1;
}

BenchmarkResult ReadResult(Stream data, string expectedUnity, IReadOnlyDictionary<string, string> workloads)
{
    using var archive = new ZipArchive(data, ZipArchiveMode.Read, leaveOpen: true);
    if (archive.Entries is not [var entry] || entry.FullName != "comment-result.json" || entry.Length is <= 0 or > maxResultBytes)
    {
        throw new InvalidDataException("Unexpected benchmark artifact contents.");
    }
    using var contents = entry.Open();
    byte[] buffer = new byte[maxResultBytes + 1];
    int length = contents.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
    if (length > maxResultBytes)
    {
        throw new InvalidDataException("Benchmark artifact is too large.");
    }
    var result = JsonSerializer.Deserialize(buffer.AsSpan(0, length), json.BenchmarkResult);
    if (result is null || result.Unity != expectedUnity || result.Rows.Length != workloads.Count || result.Rows.Any(row =>
        row is null || !workloads.ContainsKey(row.Name) || row.BaselineTriangles <= 0 || row.CandidateTriangles <= 0 ||
        !IsNonnegative(row.BaselineMilliseconds) || row.BaselineMilliseconds == 0 ||
        !IsNonnegative(row.CandidateMilliseconds) || row.CandidateMilliseconds == 0 ||
        (row.TimeChange is { } delta && (!double.IsFinite(delta) || delta < -100 ||
            (row.BaselineTriangles != row.CandidateTriangles))) ||
        !IsNonnegative(row.BaselineRms) || !IsNonnegative(row.CandidateRms) ||
        !IsNonnegative(row.BaselineMax) || !IsNonnegative(row.CandidateMax)) ||
        result.Rows.Select(row => row.Name).Distinct(StringComparer.Ordinal).Count() != workloads.Count)
    {
        throw new InvalidDataException("Invalid structured benchmark results.");
    }
    return result;
}

static bool IsNonnegative(double value) => double.IsFinite(value) && value >= 0;

static string Require(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
    ? value : throw new InvalidOperationException($"Missing {name}.");

static long ReadId(string name) => long.TryParse(Require(name), NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0
    ? id : throw new InvalidDataException($"Invalid {name}.");

static string ReadSha(string name) => Require(name) is var sha && Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z")
    ? sha : throw new InvalidDataException($"Invalid {name}.");

static async Task<T> GetAsync<T>(string endpoint, JsonTypeInfo<T> type, bool paginated = false) where T : class
{
    using var data = await ReadApiAsync(endpoint, paginated: paginated);
    return JsonSerializer.Deserialize(data, type) ?? throw new InvalidDataException("Missing GitHub API response.");
}

/// <summary>Buffers a bounded API response without executing or extracting artifact contents.</summary>
static async Task<MemoryStream> ReadApiAsync(string endpoint, bool paginated = false, int maxBytes = 16 * 1024 * 1024,
    string? method = null, string? payload = null)
{
    var start = new ProcessStartInfo("gh")
    {
        RedirectStandardOutput = true,
        RedirectStandardInput = payload is not null,
        UseShellExecute = false,
    };
    start.ArgumentList.Add("api");
    start.ArgumentList.Add(endpoint);
    if (paginated)
    {
        start.ArgumentList.Add("--paginate");
        start.ArgumentList.Add("--slurp");
    }
    if (payload is not null)
    {
        foreach (string option in new[] { "--method", method!, "--input", "-" })
        {
            start.ArgumentList.Add(option);
        }
    }

    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start gh.");
    if (payload is not null)
    {
        await process.StandardInput.WriteAsync(payload);
        process.StandardInput.Close();
    }
    var data = new MemoryStream();
    try
    {
        var buffer = new byte[8192];
        int length;
        while ((length = await process.StandardOutput.BaseStream.ReadAsync(buffer)) != 0)
        {
            if (data.Length + length > maxBytes)
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
                throw new InvalidDataException("GitHub API response exceeds the size limit.");
            }
            data.Write(buffer, 0, length);
        }
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"GitHub API request failed: {endpoint}.");
        }
        data.Position = 0;
        return data;
    }
    catch
    {
        data.Dispose();
        throw;
    }
}

sealed record PullRequest(string State, Branch Head, Branch Base);
sealed record Branch(string Sha, string Ref, Repository? Repo);
sealed record Repository([property: JsonPropertyName("full_name")] string FullName);
sealed record Account(string Login);
sealed record Comment(long Id, Account? User, string? Body);
sealed record CommentBody(string Body);
sealed record ArtifactPage(Artifact[] Artifacts);
sealed record Artifact(long Id, string Name, bool Expired, [property: JsonPropertyName("size_in_bytes")] long SizeInBytes);
sealed record BenchmarkResult(string Unity, BenchmarkRow[] Rows);
sealed record BenchmarkRow(string Name, int BaselineTriangles, int CandidateTriangles, double BaselineMilliseconds, double CandidateMilliseconds,
    double? TimeChange, double BaselineRms, double CandidateRms, double BaselineMax, double CandidateMax);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(PullRequest))]
[JsonSerializable(typeof(Comment[][]), TypeInfoPropertyName = "CommentPages")]
[JsonSerializable(typeof(ArtifactPage[]), TypeInfoPropertyName = "ArtifactPages")]
[JsonSerializable(typeof(BenchmarkResult))]
[JsonSerializable(typeof(CommentBody))]
[JsonSerializable(typeof(string[]))]
internal partial class CommentJsonContext : JsonSerializerContext;
