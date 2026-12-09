namespace SciBridge;

/// <summary>A transport-independent request for one operation.</summary>
public sealed record BridgeRequest(
    string Op,
    string Path = ".",
    long Offset = 0,
    int Length = 0,
    string? Glob = null,
    int Max = 0,
    int Depth = 0,
    string Format = "text");

public abstract record BridgeResult
{
    public sealed record Payload(object Dto) : BridgeResult;
    public sealed record Accepted(object Dto) : BridgeResult;
    public sealed record Raw(ReadResult Data, bool AsBase64, bool AsText) : BridgeResult;
    public sealed record Failure(string Message) : BridgeResult;
}

/// <summary>
/// Dispatches every read and (when enabled) write operation. This is the only
/// place that turns a request into remote work, so the surface stays auditable.
/// Write capability is deliberately limited to new files and new directories;
/// there is no overwrite, rename, delete or remote-exec operation.
/// </summary>
public sealed class BridgeService
{
    private static readonly string[] ReadOperationNames = { "health", "list", "stat", "read", "find" };

    private readonly RemoteFs _fs;
    private readonly SessionInfo _session;
    private readonly AuditLog _audit;
    private readonly JobManager _jobs;
    private readonly SemaphoreSlim _concurrency = new(4, 4);

    public BridgeService(RemoteFs fs, SessionInfo session, AuditLog audit)
    {
        _fs = fs;
        _session = session;
        _audit = audit;
        _jobs = new JobManager(fs, audit);
    }

    public RemoteFs FileSystem => _fs;
    public bool CanUpload => _session.AllowUpload;
    public bool CanMkdir => _session.AllowMkdir;
    public bool CanCopyFile => _session.AllowCopyFile;
    public bool CanCopyDirectory => _session.AllowCopyDirectory;
    public bool CanExtract => _session.AllowExtract;
    public bool CanSymlink => _session.AllowSymlink;

