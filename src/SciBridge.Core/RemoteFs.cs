using System.IO.Compression;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Sftp;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace SciBridge;

public sealed record ReadResult(string Path, long Offset, long Size, byte[] Data);

internal readonly record struct Resolved(string RemotePath, string Name, SftpFileAttributes Attributes, bool IsSymlink);

/// <summary>
/// Every remote operation the tool can perform. Write operations are limited to
/// adding new files/directories, controlled copies, extraction into a new
/// directory, and a root-confined symlink; there is no overwrite, rename,
/// arbitrary delete or remote exec. Every path is confined to <see cref="Root"/>.
///
/// Note on symlinks: SSH.NET's GetAttributes issues LSTAT, so attributes never
/// follow a link. That is what makes the default "inspect but never traverse a
/// symlink" policy enforceable without a server-side realpath call.
/// </summary>
public sealed class RemoteFs : IDisposable
{
    public const int DefaultReadLength = 256 * 1024;
    public const int MaxReadLength = 4 * 1024 * 1024;
    public const int DefaultListMax = 2000;
    public const int MaxListMax = 20000;
    public const int DefaultFindMax = 500;
    public const int MaxFindMax = 5000;
    public const int DefaultFindDepth = 5;
    public const int MaxFindDepth = 12;
    public const int MaxFindDirs = 20000;
    public const int MaxFindSeconds = 45;

    private readonly SftpClient _sftp;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (DateTime At, List<ISftpFile> Entries)> _dirCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private const int CacheCapacity = 64;

    public RemoteFs(SftpClient sftp, string root, bool allowSymlinks)
    {
        _sftp = sftp;
        Root = PathGuard.NormalizeRoot(root);
        AllowSymlinks = allowSymlinks;
        Home = SafeWorkingDirectory();
    }

    public string Root { get; }
    public string Home { get; }
    public bool AllowSymlinks { get; }

    private string SafeWorkingDirectory()
    {
        try { return _sftp.WorkingDirectory ?? ""; }
        catch { return ""; }
    }

