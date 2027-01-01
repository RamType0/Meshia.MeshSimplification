using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

try
{
    var repo = $"repos/{RequireEnvironment("GITHUB_REPOSITORY")}";
    var run = RequireId("SIGNAL_RUN");
    using var artifacts = await GetJsonAsync($"{repo}/actions/runs/{run}/artifacts?name=fork-unity-review");
    var entries = artifacts.RootElement.GetProperty("artifacts");
    if (entries.GetArrayLength() != 1 || entries[0].GetProperty("expired").GetBoolean() ||
        entries[0].GetProperty("size_in_bytes").GetInt64() > 4096)
    {
        throw new InvalidDataException("Missing or unexpected review artifact.");
    }

    var artifact = GetId(entries[0]);
    var (pr, review) = await ReadReviewSignalAsync($"{repo}/actions/artifacts/{artifact}/zip");
    var reviewerId = RequireId("REVIEWER_ID");
    var endpoint = $"{repo}/pulls/{pr}";
    using var reviews = await GetJsonAsync($"{endpoint}/reviews?per_page=100", "--paginate", "--slurp");
    var latest = reviews.RootElement.EnumerateArray()
        .SelectMany(page => page.EnumerateArray())
        .Where(candidate => candidate.GetProperty("user") is { ValueKind: JsonValueKind.Object } user &&
            GetId(user) == reviewerId && GetString(candidate, "state") is "APPROVED" or "CHANGES_REQUESTED" or "DISMISSED")
        .OrderByDescending(candidate => candidate.GetProperty("submitted_at").GetDateTimeOffset())
        .ThenByDescending(GetId)
        .FirstOrDefault();
    if (latest.ValueKind == JsonValueKind.Undefined || GetId(latest) != review ||
        GetString(latest, "state") != "APPROVED" ||
        latest.GetProperty("submitted_at").GetDateTimeOffset() > DateTimeOffset.Parse(RequireEnvironment("SIGNAL_CREATED_AT")))
    {
        throw new InvalidDataException("No matching current approval from the review signal actor.");
    }

    var reviewerLogin = GetString(latest.GetProperty("user"), "login");
    using var access = await GetJsonAsync($"{repo}/collaborators/{Uri.EscapeDataString(reviewerLogin)}/permission");
    if (GetId(access.RootElement.GetProperty("user")) != reviewerId ||
        GetString(access.RootElement, "permission") is not ("write" or "admin" or "maintain"))
    {
        throw new InvalidDataException("Reviewer must have Write or higher access to the base repository.");
    }

    using var pull = await GetJsonAsync(endpoint);
    var current = pull.RootElement;
    var head = current.GetProperty("head");
    var source = head.GetProperty("repo");
    var baseBranch = current.GetProperty("base");
    var baseRepoId = RequireId("BASE_REPO_ID");
    var sha = GetString(head, "sha");
    if (GetString(current, "state") != "open" || current.GetProperty("draft").GetBoolean() ||
        GetId(current.GetProperty("user")) == reviewerId ||
        GetString(baseBranch, "ref") != RequireEnvironment("DEFAULT_BRANCH") ||
        GetId(baseBranch.GetProperty("repo")) != baseRepoId || source.ValueKind != JsonValueKind.Object ||
        GetId(source) == baseRepoId || GetId(source) != RequireId("HEAD_REPO_ID") ||
        GetString(latest, "commit_id") != sha || !Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z"))
    {
        throw new InvalidDataException("Approval does not apply to the current open fork PR head.");
    }

    var sourceRepository = GetString(source, "full_name");
    if (!Regex.IsMatch(sourceRepository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
    {
        throw new InvalidDataException("Invalid fork repository name.");
    }

    await File.AppendAllLinesAsync(RequireEnvironment("GITHUB_OUTPUT"),
        [$"commit={sha}", $"repository={sourceRepository}"]);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static string RequireEnvironment(string name) => Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Missing {name}.");

static long RequireId(string name) => long.Parse(RequireEnvironment(name));

static long GetId(JsonElement item) => item.GetProperty("id").GetInt64();

static string GetString(JsonElement item, string property) => item.GetProperty(property).GetString()
    ?? throw new InvalidDataException($"Missing {property} in GitHub API response.");

static async Task<(long PullRequest, long Review)> ReadReviewSignalAsync(string endpoint)
{
    using var data = await GetApiResponseAsync(endpoint);
    using var archive = new ZipArchive(data, ZipArchiveMode.Read);
    if (archive.Entries is not [var entry] || entry.FullName != "review.txt" || entry.Length > 64)
    {
        throw new InvalidDataException("Unexpected review artifact contents.");
    }

    using var payload = entry.Open();
    var buffer = new byte[65];
    var count = await payload.ReadAtLeastAsync(buffer, buffer.Length, false);
    var match = Regex.Match(Encoding.ASCII.GetString(buffer, 0, count), @"\A([1-9][0-9]{0,17}) ([1-9][0-9]{0,17})\n\z");
    if (!match.Success)
    {
        throw new InvalidDataException("Invalid review identifiers.");
    }

    return (long.Parse(match.Groups[1].Value), long.Parse(match.Groups[2].Value));
}

static async Task<JsonDocument> GetJsonAsync(string endpoint, params string[] options)
{
    using var data = await GetApiResponseAsync(endpoint, options);
    return await JsonDocument.ParseAsync(data);
}

/// <summary>Returns the GitHub CLI response at position zero; the caller owns the stream.</summary>
static async Task<MemoryStream> GetApiResponseAsync(string endpoint, params string[] options)
{
    var start = new ProcessStartInfo("gh") { RedirectStandardOutput = true, UseShellExecute = false };
    foreach (var argument in (string[])["api", ..options, endpoint])
    {
        start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start gh.");
    var data = new MemoryStream();
    try
    {
        await process.StandardOutput.BaseStream.CopyToAsync(data);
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
