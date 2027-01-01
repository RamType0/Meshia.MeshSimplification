using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

try
{
    var repo = $"repos/{RequireEnvironment("GITHUB_REPOSITORY")}";
    var run = RequireId("SIGNAL_RUN");
    var json = ReviewJsonContext.Default;
    var artifacts = await GetJsonAsync($"{repo}/actions/runs/{run}/artifacts?name=fork-unity-review", json.ArtifactList);
    if (artifacts.Artifacts is not [var artifact] || artifact.Expired || artifact.SizeInBytes > 4096)
    {
        throw new InvalidDataException("Missing or unexpected review artifact.");
    }

    var (pr, reviewId) = await ReadReviewSignalAsync($"{repo}/actions/artifacts/{artifact.Id}/zip");
    var reviewerId = RequireId("REVIEWER_ID");
    var endpoint = $"{repo}/pulls/{pr}";
    var pages = await GetJsonAsync($"{endpoint}/reviews?per_page=100", json.ReviewPages, "--paginate", "--slurp");
    var latest = pages.SelectMany(page => page)
        .Where(review => review.User?.Id == reviewerId &&
            review.State is "APPROVED" or "CHANGES_REQUESTED" or "DISMISSED")
        .OrderByDescending(review => review.SubmittedAt ?? throw new InvalidDataException("Missing review submission time."))
        .ThenByDescending(review => review.Id)
        .FirstOrDefault();
    if (latest is not { State: "APPROVED", User: { } reviewer, SubmittedAt: { } submittedAt } ||
        latest.Id != reviewId || submittedAt > DateTimeOffset.Parse(RequireEnvironment("SIGNAL_CREATED_AT")))
    {
        throw new InvalidDataException("No matching current approval from the review signal actor.");
    }

    var access = await GetJsonAsync($"{repo}/collaborators/{Uri.EscapeDataString(reviewer.Login)}/permission", json.ReviewerAccess);
    if (access.User.Id != reviewerId || access.Permission is not ("write" or "admin" or "maintain"))
    {
        throw new InvalidDataException("Reviewer must have Write or higher access to the base repository.");
    }

    var pull = await GetJsonAsync(endpoint, json.PullRequest);
    var baseRepoId = RequireId("BASE_REPO_ID");
    var sha = pull.Head.Sha;
    if (pull.State != "open" || pull.Draft || pull.User.Id == reviewerId ||
        pull.Base.Ref != RequireEnvironment("DEFAULT_BRANCH") || pull.Base.Repo.Id != baseRepoId ||
        pull.Head.Repo is not { } source || source.Id == baseRepoId || source.Id != RequireId("HEAD_REPO_ID") ||
        latest.CommitId != sha || !Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z"))
    {
        throw new InvalidDataException("Approval does not apply to the current open fork PR head.");
    }

    var sourceRepository = source.FullName;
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

static async Task<T> GetJsonAsync<T>(string endpoint, JsonTypeInfo<T> type, params string[] options) where T : class
{
    using var data = await GetApiResponseAsync(endpoint, options);
    return await JsonSerializer.DeserializeAsync(data, type)
        ?? throw new InvalidDataException("Missing GitHub API response body.");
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

internal sealed record ArtifactList(Artifact[] Artifacts);
internal sealed record Artifact(long Id, bool Expired, long SizeInBytes);
internal sealed record Account(long Id);
internal sealed record Reviewer(long Id, string Login);
internal sealed record Review(long Id, Reviewer? User, string State, DateTimeOffset? SubmittedAt = null, string? CommitId = null);
internal sealed record ReviewerAccess(Account User, string Permission);
internal sealed record PullRequest(string State, bool Draft, Account User, BaseBranch Base, HeadBranch Head);
internal sealed record BaseBranch(string Ref, RepositoryId Repo);
internal sealed record HeadBranch(string Sha, ForkRepository? Repo);
internal sealed record RepositoryId(long Id);
internal sealed record ForkRepository(long Id, string FullName);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ArtifactList))]
[JsonSerializable(typeof(Review[][]), TypeInfoPropertyName = "ReviewPages")]
[JsonSerializable(typeof(ReviewerAccess))]
[JsonSerializable(typeof(PullRequest))]
internal partial class ReviewJsonContext : JsonSerializerContext;
