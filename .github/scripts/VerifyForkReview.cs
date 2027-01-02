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

    var (pullNumber, reviewId) = await ReadApiResponseAsync(
        $"{repo}/actions/artifacts/{artifact.Id}/zip", ReadReviewSignal);
    var reviewerId = RequireId("REVIEWER_ID");
    var pullEndpoint = $"{repo}/pulls/{pullNumber}";
    var pages = await GetJsonAsync($"{pullEndpoint}/reviews?per_page=100", json.ReviewPages, "--paginate", "--slurp");
    var latest = pages.SelectMany(page => page)
        .Where(review => review.User?.Id == reviewerId &&
            review.State is "APPROVED" or "CHANGES_REQUESTED" or "DISMISSED")
        .MaxBy(review => (review.SubmittedAt ?? throw new InvalidDataException("Missing review submission time."), review.Id));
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

    var pull = await GetJsonAsync(pullEndpoint, json.PullRequest);
    var baseRepoId = RequireId("BASE_REPO_ID");
    var sha = pull.Head.Sha;
    if (pull.Draft || pull.User.Id == reviewerId ||
        pull.Base.Ref != RequireEnvironment("DEFAULT_BRANCH") || pull.Base.Repo.Id != baseRepoId ||
        pull.Head.Repo is not { } source || source.Id == baseRepoId ||
        sha != RequireEnvironment("SIGNAL_HEAD_SHA") || latest.CommitId != sha || !Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z"))
    {
        throw new InvalidDataException("Approval does not apply to the current fork PR head.");
    }

    var sourceRepository = source.FullName;
    if (!Regex.IsMatch(sourceRepository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
    {
        throw new InvalidDataException("Invalid fork repository name.");
    }

    if (pull is { State: "closed", Merged: true })
    {
        await File.AppendAllLinesAsync(RequireEnvironment("GITHUB_OUTPUT"), ["outcome=already-merged"]);
        Console.WriteLine($"Skipping Unity tests: PR #{pullNumber} is already merged.");
        return 0;
    }

    if (pull.State != "open" || pull.Merged)
    {
        throw new InvalidDataException("Approved fork PR is not open.");
    }

    if (pull.Base.Sha is not { } baseCommit || !Regex.IsMatch(baseCommit, @"\A[0-9a-f]{40}\z"))
    {
        throw new InvalidDataException("Missing or invalid base commit for the approved fork PR.");
    }

    await File.AppendAllLinesAsync(RequireEnvironment("GITHUB_OUTPUT"),
        ["outcome=run", $"commit={sha}", $"repository={sourceRepository}", $"base-commit={baseCommit}", $"pull-number={pullNumber}"]);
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

/// <summary>Reads only the bounded identifier entry without extracting the untrusted archive.</summary>
static (long PullRequest, long Review) ReadReviewSignal(Stream data)
{
    using var archive = new ZipArchive(data, ZipArchiveMode.Read, leaveOpen: true);
    if (archive.Entries is not [var entry] || entry.FullName != "review.txt" || entry.Length > 64)
    {
        throw new InvalidDataException("Unexpected review artifact contents.");
    }

    using var payload = entry.Open();
    Span<byte> buffer = stackalloc byte[65];
    var count = payload.ReadAtLeast(buffer, buffer.Length, false);
    var match = Regex.Match(Encoding.ASCII.GetString(buffer[..count]), @"\A([1-9][0-9]{0,17}) ([1-9][0-9]{0,17})\n\z");
    if (!match.Success)
    {
        throw new InvalidDataException("Invalid review identifiers.");
    }

    return (long.Parse(match.Groups[1].Value), long.Parse(match.Groups[2].Value));
}

static Task<T> GetJsonAsync<T>(string endpoint, JsonTypeInfo<T> type, params string[] options) where T : class =>
    ReadApiResponseAsync(endpoint, data => JsonSerializer.Deserialize(data, type)
        ?? throw new InvalidDataException("Missing GitHub API response body."), options);

/// <summary>Parses the buffered CLI response only after gh has exited successfully.</summary>
static async Task<T> ReadApiResponseAsync<T>(string endpoint, Func<Stream, T> parse, params string[] options)
{
    var start = new ProcessStartInfo("gh") { RedirectStandardOutput = true, UseShellExecute = false };
    start.ArgumentList.Add("api");
    foreach (var option in options)
    {
        start.ArgumentList.Add(option);
    }
    start.ArgumentList.Add(endpoint);

    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start gh.");
    using var data = new MemoryStream();
    await process.StandardOutput.BaseStream.CopyToAsync(data);
    await process.WaitForExitAsync();
    if (process.ExitCode != 0)
    {
        throw new InvalidOperationException($"GitHub API request failed: {endpoint}.");
    }

    data.Position = 0;
    return parse(data);
}

internal sealed record ArtifactList(Artifact[] Artifacts);
internal sealed record Artifact(long Id, bool Expired, long SizeInBytes);
internal sealed record Account(long Id);
internal sealed record Reviewer(long Id, string Login);
internal sealed record Review(long Id, Reviewer? User, string State, DateTimeOffset? SubmittedAt = null, string? CommitId = null);
internal sealed record ReviewerAccess(Account User, string Permission);
internal sealed record PullRequest(string State, bool Merged, bool Draft, Account User, BaseBranch Base, HeadBranch Head);
internal sealed record BaseBranch(string Ref, RepositoryId Repo, string? Sha = null);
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
