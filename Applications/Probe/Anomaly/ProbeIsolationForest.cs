using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Applications.Probe.Anomaly;

/// <summary>
/// The per-channel Isolation Forest models trained by ml/probe_anomaly/train_iforest.py (issue #49), loaded
/// from a version 2 JSON artifact and scored exactly as scikit-learn 1.7 scores them:
/// scale, cast to float32, walk every tree, sum the per-leaf path terms, then -(2^(-depth/denominator)) - offset.
/// An order is Medium below 0 (the model's own contamination cut-off) and High below the channel's threshold.
/// </summary>
public sealed class ProbeIsolationForest
{
    public const int SupportedVersion = 2;

    public string ArtifactId { get; }
    public DateTime? TrainedAt { get; }
    public IReadOnlyDictionary<string, ProbeChannelForest> Channels { get; }
    /// <summary>End of the training window (UTC).</summary>
    public DateTime? TrainedUntil { get; private init; }
    public int? TrainingDays { get; private init; }
    public double? Contamination { get; private init; }
    /// <summary>The trainer's check against proxy labels, for the accuracy report; null in artifacts without it.</summary>
    public ProbeModelMetrics? Metrics { get; private init; }

    private ProbeIsolationForest(string artifactId, DateTime? trainedAt, Dictionary<string, ProbeChannelForest> channels)
    {
        ArtifactId = artifactId;
        TrainedAt = trainedAt;
        Channels = channels;
    }

    /// <summary>(decision score, risk or null) with the order's own channel model; (0, null) when that channel has none.</summary>
    public (double Score, string? Risk) Score(AnomalyOrder order) =>
        Channels.TryGetValue(order.Segment, out var channel) ? channel.Classify(order.Features()) : (0.0, null);

    public static ProbeIsolationForest Parse(string json, string fallbackId)
    {
        var artifact = JsonSerializer.Deserialize<ArtifactJson>(json) ?? throw new InvalidDataException("Empty artifact.");
        if (artifact.Version != SupportedVersion) throw new InvalidDataException($"Artifact version {artifact.Version} is not supported.");
        if (artifact.FeatureNames is null || !artifact.FeatureNames.SequenceEqual(ProbeAnomalyEngine.ModelFeatures))
            throw new InvalidDataException("Artifact feature order does not match the detector.");
        if (artifact.Segments is null || artifact.Segments.Count == 0) throw new InvalidDataException("Artifact has no channel models.");

        var channels = new Dictionary<string, ProbeChannelForest>(StringComparer.Ordinal);
        foreach (var (segment, entry) in artifact.Segments)
        {
            if (!ProbeAnomalyEngine.Segments.Contains(segment)) throw new InvalidDataException($"Unknown channel {segment}.");
            channels[segment] = ProbeChannelForest.From(segment, entry);
        }
        var m = artifact.Metrics;
        return new ProbeIsolationForest(string.IsNullOrWhiteSpace(artifact.ArtifactId) ? fallbackId : artifact.ArtifactId!, Utc(artifact.TrainedAt), channels)
        {
            TrainedUntil = Utc(artifact.TrainedUntil),
            TrainingDays = artifact.TrainingDays,
            Contamination = artifact.Contamination,
            Metrics = m is { Precision: { } p, Recall: { } r, F1: { } f }
                ? new ProbeModelMetrics(p, r, f, ValidMatrix(m.ConfusionMatrix), m.LabelSource)
                : null,
        };
    }

    private static DateTime? Utc(string? value) =>
        DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null;

    /// <summary>scikit-learn's 2×2 matrix (rows: proxy label normal, unusual; columns: model normal, flagged), or null.</summary>
    private static int[][]? ValidMatrix(int[][]? matrix) =>
        matrix is { Length: 2 } && matrix.All(row => row is { Length: 2 } && row.All(v => v >= 0)) ? matrix : null;

    // ── Artifact JSON ──

    internal sealed class MetricsJson
    {
        [JsonPropertyName("precision")] public double? Precision { get; set; }
        [JsonPropertyName("recall")] public double? Recall { get; set; }
        [JsonPropertyName("f1_score")] public double? F1 { get; set; }
        [JsonPropertyName("confusion_matrix")] public int[][]? ConfusionMatrix { get; set; }
        [JsonPropertyName("label_source")] public string? LabelSource { get; set; }
    }

