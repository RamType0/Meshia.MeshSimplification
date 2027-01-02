using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

const int WarmupCount = 5;
const int SampleCount = 15;
string[] expectedCases = ["akane-all-meshes", "grid", "grid-uv-seam"];
var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
};

var jsonContext = new BenchmarkJsonContext(jsonOptions);

if (args.Length is not (4 or 5))
{
    Console.Error.WriteLine("Usage: dotnet run --file Compare.cs -- <baseline.json> <candidate.json> <baseline-sha> <candidate-sha> [comment-result.json]");
    return 1;
}

try
{
    Console.Write(RenderComparison());
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
{
    Console.Error.WriteLine($"Unable to compare benchmarks: {error.Message}");
    return 1;
}

string RenderComparison()
{
    var (baseline, baselineCases) = LoadReport(args[0]);
    var (candidate, candidateCases) = LoadReport(args[1]);
    if (baseline.Unity != candidate.Unity)
    {
        throw new InvalidDataException("Unity versions differ");
    }

    var notes = new StringBuilder();
    if (baseline.Burst != candidate.Burst)
    {
        notes.AppendLine().AppendLine("- Burst versions differ; timings reflect the dependency change as well.");
    }

    var markdown = new StringBuilder();
    markdown.AppendLine(
        $"""
        ## Mesh simplification performance

        Baseline: `{args[2]}` · Candidate: `{args[3]}`

        Unity `{baseline.Unity}` · Burst `{baseline.Burst}` → `{candidate.Burst}` (enabled) · {WarmupCount} warmups and {SampleCount} timed samples per case.

        | Workload | Input / target triangles | Output triangles (base → candidate) | Baseline median | Candidate median | Time change | Surface RMS (base → candidate) | Sampled surface max (base → candidate) |
        | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
        """);

    var commentRows = new List<CommentRow>();
    foreach (string name in expectedCases)
    {
        var before = baselineCases[name];
        var after = candidateCases[name];
        if ((before.InputTriangles, before.TargetTriangles, before.InputBlendShapes, before.InputBindPoses, before.MeshCount) !=
            (after.InputTriangles, after.TargetTriangles, after.InputBlendShapes, after.InputBindPoses, after.MeshCount))
        {
            throw new InvalidDataException($"{name}: input or target metadata differs");
        }

        double baselineMedian = Median(before.Milliseconds);
        double candidateMedian = Median(after.Milliseconds);
        double? timeChange = (candidateMedian / baselineMedian - 1) * 100;
        if ((before.ActualTriangles, before.UnchangedMeshCount) != (after.ActualTriangles, after.UnchangedMeshCount))
        {
            timeChange = null;
            notes.AppendLine().AppendLine($"- `{name}`: output triangle count or number of unchanged meshes differs, so no speed change is reported.");
        }

        string delta = timeChange is { } change ? FormattableString.Invariant($"{change:+0.0;-0.0;+0.0}%") : "—";
        commentRows.Add(new CommentRow(name, before.ActualTriangles, after.ActualTriangles, baselineMedian, candidateMedian,
            timeChange, before.SurfaceRms, after.SurfaceRms, before.SampledSurfaceMax, after.SampledSurfaceMax));
        markdown.AppendLine(CultureInfo.InvariantCulture,
            $"| `{name}` | {before.InputTriangles:N0} / {before.TargetTriangles:N0} | {before.ActualTriangles:N0} → {after.ActualTriangles:N0} | {baselineMedian:F3} ms | {candidateMedian:F3} ms | {delta} | {before.SurfaceRms:G5} → {after.SurfaceRms:G5} | {before.SampledSurfaceMax:G5} → {after.SampledSurfaceMax:G5} |");
    }

    var akane = baselineCases["akane-all-meshes"];
    markdown.AppendLine().AppendLine(CultureInfo.InvariantCulture,
        $"Akane: {akane.MeshCount} meshes · {akane.InputBlendShapes:N0} blend shapes.");
    markdown.AppendLine().AppendLine("Negative means faster. This report does not gate merges. Small differences may be runner noise.");
    markdown.AppendLine().AppendLine("Surface errors are sampled in mesh-local units; lower is better. Compare them at similar output triangle counts.");
    markdown.Append(notes);
    if (args.Length == 5)
    {
        using var output = File.Create(args[4]);
        JsonSerializer.Serialize(output, new CommentResult(baseline.Unity, commentRows.ToArray()), jsonContext.CommentResult);
    }
    return markdown.ToString();
}

(Report Report, Dictionary<string, Measurement> Cases) LoadReport(string path)
{
    using var stream = File.OpenRead(path);
    Report report;
    try
    {
        report = JsonSerializer.Deserialize(stream, jsonContext.Report) ?? throw new JsonException("Expected a report object");
    }
    catch (JsonException error)
    {
        throw new InvalidDataException($"{path}: {error.Message}", error);
    }

    if (!report.BurstEnabled || report.Warmups != WarmupCount)
    {
        throw new InvalidDataException($"{path}: expected Burst enabled and {WarmupCount} warmup iterations");
    }

    var cases = new Dictionary<string, Measurement>(StringComparer.Ordinal);
    foreach (var measurement in report.Cases)
    {
        if (measurement is null || !expectedCases.Contains(measurement.Name, StringComparer.Ordinal) ||
            !cases.TryAdd(measurement.Name, measurement))
        {
            throw new InvalidDataException($"{path}: expected one result per benchmark case");
        }
        if (measurement.Milliseconds.Length != SampleCount ||
            measurement.Milliseconds.Any(ms => !double.IsFinite(ms) || ms <= 0))
        {
            throw new InvalidDataException($"{path}: invalid samples for {measurement.Name}");
        }
        if (!double.IsFinite(measurement.SurfaceRms) || measurement.SurfaceRms < 0 ||
            !double.IsFinite(measurement.SampledSurfaceMax) || measurement.SampledSurfaceMax < 0 ||
            measurement.SurfaceRms > measurement.SampledSurfaceMax * (1 + 1e-12))
        {
            throw new InvalidDataException($"{path}: invalid surface errors for {measurement.Name}");
        }
        if (measurement.ActualTriangles <= 0 || measurement.ActualTriangles >= measurement.InputTriangles)
        {
            throw new InvalidDataException($"{path}: invalid output triangle count for {measurement.Name}");
        }
    }
    if (cases.Count != expectedCases.Length)
    {
        throw new InvalidDataException($"{path}: expected one result per benchmark case");
    }
    var akane = cases["akane-all-meshes"];
    if (akane.MeshCount != 16 || akane.InputBlendShapes <= 0 || akane.InputBindPoses <= 0)
    {
        throw new InvalidDataException($"{path}: expected 16 Akane meshes with blend shapes and bind poses");
    }
    return (report, cases);
}

static double Median(double[] samples)
{
    return samples.Order().ElementAt(samples.Length / 2);
}

sealed record Report(string Unity, string Burst, bool BurstEnabled, int Warmups, Measurement?[] Cases);

sealed record Measurement(string Name, int MeshCount, int UnchangedMeshCount, int InputBlendShapes,
    int InputBindPoses, int InputTriangles, int TargetTriangles, int ActualTriangles, double[] Milliseconds,
    double SurfaceRms, double SampledSurfaceMax);

sealed record CommentResult(string Unity, CommentRow[] Rows);

sealed record CommentRow(string Name, int BaselineTriangles, int CandidateTriangles, double BaselineMilliseconds, double CandidateMilliseconds,
    double? TimeChange, double BaselineRms, double CandidateRms, double BaselineMax, double CandidateMax);

[JsonSerializable(typeof(Report))]
[JsonSerializable(typeof(CommentResult))]
sealed partial class BenchmarkJsonContext : JsonSerializerContext;