    private T Run<T>(Func<T> action, CancellationToken ct = default)
    {
        _gate.Wait(ct);
        try
        {
            if (!_sftp.IsConnected)
                throw new BridgeException("与服务器的连接已断开。请让用户在本机 SciBridge 窗口中重新连接。");
            return action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static BridgeException SymlinkRefused(string name) => new(
        $"'{name}' 是符号链接。只读策略默认拒绝跟随符号链接，以免越出获准范围。" +
        "若确需访问，请让用户在本机 SciBridge 窗口中勾选“允许跟随符号链接”后重新连接。");

    // ---------------------------------------------------------------- listing

    public ListDto List(string agentPath, int max)
    {
        var relative = PathGuard.NormalizeRelative(agentPath);
        max = Math.Clamp(max <= 0 ? DefaultListMax : max, 1, MaxListMax);

        return Run(() =>
        {
            var target = Resolve(relative);
            if (target.IsSymlink && !AllowSymlinks) throw SymlinkRefused(target.Name);
            if (!target.IsSymlink && !target.Attributes.IsDirectory)
                throw new BridgeException($"'{relative}' 不是目录。");

            List<ISftpFile> files;
            try
            {
                files = _sftp.ListDirectory(target.RemotePath).ToList();
            }
            catch (Exception ex) when (ex is not BridgeException)
            {
                throw new BridgeException($"'{relative}' 不是可访问的目录。", ex);
            }

            var entries = new List<EntryDto>();
            var truncated = false;

            foreach (var file in files)
            {
                if (file.Name is "." or "..") continue;
                if (entries.Count >= max) { truncated = true; break; }
                entries.Add(ToEntry(file.Name, file.Attributes, file.IsSymbolicLink));
            }

            return new ListDto
            {
                Path = relative,
                Count = entries.Count,
                Truncated = truncated,
                Entries = entries,
            };
        });
    }

    // ------------------------------------------------------------------- stat

    /// <summary>
    /// Reports the entry itself. A symlink is reported as a link rather than
    /// silently resolved, so an agent can see what it is without following it.
    /// </summary>
    public StatDto Stat(string agentPath)
    {
        var relative = PathGuard.NormalizeRelative(agentPath);
        return Run(() =>
        {
            var target = Resolve(relative);
            return new StatDto
            {
                Path = relative,
                Entry = ToEntry(target.Name, target.Attributes, target.IsSymlink),
            };
        });
    }

    // ------------------------------------------------------------------- read

    public ReadResult Read(string agentPath, long offset, int length)
    {
        var relative = PathGuard.NormalizeRelative(agentPath);
        if (relative == ".")
            throw new BridgeException("根目录本身不是文件。请指定具体文件名。");
        if (offset < 0)
            throw new BridgeException("offset 必须是非负整数。");
        length = length <= 0 ? DefaultReadLength : Math.Min(length, MaxReadLength);

        return Run(() =>
        {
            var target = Resolve(relative);
            if (target.IsSymlink && !AllowSymlinks) throw SymlinkRefused(target.Name);
            if (!target.IsSymlink && target.Attributes.IsDirectory)
                throw new BridgeException($"'{relative}' 是目录，不能直接读取。请先列出目录内容。");

            SftpFileStream stream;
            try
            {
                stream = _sftp.OpenRead(target.RemotePath);
            }
            catch (Exception ex) when (ex is not BridgeException)
            {
                throw new BridgeException($"'{relative}' 不是可读取的普通文件。", ex);
            }

            using (stream)
            {
                // LSTAT cannot report a link target's size, so trust the opened handle for links.
                var size = target.IsSymlink ? stream.Length : target.Attributes.Size;
                if (offset >= size)
                    return new ReadResult(relative, offset, size, Array.Empty<byte>());

                if (offset > 0) stream.Seek(offset, SeekOrigin.Begin);

                var buffer = new byte[Math.Min(length, size - offset)];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = stream.Read(buffer, total, buffer.Length - total);
                    if (read <= 0) break;
                    total += read;
                }
                if (total != buffer.Length) Array.Resize(ref buffer, total);

                return new ReadResult(relative, offset, size, buffer);
            }
        });
    }

    // ------------------------------------------------------------------- find

    /// <summary>
    /// Bounded breadth-first name search. Never recursive without limits, so an
    /// agent cannot accidentally walk an entire multi-terabyte dataset.
    /// <paramref name="depth"/> counts directory levels below the search root
    /// (the root itself is level 0).
    /// </summary>
    public FindDto Find(string agentPath, string glob, int max, int depth)
    {
        var relative = PathGuard.NormalizeRelative(agentPath);
        if (string.IsNullOrWhiteSpace(glob)) throw new BridgeException("find 需要一个 glob 参数，例如 *.nc。");
        if (glob.Length > 256) throw new BridgeException("glob 过长。");
        if (glob.Contains("..")) throw new BridgeException("glob 中不允许包含 '..'。");

        max = Math.Clamp(max <= 0 ? DefaultFindMax : max, 1, MaxFindMax);
        depth = Math.Clamp(depth <= 0 ? DefaultFindDepth : depth, 1, MaxFindDepth);

        var pathMode = glob.Contains('/');
        var regex = GlobToRegex(glob);
        var deadline = DateTime.UtcNow.AddSeconds(MaxFindSeconds);

        return Run(() =>
        {
            var start = Resolve(relative);
            if (start.IsSymlink && !AllowSymlinks) throw SymlinkRefused(start.Name);

            var result = new FindDto { Path = relative, Glob = glob };
            var queue = new Queue<(string RemotePath, string Relative, int Depth)>();
            queue.Enqueue((start.RemotePath, relative, 0));

            while (queue.Count > 0)
            {
                if (result.Entries.Count >= max) { result.Truncated = true; break; }
                if (result.DirsVisited >= MaxFindDirs || DateTime.UtcNow > deadline) { result.Truncated = true; break; }

                var (remoteDir, relDir, currentDepth) = queue.Dequeue();
                result.DirsVisited++;

                List<ISftpFile> files;
                try
                {
                    files = _sftp.ListDirectory(remoteDir).ToList();
                }
                catch (Exception ex) when (ex is not BridgeException && _sftp.IsConnected)
                {
                    continue; // An unreadable subdirectory is skipped, not fatal, for a search.
                }

                foreach (var file in files)
                {
                    if (file.Name is "." or "..") continue;
                    if (result.Entries.Count >= max) { result.Truncated = true; break; }
                    if (file.IsSymbolicLink && !AllowSymlinks) continue;

                    var childRelative = relDir == "." ? file.Name : relDir + "/" + file.Name;
                    var candidate = pathMode ? childRelative : file.Name;

                    if (regex.IsMatch(candidate))
                    {
                        var entry = ToEntry(file.Name, file.Attributes, file.IsSymbolicLink);
                        entry.Name = childRelative; // find reports the location, not just the leaf
                        result.Entries.Add(entry);
                    }

                    if (file.IsDirectory && currentDepth < depth)
                        queue.Enqueue((remoteDir.TrimEnd('/') + "/" + file.Name, childRelative, currentDepth + 1));
                }
            }

            result.Count = result.Entries.Count;
            return result;
        });
    }

    // ------------------------------------------------------------------ write

    /// <summary>
    /// Uploads a brand-new file. Existing paths are never overwritten: the
    /// caller must choose a new name. The bytes go to a temporary file in the
    /// same directory and are renamed only after the upload succeeds.
    /// </summary>
    public long UploadNew(string agentPath, Stream data, long length)
    {
        var relative = NormalizeWritePath(agentPath);

        return Run(() =>
        {
            var target = ResolveNewPath(relative);
            var temp = JoinRemote(target.ParentRemote, ".scibridge-upload-" + Guid.NewGuid().ToString("N"));

            try
            {
                _sftp.UploadFile(data, temp, canOverride: false);

                if (data is BoundedReadStream bounded && !bounded.IsFullyRead)
                    throw new BridgeException("上传数据不完整。");

                // Re-check immediately before the rename: no overwrite is allowed.
                _dirCache.Clear();
                if (ListParent(target.ParentRemote).Any(f => f.Name == target.Name))
                    throw new BridgeException($"路径已存在：'{relative}'。本工具只允许新建，不能覆盖。");

                _sftp.RenameFile(temp, target.RemotePath);
                _dirCache.Clear();
                return length;
            }
            catch (Exception ex) when (ex is not BridgeException)
            {
                throw new BridgeException($"上传失败：'{relative}'。", ex);
            }
            finally
            {
                try { if (_sftp.Exists(temp)) _sftp.DeleteFile(temp); }
                catch { /* best effort */ }
            }
        });
    }

    /// <summary>Creates one directory; the parent must already exist.</summary>
    public void CreateDirectory(string agentPath)
    {
        var relative = NormalizeWritePath(agentPath);

        Run(() =>
        {
            var target = ResolveNewPath(relative);
            try
            {
                _sftp.CreateDirectory(target.RemotePath);
                _dirCache.Clear();
                return true;
            }
            catch (Exception ex) when (ex is not BridgeException)
            {
                throw new BridgeException($"创建目录失败：'{relative}'。", ex);
            }
        });
    }

    private static string NormalizeWritePath(string? agentPath)
    {
        var relative = PathGuard.NormalizeRelative(agentPath);
        if (relative == ".")
            throw new BridgeException("根目录本身不能作为写入目标。");
        return relative;
    }

    private (string RemotePath, string ParentRemote, string Name) ResolveNewPath(string relative)
    {
        var components = PathGuard.Components(relative);
        var name = components[^1];
        var parentRelative = components.Count == 1
            ? "."
            : string.Join('/', components.Take(components.Count - 1));

        var parent = Resolve(parentRelative);
        if (parent.IsSymlink) throw SymlinkRefused(parent.Name);
        if (!parent.Attributes.IsDirectory)
            throw new BridgeException($"'{parentRelative}' 不是目录。");

        var remote = JoinRemote(parent.RemotePath, name);
        if (ListParent(parent.RemotePath).Any(f => f.Name == name))
            throw new BridgeException($"路径已存在：'{relative}'。本工具只允许新建，不能覆盖。");

        return (remote, parent.RemotePath, name);
    }

    private static string JoinRemote(string parent, string name)
        => parent == "." ? name : parent.TrimEnd('/') + "/" + name;

    public static Regex GlobToRegex(string glob)
    {
        var sb = new System.Text.StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*') { sb.Append(".*"); i++; }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    // -------------------------------------------------------------- resolution

    /// <summary>
    /// Resolves a root-relative path against the root. An intermediate symlink is
    /// always refused unless the user opted in, because traversing one is exactly
    /// how a read could escape the approved scope. A final component that is a
    /// symlink is returned as-is so callers can inspect it, and each caller decides
    /// whether following it would be safe.
    /// </summary>
    private Resolved Resolve(string relative)
    {
        var components = PathGuard.Components(relative);
        if (components.Count == 0)
        {
            var rootAttributes = _sftp.GetAttributes(Root);
            return new Resolved(Root, Root == "." ? "." : LastSegment(Root), rootAttributes, false);
        }

        var currentRemote = Root;
        var currentRelative = ".";
        ISftpFile? current = null;

        for (var i = 0; i < components.Count; i++)
        {
            var component = components[i];
            var isLast = i == components.Count - 1;

            List<ISftpFile> listing;
            try
            {
                listing = ListParent(currentRemote);
            }
            catch (Exception ex) when (ex is not BridgeException)
            {
                throw new BridgeException(
                    $"'{currentRelative}' 不是可访问的目录，无法继续解析路径。", ex);
            }

            var match = listing.FirstOrDefault(f => string.Equals(f.Name, component, StringComparison.Ordinal));
            if (match is null)
                throw new BridgeException($"路径不存在：'{JoinRelative(currentRelative, component)}'。");

            if (match.IsSymbolicLink && !AllowSymlinks && !isLast)
                throw SymlinkRefused(match.Name);

            currentRemote = currentRemote == "." ? component : currentRemote.TrimEnd('/') + "/" + component;
            currentRelative = JoinRelative(currentRelative, component);
            current = match;
        }

        return new Resolved(currentRemote, current!.Name, current.Attributes, current.IsSymbolicLink);
    }

    private static string JoinRelative(string parent, string child)
        => parent == "." ? child : parent + "/" + child;

    private static string LastSegment(string remotePath)
    {
        var trimmed = remotePath.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx < 0 ? trimmed : trimmed[(idx + 1)..];
    }

    private List<ISftpFile> ListParent(string remoteDir)
    {
        if (_dirCache.TryGetValue(remoteDir, out var cached) && DateTime.UtcNow - cached.At < CacheTtl)
            return cached.Entries;

        var entries = new List<ISftpFile>();
        foreach (var file in _sftp.ListDirectory(remoteDir))
        {
            if (file.Name is "." or "..") continue;
            entries.Add(file);
        }

        if (_dirCache.Count >= CacheCapacity) _dirCache.Clear();
        _dirCache[remoteDir] = (DateTime.UtcNow, entries);
        return entries;
    }

    // --------------------------------------------------------------- mapping

    private static EntryDto ToEntry(string name, SftpFileAttributes attributes, bool symlink)
    {
        string type;
        if (symlink) type = "link";
        else if (attributes.IsDirectory) type = "dir";
        else if (attributes.IsRegularFile) type = "file";
        else type = "other";

        return new EntryDto
        {
            Name = name,
            Type = type,
            Size = attributes.Size,
            Mtime = attributes.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Mode = Permissions(attributes),
            Symlink = symlink,
        };
    }

    private static string Permissions(SftpFileAttributes a)
    {
        Span<char> mode = stackalloc char[9];
        mode[0] = a.OwnerCanRead ? 'r' : '-';
        mode[1] = a.OwnerCanWrite ? 'w' : '-';
        mode[2] = a.OwnerCanExecute ? 'x' : '-';
        mode[3] = a.GroupCanRead ? 'r' : '-';
        mode[4] = a.GroupCanWrite ? 'w' : '-';
        mode[5] = a.GroupCanExecute ? 'x' : '-';
        mode[6] = a.OthersCanRead ? 'r' : '-';
        mode[7] = a.OthersCanWrite ? 'w' : '-';
        mode[8] = a.OthersCanExecute ? 'x' : '-';
        return new string(mode);
    }


    // --------------------------------------------------------- bulk jobs

    /// <summary>Copies one regular file to a new path, preserving mode and mtime.</summary>
    public long CopyFileNew(string sourcePath, string destPath, string stagingRelative,
        Action<TransferProgress>? progress, CancellationToken ct)
    {
        var sourceRel = PathGuard.NormalizeRelative(sourcePath);
        var destRel = NormalizeWritePath(destPath);
        var stagingRel = NormalizeStaging(stagingRelative);

        return Run(() =>
        {
            var source = Resolve(sourceRel);
            if (source.IsSymlink)
                throw new BridgeException($"源文件 '{sourceRel}' 是符号链接，复制操作拒绝跟随。");
            if (!source.Attributes.IsRegularFile)
                throw new BridgeException($"源路径 '{sourceRel}' 不是普通文件。");

            var target = ResolveNewPath(destRel);
            var staging = ResolveNewPath(stagingRel);
            var temp = staging.RemotePath;
            var total = source.Attributes.Size;
            long copied = 0;

            try
            {
                using (var input = _sftp.OpenRead(source.RemotePath))
                using (var output = _sftp.OpenWrite(temp))
                {
                    var buffer = new byte[BridgeLimits.CopyBufferBytes];
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        var read = input.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;
                        output.Write(buffer, 0, read);
                        copied += read;
                        if (copied > BridgeLimits.MaxJobBytes)
                            throw new JobLimitException(
                                $"复制超过单任务上限 {BridgeLimits.MaxJobBytes} 字节。");
                        progress?.Invoke(new TransferProgress(copied, total, 0, null, sourceRel));
                    }
                }

                _dirCache.Clear();
                if (ListParent(target.ParentRemote).Any(f => f.Name == target.Name))
                    throw new BridgeException($"路径已存在：'{destRel}'。复制不覆盖已有文件。");
                _sftp.RenameFile(temp, target.RemotePath);
                TrySetAttributes(target.RemotePath, source.Attributes);
                _dirCache.Clear();
                progress?.Invoke(new TransferProgress(copied, total, 1, 1, destRel));
                return copied;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not BridgeException)
            {
                throw new BridgeException($"复制失败：'{sourceRel}' -> '{destRel}'：{ex.Message}", ex);
            }
        }, ct);
    }

    /// <summary>
    /// Recursively copies a directory into a new destination. The destination
    /// must not exist. The copy is staged in <paramref name="stagingRelative"/>,
    /// which the caller can clean later if this throws.
    /// </summary>
    public TransferStats CopyDirectoryNew(string sourcePath, string destPath,
        string stagingRelative, Action<TransferProgress>? progress, CancellationToken ct)
    {
        var sourceRel = PathGuard.NormalizeRelative(sourcePath);
        var destRel = NormalizeWritePath(destPath);
        var stagingRel = NormalizeStaging(stagingRelative);

        return Run(() =>
        {
            var source = Resolve(sourceRel);
            if (source.IsSymlink)
                throw new BridgeException($"源目录 '{sourceRel}' 是符号链接，复制操作拒绝跟随。");
            if (!source.Attributes.IsDirectory)
                throw new BridgeException($"源路径 '{sourceRel}' 不是目录。");
            if (PathGuard.IsWithin(destRel, sourceRel))
                throw new BridgeException("目标目录不能在源目录内部，否则会递归复制自己。");

            _ = ResolveNewPath(destRel);
            var stagingTarget = ResolveNewPath(stagingRel);

            long totalBytes = 0;
            var totalFiles = 0;
            ScanTree(source.RemotePath, sourceRel, 0, ref totalBytes, ref totalFiles, ct);
            progress?.Invoke(new TransferProgress(0, totalBytes, 0, totalFiles, sourceRel));

            _sftp.CreateDirectory(stagingTarget.RemotePath);
            _dirCache.Clear();
            var staging = Resolve(stagingRel);
            if (!staging.Attributes.IsDirectory) throw new BridgeException("staging 路径不是目录。");
            var dest = ResolveNewPath(destRel);
            long bytes = 0;
            var files = 0;
            try
            {
                CopyTree(source.RemotePath, staging.RemotePath, sourceRel, 0, ref bytes, ref files,
                    totalBytes, totalFiles, progress, ct);
                TrySetAttributes(staging.RemotePath, source.Attributes);
                _dirCache.Clear();
                if (ListParent(dest.ParentRemote).Any(f => f.Name == dest.Name))
                    throw new BridgeException($"路径已存在：'{destRel}'。复制不覆盖已有目录。");
                _sftp.RenameFile(staging.RemotePath, dest.RemotePath);
                _dirCache.Clear();
                progress?.Invoke(new TransferProgress(bytes, totalBytes, files, totalFiles, destRel));
                return new TransferStats(bytes, totalBytes, files, totalFiles);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not BridgeException)
            {
                throw new BridgeException($"复制目录失败：'{sourceRel}' -> '{destRel}'：{ex.Message}", ex);
            }
        }, ct);
    }

    private void ScanTree(string remote, string relative, int depth,
        ref long bytes, ref int files, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > BridgeLimits.MaxJobDepth)
            throw new JobLimitException($"目录深度超过上限 {BridgeLimits.MaxJobDepth}。");

        foreach (var entry in _sftp.ListDirectory(remote))
        {
            if (entry.Name is "." or "..") continue;
            ct.ThrowIfCancellationRequested();
            if (entry.IsSymbolicLink)
                throw new BridgeException($"源目录中包含符号链接 '{relative}/{entry.Name}'，复制已拒绝。");

            files++;
            if (files > BridgeLimits.MaxJobFiles)
                throw new JobLimitException($"文件/目录数量超过上限 {BridgeLimits.MaxJobFiles}。");

            if (entry.IsDirectory)
            {
                ScanTree(remote.TrimEnd('/') + "/" + entry.Name, relative + "/" + entry.Name,
                    depth + 1, ref bytes, ref files, ct);
            }
            else if (entry.Attributes.IsRegularFile)
            {
                bytes += entry.Attributes.Size;
                if (bytes > BridgeLimits.MaxJobBytes)
                    throw new JobLimitException($"总大小超过单任务上限 {BridgeLimits.MaxJobBytes} 字节。");
            }
            else
            {
                throw new JobUnsupportedException(
                    $"源目录中包含不支持的文件类型：'{relative}/{entry.Name}'。");
            }
        }
    }