    internal sealed class ArtifactJson
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("artifact_id")] public string? ArtifactId { get; set; }
        [JsonPropertyName("feature_names")] public List<string>? FeatureNames { get; set; }
        [JsonPropertyName("trained_at")] public string? TrainedAt { get; set; }
        [JsonPropertyName("trained_until")] public string? TrainedUntil { get; set; }
        [JsonPropertyName("training_days")] public int? TrainingDays { get; set; }
        [JsonPropertyName("contamination")] public double? Contamination { get; set; }
        [JsonPropertyName("metrics")] public MetricsJson? Metrics { get; set; }
        [JsonPropertyName("segments")] public Dictionary<string, ChannelJson>? Segments { get; set; }
    }

    internal sealed class ChannelJson
    {
        [JsonPropertyName("n")] public int N { get; set; }
        [JsonPropertyName("threshold_high")] public double ThresholdHigh { get; set; }
        [JsonPropertyName("scaler")] public ScalerJson? Scaler { get; set; }
        [JsonPropertyName("forest")] public ForestJson? Forest { get; set; }
    }

    internal sealed class ScalerJson
    {
        [JsonPropertyName("mean")] public double[]? Mean { get; set; }
        [JsonPropertyName("scale")] public double[]? Scale { get; set; }
    }

    internal sealed class ForestJson
    {
        [JsonPropertyName("offset")] public double Offset { get; set; }
        [JsonPropertyName("denominator")] public double Denominator { get; set; }
        [JsonPropertyName("trees")] public List<TreeJson>? Trees { get; set; }
    }

    internal sealed class TreeJson
    {
        [JsonPropertyName("left")] public int[]? Left { get; set; }
        [JsonPropertyName("right")] public int[]? Right { get; set; }
        [JsonPropertyName("feature")] public int[]? Feature { get; set; }
        [JsonPropertyName("threshold")] public double[]? Threshold { get; set; }
        [JsonPropertyName("leaf")] public double[]? Leaf { get; set; }
    }
}

/// <summary>One channel's fitted scaler and forest.</summary>
/// <summary>
/// How the trained model agreed with proxy labels (an order far outside its channel's usual amount, units or price per
/// unit). There are no confirmed fraud labels, so these are a sanity check, not a measured fraud rate.
/// </summary>
public sealed record ProbeModelMetrics(double Precision, double Recall, double F1, int[][]? ConfusionMatrix, string? LabelSource);

public sealed class ProbeChannelForest
{
    public required string Segment { get; init; }
    public int TrainingOrders { get; init; }
    public double ThresholdHigh { get; init; }
    public required double[] Mean { get; init; }
    public required double[] Scale { get; init; }
    public double Offset { get; init; }
    public double Denominator { get; init; }
    public required IReadOnlyList<Tree> Trees { get; init; }

    public sealed record Tree(int[] Left, int[] Right, int[] Feature, double[] Threshold, double[] Leaf);

    internal static ProbeChannelForest From(string segment, ProbeIsolationForest.ChannelJson entry)
    {
        var width = ProbeAnomalyEngine.ModelFeatures.Length;
        var mean = entry.Scaler?.Mean;
        var scale = entry.Scaler?.Scale;
        if (mean?.Length != width || scale?.Length != width) throw new InvalidDataException($"{segment}: scaler does not have {width} features.");
        if (entry.Forest?.Trees is not { Count: > 0 } trees) throw new InvalidDataException($"{segment}: no trees.");
        var parsed = new List<Tree>(trees.Count);
        foreach (var t in trees)
        {
            var n = t.Left?.Length ?? 0;
            if (n == 0 || t.Right?.Length != n || t.Feature?.Length != n || t.Threshold?.Length != n || t.Leaf?.Length != n)
                throw new InvalidDataException($"{segment}: a tree is malformed.");
            for (var i = 0; i < n; i++)
            {
                if (t.Left![i] == -1) continue;
                if (t.Left[i] <= i || t.Left[i] >= n || t.Right![i] <= i || t.Right[i] >= n || t.Feature![i] < 0 || t.Feature[i] >= width)
                    throw new InvalidDataException($"{segment}: a tree is malformed.");
            }
            parsed.Add(new Tree(t.Left!, t.Right!, t.Feature!, t.Threshold!, t.Leaf!));
        }
        return new ProbeChannelForest
        {
            Segment = segment,
            TrainingOrders = entry.N,
            ThresholdHigh = entry.ThresholdHigh,
            Mean = mean,
            Scale = scale,
            Offset = entry.Forest.Offset,
            Denominator = entry.Forest.Denominator,
            Trees = parsed,
        };
    }

