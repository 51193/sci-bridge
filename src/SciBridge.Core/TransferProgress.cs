namespace SciBridge;

public sealed record TransferProgress(
    long Bytes, long? TotalBytes, int Files, int? TotalFiles, string Current);

public sealed record TransferStats(long Bytes, long TotalBytes, int Files, int TotalFiles);
