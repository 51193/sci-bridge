using System.Text.Json.Serialization;

namespace SciBridge;

/// <summary>State visible to an agent polling a long-running operation.</summary>
public sealed class JobDto
{
    [JsonPropertyName("jobId")] public string JobId { get; set; } = "";
    [JsonPropertyName("operation")] public string Operation { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "queued";
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("destination")] public string Destination { get; set; } = "";
    [JsonPropertyName("staging")] public string Staging { get; set; } = "";
    [JsonPropertyName("bytes")] public long Bytes { get; set; }
    [JsonPropertyName("totalBytes")] public long? TotalBytes { get; set; }
    [JsonPropertyName("files")] public int Files { get; set; }
    [JsonPropertyName("totalFiles")] public int? TotalFiles { get; set; }
    [JsonPropertyName("current")] public string Current { get; set; } = "";
    [JsonPropertyName("errorCategory")] public string? ErrorCategory { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("hint")] public string? Hint { get; set; }
    [JsonPropertyName("canRetry")] public bool CanRetry { get; set; }
    [JsonPropertyName("startedUtc")] public string StartedUtc { get; set; } = "";
    [JsonPropertyName("updatedUtc")] public string UpdatedUtc { get; set; } = "";
    [JsonPropertyName("root")] public string Root { get; set; } = "";
}

internal sealed class JobProgress
{
    public required long Bytes { get; init; }
    public long? TotalBytes { get; init; }
    public required int Files { get; init; }
    public int? TotalFiles { get; init; }
    public string Current { get; init; } = "";
}

internal sealed class JobOutcome
{
    public long Bytes { get; init; }
    public int Files { get; init; }
    public long? TotalBytes { get; init; }
    public int? TotalFiles { get; init; }
}

public sealed class JobLimitException : BridgeException
{
    public JobLimitException(string message) : base(message) { }
}

public sealed class JobUnsupportedException : BridgeException
{
    public JobUnsupportedException(string message) : base(message) { }
}