    public BridgeResult Execute(BridgeRequest request)
    {
        _concurrency.Wait();
        try
        {
            BridgeResult result = request.Op switch
            {
                "health" => new BridgeResult.Payload(Health()),
                "list" => new BridgeResult.Payload(_fs.List(request.Path, request.Max)),
                "stat" => new BridgeResult.Payload(_fs.Stat(request.Path)),
                "find" => new BridgeResult.Payload(_fs.Find(request.Path, request.Glob ?? "", request.Max, request.Depth)),
                "read" => new BridgeResult.Raw(
                    _fs.Read(request.Path, request.Offset, request.Length),
                    AsBase64: request.Format == "b64" || request.Format == "json",
                    AsText: request.Format == "text"),
                _ => new BridgeResult.Failure(
                    $"不支持的操作 '{request.Op}'。支持：{string.Join(", ", SupportedOperations())}。"),
            };

            _audit.Write(request.Op, AuditTarget(request), Summary(result));
            return result;
        }
        catch (BridgeException ex)
        {
            _audit.Write(request.Op, AuditTarget(request), "error=" + ex.Message);
            return new BridgeResult.Failure(ex.Message);
        }
        catch (Exception ex)
        {
            Log.Write($"op={request.Op} path={request.Path} failed: {ex}");
            var message = FriendlyFailure(ex);
            _audit.Write(request.Op, AuditTarget(request), "error=" + message);
            return new BridgeResult.Failure(message);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    /// <summary>Uploads a brand-new file; existing files are never overwritten.</summary>
    public BridgeResult Upload(string path, Stream data, long length)
    {
        _concurrency.Wait();
        try
        {
            if (!CanUpload)
                return Reject("upload", path, "写入未开启：用户没有允许上传新文件。");

            var bytes = _fs.UploadNew(path, data, length);
            var dto = new WriteDto { Operation = "upload", Path = path, Bytes = bytes };
            _audit.Write("upload", path, $"ok bytes={bytes}");
            return new BridgeResult.Payload(dto);
        }
        catch (BridgeException ex)
        {
            _audit.Write("upload", path, "error=" + ex.Message);
            return new BridgeResult.Failure(ex.Message);
        }
        catch (Exception ex)
        {
            Log.Write($"upload path={path} failed: {ex}");
            var message = FriendlyFailure(ex);
            _audit.Write("upload", path, "error=" + message);
            return new BridgeResult.Failure(message);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    /// <summary>Creates one new directory; the parent must already exist.</summary>
    public BridgeResult Mkdir(string path)
    {
        _concurrency.Wait();
        try
        {
            if (!CanMkdir)
                return Reject("mkdir", path, "写入未开启：用户没有允许创建目录。");

            _fs.CreateDirectory(path);
            var dto = new WriteDto { Operation = "mkdir", Path = path, Bytes = 0 };
            _audit.Write("mkdir", path, "ok");
            return new BridgeResult.Payload(dto);
        }
        catch (BridgeException ex)
        {
            _audit.Write("mkdir", path, "error=" + ex.Message);
            return new BridgeResult.Failure(ex.Message);
        }
        catch (Exception ex)
        {
            Log.Write($"mkdir path={path} failed: {ex}");
            var message = FriendlyFailure(ex);
            _audit.Write("mkdir", path, "error=" + message);
            return new BridgeResult.Failure(message);
        }
        finally
        {
            _concurrency.Release();
        }
    }


    // ------------------------------------------------------------- jobs

    public BridgeResult StartCopyFile(string from, string to)
    {
        if (!CanCopyFile) return Reject("copy-file", from, "复制文件未开启。");
        string staging;
        try { staging = StagingFor(to); }
        catch (BridgeException ex) { return Reject("copy-file", from, ex.Message); }
        return _jobs.Start("copy-file", from, to, staging, (ct, report) =>
        {
            var bytes = _fs.CopyFileNew(from, to, staging,
                p => report.Report(ToJobProgress(p)), ct);
            return new JobOutcome { Bytes = bytes, TotalBytes = bytes, Files = 1, TotalFiles = 1 };
        });
    }

    public BridgeResult StartCopyDirectory(string from, string to)
    {
        if (!CanCopyDirectory) return Reject("copy-dir", from, "复制文件夹未开启。");
        string staging;
        try { staging = StagingFor(to); }
        catch (BridgeException ex) { return Reject("copy-dir", from, ex.Message); }
        return _jobs.Start("copy-dir", from, to, staging, (ct, report) =>
        {
            var stats = _fs.CopyDirectoryNew(from, to, staging,
                p => report.Report(ToJobProgress(p)), ct);
            return new JobOutcome
            {
                Bytes = stats.Bytes, TotalBytes = stats.TotalBytes,
                Files = stats.Files, TotalFiles = stats.TotalFiles,
            };
        });
    }

    public BridgeResult StartExtract(string path, string dest)
    {
        if (!CanExtract) return Reject("extract", path, "解压未开启。");
        string staging;
        try { staging = StagingFor(dest); }
        catch (BridgeException ex) { return Reject("extract", path, ex.Message); }
        return _jobs.Start("extract", path, dest, staging, (ct, report) =>
        {
            var stats = _fs.ExtractNew(path, dest, staging,
                p => report.Report(ToJobProgress(p)), ct);
            return new JobOutcome
            {
                Bytes = stats.Bytes, TotalBytes = stats.TotalBytes,
                Files = stats.Files, TotalFiles = stats.TotalFiles,
            };
        });
    }

    public BridgeResult CreateSymlink(string path, string target)
    {
        if (!CanSymlink) return Reject("symlink", path, "创建符号链接未开启。");
        try
        {
            _fs.CreateSymlink(path, target);
            _audit.Write("symlink", path, "ok target=" + target);
            return new BridgeResult.Payload(new WriteDto
            {
                Operation = "symlink", Path = path, Bytes = 0,
            });
        }
        catch (BridgeException ex)
        {
            _audit.Write("symlink", path, "error=" + ex.Message);
            return new BridgeResult.Failure(ex.Message);
        }
        catch (Exception ex)
        {
            Log.Write($"symlink path={path} failed: {ex}");
            var message = FriendlyFailure(ex);
            _audit.Write("symlink", path, "error=" + message);
            return new BridgeResult.Failure(message);
        }
    }

    public BridgeResult GetJob(string id)
        => _jobs.Get(id) is { } dto
            ? new BridgeResult.Payload(dto)
            : new BridgeResult.Failure($"找不到任务 '{id}'。");

    public BridgeResult ListJobs() => new BridgeResult.Payload(_jobs.List());

    public BridgeResult CancelJob(string id) => _jobs.Cancel(id);

    public BridgeResult CleanupJob(string id) => _jobs.Cleanup(id);

    private static JobProgress ToJobProgress(TransferProgress p) => new()
    {
        Bytes = p.Bytes, TotalBytes = p.TotalBytes,
        Files = p.Files, TotalFiles = p.TotalFiles, Current = p.Current,
    };

    private static string StagingFor(string destination)
    {
        var relative = PathGuard.NormalizeRelative(destination);
        var components = PathGuard.Components(relative);
        if (components.Count == 0) throw new BridgeException("目标不能是根目录。");
        var parent = components.Count == 1
            ? "."
            : string.Join('/', components.Take(components.Count - 1));
        var name = ".scibridge-staging-" +
            Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        return parent == "." ? name : parent + "/" + name;
    }

    private BridgeResult Reject(string operation, string path, string message)
    {
        _audit.Write(operation, path, "error=" + message);
        return new BridgeResult.Failure(message);
    }

    private IEnumerable<string> SupportedOperations()
    {
        foreach (var op in ReadOperationNames) yield return op;
        if (CanUpload) yield return "upload";
        if (CanMkdir) yield return "mkdir";
        if (CanCopyFile) yield return "copy-file";
        if (CanCopyDirectory) yield return "copy-dir";
        if (CanExtract) yield return "extract";
        if (CanSymlink) yield return "symlink";
        yield return "job";
    }

    private static string AuditTarget(BridgeRequest request)
    {
        var text = request.Path;
        if (request.Op == "read")
            text += $" offset={request.Offset} length={request.Length}";
        if (request.Op == "find" && !string.IsNullOrWhiteSpace(request.Glob))
            text += $" glob={request.Glob} max={request.Max} depth={request.Depth}";
        return text;
    }

    private static string Summary(BridgeResult result) => result switch
    {
        BridgeResult.Payload { Dto: ListDto list } =>
            $"ok count={list.Count} truncated={list.Truncated}",
        BridgeResult.Payload { Dto: FindDto find } =>
            $"ok count={find.Count} dirs={find.DirsVisited} truncated={find.Truncated}",
        BridgeResult.Payload { Dto: WriteDto write } =>
            $"ok bytes={write.Bytes}",
        BridgeResult.Payload => "ok",
        BridgeResult.Raw raw =>
            $"ok bytes={raw.Data.Data.Length} size={raw.Data.Size}",
        BridgeResult.Failure failure => "error=" + failure.Message,
        _ => "ok",
    };

    /// <summary>
    /// A real liveness probe: a cheap LSTAT of the access root proves that the
    /// SSH session and the approved root are both usable.
    /// </summary>
    private HealthDto Health()
    {
        _fs.Stat(".");

        var writeOperations = new List<string>();
        if (_session.AllowUpload) writeOperations.Add("upload");
        if (_session.AllowMkdir) writeOperations.Add("mkdir");
        if (_session.AllowCopyFile) writeOperations.Add("copy-file");
        if (_session.AllowCopyDirectory) writeOperations.Add("copy-dir");
        if (_session.AllowExtract) writeOperations.Add("extract");
        if (_session.AllowSymlink) writeOperations.Add("symlink");

        return new HealthDto
        {
            Version = _session.AppVersion,
            Host = _session.Host,
            Port = _session.Port,
            User = _session.User,
            Root = _fs.Root,
            Home = _fs.Home,
            ReadOnly = writeOperations.Count == 0,
            RootReachable = true,
            AllowSymlinks = _fs.AllowSymlinks,
            AllowUpload = _session.AllowUpload,
            AllowMkdir = _session.AllowMkdir,
            AllowCopyFile = _session.AllowCopyFile,
            AllowCopyDirectory = _session.AllowCopyDirectory,
            AllowExtract = _session.AllowExtract,
            AllowSymlink = _session.AllowSymlink,
            Operations = ReadOperationNames.ToList(),
            WriteOperations = writeOperations,
        };
    }

    private static string FriendlyFailure(Exception ex) => ex switch
    {
        Renci.SshNet.Common.SshOperationTimeoutException =>
            "服务器响应超时。数据可能过大或网络不稳定，请缩小请求范围后重试。",
        Renci.SshNet.Common.SshConnectionException =>
            "与服务器的连接已中断。请让用户在本机 SciBridge 窗口中重新连接。",
        UnauthorizedAccessException or Renci.SshNet.Common.SftpPermissionDeniedException =>
            "服务器拒绝访问该路径（权限不足）。",
        _ => ex.Message,
    };

    public void Dispose()
    {
        _jobs.Dispose();
        _concurrency.Dispose();
    }
}
