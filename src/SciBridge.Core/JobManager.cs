using System.Net.Sockets;
using System.Text.Json;
using Renci.SshNet.Common;

namespace SciBridge;

/// <summary>
/// Runs one long file operation at a time. Failed jobs keep their staging
/// directory and a small manifest so an agent can inspect and clean it later.
/// </summary>
internal sealed class JobManager : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly RemoteFs _fs;
    private readonly AuditLog _audit;
    private readonly object _lock = new();
    private readonly Dictionary<string, JobEntry> _entries = new(StringComparer.Ordinal);
    private JobEntry? _active;
    private bool _disposed;

    public JobManager(RemoteFs fs, AuditLog audit)
    {
        _fs = fs;
        _audit = audit;
        LoadPersisted();
    }

    public BridgeResult Start(
        string operation, string source, string destination, string staging,
        Func<CancellationToken, IProgress<JobProgress>, JobOutcome> work)
    {
        JobEntry entry;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active is not null)
                return new BridgeResult.Failure(
                    $"已有长任务 {_active.Dto.JobId} 正在运行。请先等待或取消它，再启动新任务。");

            var id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            var now = DateTime.UtcNow.ToString("o");
            var dto = new JobDto
            {
                JobId = id,
                Operation = operation,
                State = "queued",
                Source = source,
                Destination = destination,
                Staging = staging,
                StartedUtc = now,
                UpdatedUtc = now,
                Root = _fs.Root,
                CanRetry = true,
            };
            entry = new JobEntry(dto, work);
            _entries[id] = entry;
            _active = entry;
            Save(entry.Dto);
            _audit.Write(operation + "-job", source, $"job={id} dest={destination} staging={staging} state=queued");
        }

        entry.Task = Task.Run(() => RunAsync(entry), CancellationToken.None);
        return new BridgeResult.Accepted(Clone(entry.Dto));
    }

    public JobDto? Get(string id)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(id, out var entry)) return Clone(entry.Dto);
            return null;
        }
    }

    public List<JobDto> List()
    {
        lock (_lock)
        {
            var list = _entries.Values
                .Select(e => Clone(e.Dto))
                .OrderByDescending(d => d.StartedUtc, StringComparer.Ordinal)
                .Take(100)
                .ToList();
            return list;
        }
    }

    public BridgeResult Cancel(string id)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var entry))
                return new BridgeResult.Failure($"找不到任务 '{id}'。");
            if (entry.Dto.State is "completed" or "failed" or "cancelled" or "interrupted" or "cleaned")
                return new BridgeResult.Failure($"任务 '{id}' 当前状态为 {entry.Dto.State}，不能取消。");
            entry.Dto.State = "cancelling";
            entry.Dto.UpdatedUtc = DateTime.UtcNow.ToString("o");
            Save(entry.Dto);
            entry.Cts.Cancel();
            _audit.Write("cancel-job", id, "requested");
            return new BridgeResult.Accepted(Clone(entry.Dto));
        }
    }

    public BridgeResult Cleanup(string id)
    {
        JobEntry? entry;
        JobDto dto;
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out entry))
                return new BridgeResult.Failure($"找不到任务 '{id}'。");
            dto = entry.Dto;
            if (entry.Dto.State == "running" || entry.Dto.State == "queued" || entry.Dto.State == "cancelling")
                return new BridgeResult.Failure($"任务 '{id}' 仍在运行，请先取消并等待结束。");
            if (entry.Dto.State == "cleaned")
                return new BridgeResult.Payload(Clone(entry.Dto));
            if (entry.Dto.State == "completed")
                return new BridgeResult.Failure($"任务 '{id}' 已成功完成，没有 staging 可清理。");
            if (!string.Equals(entry.Dto.Root, _fs.Root, StringComparison.Ordinal))
                return new BridgeResult.Failure(
                    "该任务来自另一个访问根目录，当前连接不能清理它的 staging。请使用原根目录重新连接。");
            if (string.IsNullOrWhiteSpace(entry.Dto.Staging))
            {
                entry.Dto.State = "cleaned";
                entry.Dto.UpdatedUtc = DateTime.UtcNow.ToString("o");
                Save(entry.Dto);
                _audit.Write("cleanup-job", id, "no staging");
                return new BridgeResult.Payload(Clone(entry.Dto));
            }
        }

        try
        {
            _fs.CleanupStaging(dto.Staging);
            lock (_lock)
            {
                dto.State = "cleaned";
                dto.UpdatedUtc = DateTime.UtcNow.ToString("o");
                dto.Current = "";
                Save(dto);
            }
            _audit.Write("cleanup-job", id, "ok staging=" + dto.Staging);
            return new BridgeResult.Payload(Clone(dto));
        }
        catch (Exception ex)
        {
            _audit.Write("cleanup-job", id, "error=" + ex.Message);
            return new BridgeResult.Failure("清理 staging 失败：" + ex.Message);
        }
    }

    private async Task RunAsync(JobEntry entry)
    {
        var dto = entry.Dto;
        try
        {
            lock (_lock) { dto.State = "running"; dto.UpdatedUtc = DateTime.UtcNow.ToString("o"); Save(dto); }

            var progress = new Progress<JobProgress>(p =>
            {
                lock (_lock)
                {
                    if (dto.State is "completed" or "failed" or "cancelled" or "interrupted" or "cleaned") return;
                    dto.Bytes = p.Bytes;
                    dto.TotalBytes = p.TotalBytes;
                    dto.Files = p.Files;
                    dto.TotalFiles = p.TotalFiles;
                    dto.Current = p.Current;
                    dto.UpdatedUtc = DateTime.UtcNow.ToString("o");
                }
            });

            var outcome = entry.Work(entry.Cts.Token, progress);
            lock (_lock)
            {
                dto.State = "completed";
                dto.Bytes = outcome.Bytes;
                dto.TotalBytes = outcome.TotalBytes ?? outcome.Bytes;
                dto.Files = outcome.Files;
                dto.TotalFiles = outcome.TotalFiles ?? outcome.Files;
                dto.Current = "";
                dto.CanRetry = false;
                dto.UpdatedUtc = DateTime.UtcNow.ToString("o");
                Save(dto);
                if (ReferenceEquals(_active, entry)) _active = null;
            }
            _audit.Write(dto.Operation + "-job", dto.Source,
                $"job={dto.JobId} state=completed bytes={dto.Bytes} files={dto.Files}");
        }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                dto.State = "cancelled";
                dto.CanRetry = true;
                dto.ErrorCategory = "cancelled";
                dto.Error = "任务已取消。";
                dto.Hint = StagingHint(dto, "已取消。检查 staging 后清理，再决定是否重试。");
                dto.UpdatedUtc = DateTime.UtcNow.ToString("o");
                Save(dto);
                if (ReferenceEquals(_active, entry)) _active = null;
            }
            _audit.Write(dto.Operation + "-job", dto.Source, $"job={dto.JobId} state=cancelled");
        }
        catch (Exception ex)
        {
            var (category, retry, hint) = Classify(ex);
            lock (_lock)
            {
                dto.State = "failed";
                dto.CanRetry = retry;
                dto.ErrorCategory = category;
                dto.Error = ex.Message;
                dto.Hint = StagingHint(dto, hint);
                dto.UpdatedUtc = DateTime.UtcNow.ToString("o");
                Save(dto);
                if (ReferenceEquals(_active, entry)) _active = null;
            }
            _audit.Write(dto.Operation + "-job", dto.Source,
                $"job={dto.JobId} state=failed category={category} error={ex.Message}");
            Log.Write($"job {dto.JobId} {dto.Operation} failed: {ex}");
        }
        finally
        {
            entry.Cts.Dispose();
        }
    }

    private static (string Category, bool CanRetry, string Hint) Classify(Exception ex) => ex switch
    {
        JobLimitException => ("user_actionable", false,
            "超过首版硬上限。不要反复重试，直接告诉用户需要拆分数据；只有开发者才能调整上限。"),
        JobUnsupportedException => ("unsupported", false,
            "该格式/变体第一版不支持。不要反复重试，直接告诉用户。"),
        OperationCanceledException => ("cancelled", true,
            "已取消。检查 staging 后清理，再决定是否重试。"),
        BridgeException => ("agent_fixable", true,
            "检查错误信息和 staging；能修正输入就修正，不能理解原因就清理 staging 后重试。" +
            "如果连续 2-3 次仍失败，停止重试，把错误、jobId 和 staging 情况告诉用户，必要时找开发者。"),
        SshConnectionException or SshOperationTimeoutException or IOException or SocketException =>
            ("retryable", true,
             "连接或网络错误。检查 staging 后清理，等连接恢复再重试；多次仍失败请告知用户。"),
        _ => ("internal", true,
              "未知错误。检查 staging 后清理并重试一两次；仍失败请告知用户并附上错误和 jobId，必要时找开发者。"),
    };

    private static string StagingHint(JobDto dto, string baseHint)
    {
        if (string.IsNullOrWhiteSpace(dto.Staging))
            return baseHint + " 本次失败发生在 staging 创建前，没有需要清理的 staging。";

        return baseHint +
               $" staging 保留在 '{dto.Staging}'；检查后调用 POST /job/{dto.JobId}/cleanup 清理。" +
               "清理接口只删除该 job 自己的 staging，不是通用删除。";
    }

    private void Save(JobDto dto)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.JobsDir);
            var path = System.IO.Path.Combine(AppPaths.JobsDir, dto.JobId + ".json");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(dto, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Write("job save failed: " + ex.Message);
        }
    }

    private void LoadPersisted()
    {
        try
        {
            if (!Directory.Exists(AppPaths.JobsDir)) return;
            foreach (var file in Directory.EnumerateFiles(AppPaths.JobsDir, "*.json").Take(500))
            {
                try
                {
                    var dto = JsonSerializer.Deserialize<JobDto>(File.ReadAllText(file), JsonOptions);
                    if (dto is null || string.IsNullOrWhiteSpace(dto.JobId)) continue;
                    if (dto.State is "running" or "queued" or "cancelling")
                    {
                        dto.State = "interrupted";
                        dto.ErrorCategory = "interrupted";
                        dto.Error = "程序在任务完成前退出。";
                        dto.Hint = StagingHint(dto, "任务被中断。检查 staging 后清理，再重新执行。");
                        dto.CanRetry = true;
                        dto.UpdatedUtc = DateTime.UtcNow.ToString("o");
                        Save(dto);
                    }
                    _entries[dto.JobId] = new JobEntry(dto, null);
                }
                catch (Exception ex)
                {
                    Log.Write("job load failed: " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("job load failed: " + ex.Message);
        }
    }

    private static JobDto Clone(JobDto d) => new()
    {
        JobId = d.JobId, Operation = d.Operation, State = d.State, Source = d.Source,
        Destination = d.Destination, Staging = d.Staging, Bytes = d.Bytes,
        TotalBytes = d.TotalBytes, Files = d.Files, TotalFiles = d.TotalFiles,
        Current = d.Current, ErrorCategory = d.ErrorCategory, Error = d.Error,
        Hint = d.Hint, CanRetry = d.CanRetry, StartedUtc = d.StartedUtc,
        UpdatedUtc = d.UpdatedUtc, Root = d.Root,
    };

    public void Dispose()
    {
        JobEntry? active;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            active = _active;
            if (active is not null && active.Dto.State is "running" or "queued" or "cancelling")
            {
                active.Dto.State = "interrupted";
                active.Dto.ErrorCategory = "interrupted";
                active.Dto.Error = "程序在任务完成前退出。";
                active.Dto.Hint = StagingHint(active.Dto, "任务被中断。重新连接后检查 staging 并清理，再重试。");
                active.Dto.CanRetry = true;
                active.Dto.UpdatedUtc = DateTime.UtcNow.ToString("o");
                Save(active.Dto);
            }
        }
        try { active?.Cts.Cancel(); } catch { }
    }

    private sealed class JobEntry
    {
        public JobEntry(JobDto dto, Func<CancellationToken, IProgress<JobProgress>, JobOutcome>? work)
        {
            Dto = dto;
            Work = work ?? ((_, _) => throw new BridgeException("该任务来自上一进程，不能继续执行。"));
        }
        public JobDto Dto { get; }
        public CancellationTokenSource Cts { get; } = new();
        public Func<CancellationToken, IProgress<JobProgress>, JobOutcome> Work { get; }
        public Task? Task { get; set; }
    }
}
