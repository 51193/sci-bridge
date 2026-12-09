namespace SciBridge;

/// <summary>Hard limits for agent-driven bulk operations.</summary>
public static class BridgeLimits
{
    public const long MaxUploadBytes = 50L * 1024 * 1024 * 1024;
    public const long MaxJobBytes = 50L * 1024 * 1024 * 1024;
    public const int MaxJobFiles = 50_000;
    public const int MaxJobDepth = 64;
    public const int CopyBufferBytes = 1024 * 1024;
}