    /// <summary>scikit-learn's decision_function for one order's features.</summary>
    public double Decision(double[] features)
    {
        var x = new float[features.Length];
        for (var i = 0; i < features.Length; i++) x[i] = (float)((features[i] - Mean[i]) / Scale[i]);
        var depth = 0.0;
        foreach (var tree in Trees)
        {
            var node = 0;
            while (tree.Left[node] != -1)
                node = x[tree.Feature[node]] <= tree.Threshold[node] ? tree.Left[node] : tree.Right[node];
            depth += tree.Leaf[node];
        }
        var score = Denominator != 0 ? Math.Pow(2, -(depth / Denominator)) : 1.0;
        return -score - Offset;
    }

    public (double Score, string? Risk) Classify(double[] features)
    {
        var score = Decision(features);
        string? risk = score < ThresholdHigh ? "High" : score < 0 ? "Medium" : null;
        return (score, risk);
    }
}

public sealed class ProbeAnomalyOptions
{
    /// <summary>Where trained artifacts are deployed (PROBE_ANOMALY_MODEL_DIR); the newest iforest_*.json is used.</summary>
    public string ModelDirectory { get; init; } = "probe-models";
    /// <summary>Minutes between scans (PROBE_ANOMALY_SCAN_MINUTES, default 10). 0 turns the scheduler off.</summary>
    public int ScanMinutes { get; init; } = 10;
    /// <summary>Delay before the first scan after start-up, so the API answers first.</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(30);

    public static ProbeAnomalyOptions From(IConfiguration configuration, string contentRoot)
    {
        var dir = configuration["PROBE_ANOMALY_MODEL_DIR"];
        var minutes = int.TryParse(configuration["PROBE_ANOMALY_SCAN_MINUTES"], out var m) && m is >= 0 and <= 1440 ? m : 10;
        return new ProbeAnomalyOptions
        {
            ModelDirectory = string.IsNullOrWhiteSpace(dir) ? Path.Combine(contentRoot, "probe-models") : Path.GetFullPath(dir.Trim(), contentRoot),
            ScanMinutes = minutes,
        };
    }
}

/// <summary>Loads the newest deployed artifact; reloads only when the file changes. A missing or bad artifact leaves rules and statistics running.</summary>
public sealed class ProbeAnomalyModelStore
{
    private readonly ProbeAnomalyOptions _options;
    private readonly ILogger<ProbeAnomalyModelStore> _logger;
    private readonly object _gate = new();
    private (string Path, DateTime Written)? _loadedFrom;
    private ProbeIsolationForest? _model;

    public ProbeAnomalyModelStore(ProbeAnomalyOptions options, ILogger<ProbeAnomalyModelStore> logger)
    {
        _options = options;
        _logger = logger;
    }

    public string Directory => _options.ModelDirectory;

    /// <summary>Why the last load found no model, for the scan state; null when one is loaded.</summary>
    public string? Problem { get; private set; }

    public ProbeIsolationForest? Current()
    {
        lock (_gate)
        {
            string? newest = null;
            try
            {
                if (System.IO.Directory.Exists(_options.ModelDirectory))
                    newest = System.IO.Directory.GetFiles(_options.ModelDirectory, "iforest_*.json")
                        .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).FirstOrDefault();
            }
            catch (IOException ex)
            {
                _logger.LogWarning("Probe anomaly model directory could not be read ({Type}).", ex.GetType().Name);
            }

            if (newest is null)
            {
                _model = null;
                _loadedFrom = null;
                Problem = "No model artifact is deployed; rules and statistics still run.";
                return null;
            }

            var written = File.GetLastWriteTimeUtc(newest);
            if (_loadedFrom is { } from && from.Path == newest && from.Written == written) return _model;

            try
            {
                _model = ProbeIsolationForest.Parse(File.ReadAllText(newest), Path.GetFileNameWithoutExtension(newest));
                Problem = null;
                _logger.LogInformation("Probe anomaly model {Artifact} loaded with channels {Channels}.", _model.ArtifactId, string.Join(", ", _model.Channels.Keys));
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                // A corrupt artifact must not stop detection.
                _model = null;
                Problem = $"Model artifact {Path.GetFileName(newest)} could not be loaded; rules and statistics still run.";
                _logger.LogWarning("Probe anomaly model {File} could not be loaded ({Type}: {Message}).", Path.GetFileName(newest), ex.GetType().Name, ex.Message);
            }
            _loadedFrom = (newest, written);
            return _model;
        }
    }
}