    private void CopyTree(string sourceRemote, string targetRemote, string relative, int depth,
        ref long bytes, ref int files, long totalBytes, int totalFiles,
        Action<TransferProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var entry in _sftp.ListDirectory(sourceRemote))
        {
            if (entry.Name is "." or "..") continue;
            ct.ThrowIfCancellationRequested();
            if (entry.IsSymbolicLink)
                throw new BridgeException($"源目录中包含符号链接：'{relative}/{entry.Name}'。");

            var childSource = sourceRemote.TrimEnd('/') + "/" + entry.Name;
            var childTarget = targetRemote.TrimEnd('/') + "/" + entry.Name;
            if (entry.IsDirectory)
            {
                _sftp.CreateDirectory(childTarget);
                files++;
                CopyTree(childSource, childTarget, relative + "/" + entry.Name, depth + 1,
                    ref bytes, ref files, totalBytes, totalFiles, progress, ct);
                TrySetAttributes(childTarget, entry.Attributes);
            }
            else if (entry.Attributes.IsRegularFile)
            {
                CopyRemoteFile(childSource, childTarget, entry.Attributes, relative + "/" + entry.Name,
                    totalBytes, totalFiles, ref bytes, ref files, progress, ct);
            }
            else
            {
                throw new JobUnsupportedException(
                    $"源目录中包含不支持的文件类型：'{relative}/{entry.Name}'。");
            }
        }
    }

    private void CopyRemoteFile(string sourceRemote, string targetRemote, SftpFileAttributes attributes,
        string relative, long totalBytes, int totalFiles, ref long bytes, ref int files,
        Action<TransferProgress>? progress, CancellationToken ct)
    {
        using (var input = _sftp.OpenRead(sourceRemote))
        using (var output = _sftp.OpenWrite(targetRemote))
        {
            var buffer = new byte[BridgeLimits.CopyBufferBytes];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = input.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                output.Write(buffer, 0, read);
                bytes += read;
                if (bytes > BridgeLimits.MaxJobBytes)
                    throw new JobLimitException($"总大小超过单任务上限 {BridgeLimits.MaxJobBytes} 字节。");
                progress?.Invoke(new TransferProgress(bytes, totalBytes, files, totalFiles, relative));
            }
        }
        files++;
        TrySetAttributes(targetRemote, attributes);
    }

    /// <summary>Creates a symlink under the access root; target must stay inside it.</summary>
    public void CreateSymlink(string linkPath, string target)
    {
        var linkRel = NormalizeWritePath(linkPath);
        var normalizedTarget = NormalizeSymlinkTarget(linkRel, target);

        Run(() =>
        {
            var link = ResolveNewPath(linkRel);
            var parentRel = linkRel.Contains('/') ? linkRel[..linkRel.LastIndexOf('/')] : ".";
            var targetRel = PathGuard.NormalizeRelative(
                parentRel == "." ? normalizedTarget : parentRel + "/" + normalizedTarget);
            var resolvedTarget = Resolve(targetRel);
            if (resolvedTarget.IsSymlink)
                throw new BridgeException("symlink 目标本身是符号链接，已拒绝。");
            _sftp.SymbolicLink(normalizedTarget, link.RemotePath);
            _dirCache.Clear();
            return true;
        });
    }

    private static string NormalizeSymlinkTarget(string linkRel, string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            throw new BridgeException("symlink 需要 target 参数。");
        if (target.Length > PathGuard.MaxPathLength)
            throw new BridgeException("symlink 目标过长。");
        var normalized = target.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
            throw new BridgeException("symlink 目标必须是根目录内的相对路径，不能是绝对路径。");
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p == ".."))
            throw new BridgeException("symlink 目标不能包含 '..'。");
        // Resolve relative to the link's parent and require it to remain inside the root.
        var linkParent = linkRel.Contains('/') ? linkRel[..linkRel.LastIndexOf('/')] : ".";
        var resolved = PathGuard.NormalizeRelative(linkParent == "." ? string.Join('/', parts) : linkParent + "/" + string.Join('/', parts));
        if (resolved == "." || PathGuard.Components(resolved).Count == 0)
            throw new BridgeException("symlink 目标不能是根目录本身。");
        return string.Join('/', parts);
    }

    private static string NormalizeStaging(string stagingRelative)
    {
        var relative = PathGuard.NormalizeRelative(stagingRelative);
        var name = PathGuard.Components(relative).LastOrDefault() ?? "";
        if (!name.StartsWith(".scibridge-staging-", StringComparison.Ordinal))
            throw new BridgeException("staging 路径必须由 SciBridge 生成。");
        return relative;
    }

    /// <summary>Deletes only a staging directory created by a job.</summary>
    public void CleanupStaging(string stagingRelative)
    {
        var relative = NormalizeStaging(stagingRelative);
        Run(() =>
        {
            var components = PathGuard.Components(relative);
            var parentRel = components.Count <= 1 ? "." : string.Join('/', components.Take(components.Count - 1));
            var name = components[^1];
            try
            {
                var parent = Resolve(parentRel);
                if (!ListParent(parent.RemotePath).Any(f => f.Name == name))
                    return true; // Failure happened before staging was created.
            }
            catch (BridgeException)
            {
                return true; // Parent does not exist either; nothing to clean.
            }

            var staging = Resolve(relative);
            if (staging.IsSymlink || !staging.Attributes.IsDirectory)
                throw new BridgeException("staging 不是可清理的目录。");
            DeleteTree(staging.RemotePath);
            _dirCache.Clear();
            return true;
        });
    }

    private void DeleteTree(string remote)
    {
        foreach (var entry in _sftp.ListDirectory(remote))
        {
            if (entry.Name is "." or "..") continue;
            var child = remote.TrimEnd('/') + "/" + entry.Name;
            if (entry.IsDirectory && !entry.IsSymbolicLink) DeleteTree(child);
            else _sftp.DeleteFile(child);
        }
        _sftp.DeleteDirectory(remote);
    }


    /// <summary>
    /// Extracts a common archive into a staged destination directory. ZIP/TAR/GZ
    /// try the forward-only reader; 7z uses the random-access archive API on a
    /// local temporary copy. Staging is preserved if extraction fails.
    /// </summary>
    public TransferStats ExtractNew(string archivePath, string destPath, string stagingRelative,
        Action<TransferProgress>? progress, CancellationToken ct)
    {
        var archiveRel = PathGuard.NormalizeRelative(archivePath);
        var destRel = NormalizeWritePath(destPath);
        var stagingRel = NormalizeStaging(stagingRelative);

        return Run(() =>
        {
            var archive = Resolve(archiveRel);
            if (archive.IsSymlink)
                throw new BridgeException($"压缩包 '{archiveRel}' 是符号链接，解压操作拒绝跟随。");
            if (!archive.Attributes.IsRegularFile)
                throw new BridgeException($"压缩包 '{archiveRel}' 不是普通文件。");

            _ = ResolveNewPath(destRel);
            var stagingTarget = ResolveNewPath(stagingRel);
            _sftp.CreateDirectory(stagingTarget.RemotePath);
            _dirCache.Clear();
            var staging = Resolve(stagingRel);

            var ext = Path.GetExtension(archive.Name).ToLowerInvariant();
            string? temp = null;
            try
            {
                TransferStats stats;
                if (ext == ".zip")
                {
                    temp = DownloadArchiveToTemp(archive, progress, ct);
                    stats = ExtractZip(new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read),
                        archive, stagingRel, progress, ct);
                }
                else if (ext == ".7z")
                {
                    temp = DownloadArchiveToTemp(archive, progress, ct);
                    stats = ExtractWithArchive(new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read),
                        archive, stagingRel, progress, ct);
                }
                else
                {
                    var seen = 0;
                    try
                    {
                        using var input = _sftp.OpenRead(archive.RemotePath);
                        stats = ExtractWithReader(input, archive, stagingRel, progress, ct,
                            () => seen++);
                    }
                    catch (Exception ex) when (seen == 0 && ex is InvalidFormatException or IOException)
                    {
                        // The forward-only reader could not identify the format;
                        // retry on a local copy with the random-access API.
                        DeleteTree(stagingTarget.RemotePath);
                        _sftp.CreateDirectory(stagingTarget.RemotePath);
                        _dirCache.Clear();
                        temp = DownloadArchiveToTemp(archive, progress, ct);
                        stats = ExtractWithArchive(new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read),
                            archive, stagingRel, progress, ct);
                    }
                }

                _dirCache.Clear();
                var dest = ResolveNewPath(destRel);
                if (ListParent(dest.ParentRemote).Any(f => f.Name == dest.Name))
                    throw new BridgeException($"路径已存在：'{destRel}'。解压不覆盖已有目录。");
                _sftp.RenameFile(stagingTarget.RemotePath, dest.RemotePath);
                _dirCache.Clear();
                return stats;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not BridgeException)
            {
                throw new BridgeException($"解压失败：'{archiveRel}'：{ex.Message}", ex);
            }
            finally
            {
                if (temp is not null)
                {
                    try { File.Delete(temp); } catch { /* best effort */ }
                }
            }
        }, ct);
    }

    /// <summary>
    /// ZIP is handled by System.IO.Compression so Unix symlink entries are
    /// detected from external attributes (SharpCompress does not expose them).
    /// </summary>
    private TransferStats ExtractZip(Stream input, Resolved archive, string stagingRel,
        Action<TransferProgress>? progress, CancellationToken ct)
    {
        using var zipStream = input;
        ZipArchive zip;
        try { zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false); }
        catch (InvalidDataException ex)
        {
            throw new JobUnsupportedException("ZIP 格式无效或不被支持：" + ex.Message);
        }
        using (zip)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var dirs = new List<(string Remote, DateTime? Mtime, int Mode)>();
            long bytes = 0;
            long validatedBytes = 0;
            var files = 0;
            var validatedFiles = 0;

            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var isDirectory = entry.Name.Length == 0 || entry.FullName.EndsWith("/", StringComparison.Ordinal);
                var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
                if ((unixMode & 0xF000) == 0xA000)
                    throw new BridgeException($"压缩包包含符号链接条目：'{entry.FullName}'，已拒绝。");

                var safe = SafeZipPath(entry.FullName, archive.Name, seen,
                    ref validatedFiles, ref validatedBytes, isDirectory,
                    isDirectory ? 0 : entry.Length, ct);
                if (safe is null) continue;

                var target = stagingRel == "." ? safe : stagingRel + "/" + safe;
                var remote = PathGuard.Combine(Root, target);
                if (isDirectory)
                {
                    EnsureParent(remote, stagingRel);
                    if (!DirectoryExists(remote)) _sftp.CreateDirectory(remote);
                    dirs.Add((remote, entry.LastWriteTime.UtcDateTime, unixMode));
                    continue;
                }

                EnsureParent(remote, stagingRel);
                using var entryStream = entry.Open();
                using (var output = _sftp.OpenWrite(remote))
                {
                    var buffer = new byte[BridgeLimits.CopyBufferBytes];
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        var read = entryStream.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;
                        output.Write(buffer, 0, read);
                        bytes += read;
                        if (bytes > BridgeLimits.MaxJobBytes)
                            throw new JobLimitException($"解压后总大小超过上限 {BridgeLimits.MaxJobBytes} 字节。");
                        progress?.Invoke(new TransferProgress(bytes, null, files, null, safe));
                    }
                }
                TrySetMtime(remote, entry.LastWriteTime.UtcDateTime);
                TrySetMode(remote, unixMode);
                files++;
            }

            foreach (var (remote, mtime, mode) in dirs.AsEnumerable().Reverse())
            {
                TrySetMtime(remote, mtime);
                TrySetMode(remote, mode);
            }
            progress?.Invoke(new TransferProgress(bytes, bytes, files, files, archive.Name));
            return new TransferStats(bytes, bytes, files, files);
        }
    }

    private static string? SafeZipPath(string raw, string archiveName, HashSet<string> seen,
        ref int files, ref long bytes, bool isDirectory, long size, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        raw = (raw ?? "").Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith('/') || raw.Contains(':') || raw.Contains('\0'))
            throw new BridgeException($"压缩包条目包含非法路径：'{raw}'。");
        var parts = new List<string>();
        foreach (var part in raw.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") throw new BridgeException($"压缩包条目越界：'{raw}'。");
            parts.Add(part);
        }
        if (parts.Count == 0) return null;
        if (parts.Count > BridgeLimits.MaxJobDepth)
            throw new JobLimitException($"压缩包条目路径深度超过上限 {BridgeLimits.MaxJobDepth}。");
        var safe = string.Join('/', parts);
        if (!seen.Add(safe))
            throw new BridgeException($"压缩包包含重复条目：'{safe}'。");
        files++;
        if (files > BridgeLimits.MaxJobFiles)
            throw new JobLimitException($"压缩包条目数量超过上限 {BridgeLimits.MaxJobFiles}。");
        if (!isDirectory)
        {
            if (size < 0) throw new BridgeException($"压缩包条目大小无效：'{safe}'。");
            bytes += size;
            if (bytes > BridgeLimits.MaxJobBytes)
                throw new JobLimitException($"解压后总大小超过上限 {BridgeLimits.MaxJobBytes} 字节。");
        }
        return safe;
    }

    private string DownloadArchiveToTemp(Resolved archive, Action<TransferProgress>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.TempDir);
        var path = Path.Combine(AppPaths.TempDir, ".scibridge-archive-" + Guid.NewGuid().ToString("N"));
        using var input = _sftp.OpenRead(archive.RemotePath);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            BridgeLimits.CopyBufferBytes);
        var buffer = new byte[BridgeLimits.CopyBufferBytes];
        long total = archive.Attributes.Size;
        long copied = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = input.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            output.Write(buffer, 0, read);
            copied += read;
            progress?.Invoke(new TransferProgress(copied, total, 0, null, "下载压缩包"));
        }
        progress?.Invoke(new TransferProgress(copied, total, 0, null, "压缩包已下载，准备解压"));
        return path;
    }

    private TransferStats ExtractWithReader(Stream input, Resolved archive, string stagingRel,
        Action<TransferProgress>? progress, CancellationToken ct, Action onEntry)
    {
        using var reader = ReaderFactory.Open(input, new ReaderOptions());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var dirs = new List<(string Remote, DateTime? Mtime)>();
        long bytes = 0;
        var files = 0;
        long validatedBytes = 0;
        var validatedFiles = 0;

        while (reader.MoveToNextEntry())
        {
            ct.ThrowIfCancellationRequested();
            onEntry();
            var entry = reader.Entry;
            if (IsMetadataEntry(entry)) continue;
            var safe = ValidateArchiveEntry(entry, archive.Name, seen,
                ref validatedFiles, ref validatedBytes, ct);
            if (safe is null) continue;

            var target = stagingRel == "." ? safe : stagingRel + "/" + safe;
            var remote = PathGuard.Combine(Root, target);
            if (entry.IsDirectory)
            {
                EnsureParent(remote, stagingRel);
                if (!DirectoryExists(remote)) _sftp.CreateDirectory(remote);
                dirs.Add((remote, entry.LastModifiedTime));
                continue;
            }

            EnsureParent(remote, stagingRel);
            using var entryStream = reader.OpenEntryStream();
            using (var output = _sftp.OpenWrite(remote))
            {
                var buffer = new byte[BridgeLimits.CopyBufferBytes];
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = entryStream.Read(buffer, 0, buffer.Length);
                    if (read <= 0) break;
                    output.Write(buffer, 0, read);
                    bytes += read;
                    if (bytes > BridgeLimits.MaxJobBytes)
                        throw new JobLimitException($"解压后总大小超过上限 {BridgeLimits.MaxJobBytes} 字节。");
                    progress?.Invoke(new TransferProgress(bytes, null, files, null, safe));
                }
            }
            TrySetMtime(remote, entry.LastModifiedTime);
            files++;
        }

        foreach (var (remote, mtime) in dirs.AsEnumerable().Reverse())
            TrySetMtime(remote, mtime);
        progress?.Invoke(new TransferProgress(bytes, bytes, files, files, archive.Name));
        return new TransferStats(bytes, bytes, files, files);
    }

    private TransferStats ExtractWithArchive(Stream input, Resolved archive, string stagingRel,
        Action<TransferProgress>? progress, CancellationToken ct)
    {
        using var archiveStream = input;
        using var container = ArchiveFactory.Open(archiveStream, new ReaderOptions());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var dirs = new List<(string Remote, DateTime? Mtime)>();
        long bytes = 0;
        var files = 0;
        long validatedBytes = 0;
        var validatedFiles = 0;

        foreach (var entry in container.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (IsMetadataEntry(entry)) continue;
            var safe = ValidateArchiveEntry(entry, archive.Name, seen,
                ref validatedFiles, ref validatedBytes, ct);
            if (safe is null) continue;

            var target = stagingRel == "." ? safe : stagingRel + "/" + safe;
            var remote = PathGuard.Combine(Root, target);
            if (entry.IsDirectory)
            {
                EnsureParent(remote, stagingRel);
                if (!DirectoryExists(remote)) _sftp.CreateDirectory(remote);
                dirs.Add((remote, entry.LastModifiedTime));
                continue;
            }

            EnsureParent(remote, stagingRel);
            using var entryStream = entry.OpenEntryStream();
            using (var output = _sftp.OpenWrite(remote))
            {
                var buffer = new byte[BridgeLimits.CopyBufferBytes];
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = entryStream.Read(buffer, 0, buffer.Length);
                    if (read <= 0) break;
                    output.Write(buffer, 0, read);
                    bytes += read;
                    if (bytes > BridgeLimits.MaxJobBytes)
                        throw new JobLimitException($"解压后总大小超过上限 {BridgeLimits.MaxJobBytes} 字节。");
                    progress?.Invoke(new TransferProgress(bytes, null, files, null, safe));
                }
            }
            TrySetMtime(remote, entry.LastModifiedTime);
            files++;
        }

        foreach (var (remote, mtime) in dirs.AsEnumerable().Reverse())
            TrySetMtime(remote, mtime);
        progress?.Invoke(new TransferProgress(bytes, bytes, files, files, archive.Name));
        return new TransferStats(bytes, bytes, files, files);
    }

    private static bool IsMetadataEntry(IEntry entry)
        => entry.Key is "@PaxHeader" or "@LongLink" or "@GlobalHeader";

    private static string? ValidateArchiveEntry(IEntry entry, string archiveName, HashSet<string> seen,
        ref int files, ref long bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsMetadataEntry(entry))
            return null;
        if (!string.IsNullOrEmpty(entry.LinkTarget))
            throw new BridgeException($"压缩包包含符号链接条目：'{entry.Key}'，已拒绝。");
        if (entry.IsEncrypted)
            throw new JobUnsupportedException("不支持加密压缩包。");

        var raw = entry.Key ?? "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (entry.IsDirectory) return null;
            raw = FallbackArchiveName(archiveName);
        }
        raw = raw.Replace('\\', '/');
        if (raw.StartsWith('/') || raw.Contains(':') || raw.Contains('\0'))
            throw new BridgeException($"压缩包条目包含非法路径：'{entry.Key}'。");

        var parts = new List<string>();
        foreach (var part in raw.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") throw new BridgeException($"压缩包条目越界：'{entry.Key}'。");
            parts.Add(part);
        }
        if (parts.Count == 0) return null;
        if (parts.Count > BridgeLimits.MaxJobDepth)
            throw new JobLimitException($"压缩包条目路径深度超过上限 {BridgeLimits.MaxJobDepth}。");
        var safe = string.Join('/', parts);
        if (safe.StartsWith("@PaxHeader", StringComparison.Ordinal) ||
            safe.StartsWith("@LongLink", StringComparison.Ordinal) ||
            safe.StartsWith("@GlobalHeader", StringComparison.Ordinal))
            return null;
        if (!seen.Add(safe))
            throw new BridgeException($"压缩包包含重复条目：'{safe}'。");

        files++;
        if (files > BridgeLimits.MaxJobFiles)
            throw new JobLimitException($"压缩包条目数量超过上限 {BridgeLimits.MaxJobFiles}。");
        if (!entry.IsDirectory)
        {
            if (entry.Size < 0) throw new BridgeException($"压缩包条目大小无效：'{safe}'。");
            bytes += entry.Size;
            if (bytes > BridgeLimits.MaxJobBytes)
                throw new JobLimitException($"解压后总大小超过上限 {BridgeLimits.MaxJobBytes} 字节。");
        }
        return safe;
    }

    private static string FallbackArchiveName(string archiveName)
    {
        var name = Path.GetFileName(archiveName);
        foreach (var suffix in new[] { ".tar.gz", ".tgz", ".gz", ".7z", ".zip", ".rar", ".tar" })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var trimmed = name[..^suffix.Length];
                return string.IsNullOrWhiteSpace(trimmed) ? "extracted" : trimmed;
            }
        }
        return "extracted";
    }

    private void EnsureParent(string remote, string stagingRel)
    {
        var stagingRemote = PathGuard.Combine(Root, stagingRel);
        var prefix = stagingRemote.TrimEnd('/') + "/";
        if (!remote.StartsWith(prefix, StringComparison.Ordinal))
            throw new BridgeException("解压条目越出了 staging 目录。");
        var relative = remote[prefix.Length..];
        var slash = relative.LastIndexOf('/');
        if (slash <= 0) return;
        var current = stagingRemote;
        foreach (var part in relative[..slash].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + part;
            if (!DirectoryExists(current)) _sftp.CreateDirectory(current);
        }
    }

    private bool DirectoryExists(string remote)
    {
        try { return _sftp.GetAttributes(remote).IsDirectory; }
        catch { return false; }
    }

    private void TrySetMode(string remote, int unixMode)
    {
        if ((unixMode & 0xF000) == 0) return; // no Unix mode in this archive entry
        try
        {
            short mode = 0;
            if ((unixMode & 0x100) != 0) mode += 400;
            if ((unixMode & 0x080) != 0) mode += 200;
            if ((unixMode & 0x040) != 0) mode += 100;
            if ((unixMode & 0x020) != 0) mode += 40;
            if ((unixMode & 0x010) != 0) mode += 20;
            if ((unixMode & 0x008) != 0) mode += 10;
            if ((unixMode & 0x004) != 0) mode += 4;
            if ((unixMode & 0x002) != 0) mode += 2;
            if ((unixMode & 0x001) != 0) mode += 1;
            _sftp.ChangePermissions(remote, mode);
        }
        catch (Exception ex) { Log.Write("set archive mode failed: " + ex.Message); }
    }

    private void TrySetMtime(string remote, DateTime? mtime)
    {
        if (mtime is null) return;
        try { _sftp.SetLastWriteTimeUtc(remote, mtime.Value.ToUniversalTime()); }
        catch (Exception ex) { Log.Write("set mtime failed: " + ex.Message); }
    }

    private void TrySetAttributes(string remote, SftpFileAttributes attributes)
    {
        try
        {
            // SSH.NET's ChangePermissions treats the short as decimal digits of
            // an octal mode (e.g. 640), not as the bit value 0o640.
            short mode = 0;
            if (attributes.OwnerCanRead) mode += 400;
            if (attributes.OwnerCanWrite) mode += 200;
            if (attributes.OwnerCanExecute) mode += 100;
            if (attributes.GroupCanRead) mode += 40;
            if (attributes.GroupCanWrite) mode += 20;
            if (attributes.GroupCanExecute) mode += 10;
            if (attributes.OthersCanRead) mode += 4;
            if (attributes.OthersCanWrite) mode += 2;
            if (attributes.OthersCanExecute) mode += 1;
            _sftp.ChangePermissions(remote, mode);
            _sftp.SetLastAccessTimeUtc(remote, attributes.LastAccessTimeUtc);
            _sftp.SetLastWriteTimeUtc(remote, attributes.LastWriteTimeUtc);
        }
        catch (Exception ex) { Log.Write("set attributes failed: " + ex.Message); }
    }

    public void Dispose()
    {
        try { _sftp.Dispose(); } catch { /* best effort */ }
        _gate.Dispose();
    }
}
