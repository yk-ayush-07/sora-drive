using Renci.SshNet;
using Renci.SshNet.Sftp;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.CloudProviders.Sftp;

/// <summary>
/// SFTP cloud provider adapter backed by SSH.NET with thread-safe byte-range seeking
/// and encrypted container detection via the sd1_ filename prefix.
/// </summary>
public sealed class SftpProvider : ICloudProvider, IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _username;
    private readonly string? _privateKeyPath;
    private readonly string _remoteBasePath;
    private readonly ITokenStore _credentialStore;
    private readonly SemaphoreSlim _clientLock = new(1, 1);

    private SftpClient? _client;

    public string ProviderId => "sftp";
    public string AccountId { get; }
    public string DisplayName { get; }

    public SftpProvider(
        string accountId,
        string displayName,
        string host,
        int port,
        string username,
        string? privateKeyPath = null,
        string? remoteBasePath = null,
        ITokenStore? credentialStore = null)
    {
        AccountId = accountId;
        DisplayName = displayName;
        _host = host;
        _port = port <= 0 ? 22 : port;
        _username = username;
        _privateKeyPath = privateKeyPath;
        _remoteBasePath = NormalizeUnixRoot(remoteBasePath);
        _credentialStore = credentialStore ?? new FileTokenStore();
    }

    public async Task<bool> AuthenticateAsync(CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        return true;
    }

    public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default)
        => Task.FromResult(_client?.IsConnected == true);

    public async Task RevokeAsync(CancellationToken ct = default)
    {
        await _clientLock.WaitAsync(ct);
        try
        {
            _client?.Dispose();
            _client = null;
        }
        finally
        {
            _clientLock.Release();
        }
        await _credentialStore.DeleteAsync(AccountId, ct);
    }

    public Task<CloudItem> GetRootAsync(CancellationToken ct = default)
        => Task.FromResult(new CloudItem
        {
            Id = "root",
            Name = DisplayName,
            ParentId = string.Empty,
            IsFolder = true,
            Size = 0,
            CreatedTime = DateTimeOffset.UtcNow,
            ModifiedTime = DateTimeOffset.UtcNow
        });

    public async Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
    {
        string targetPath = ResolveRemotePath(folderId);
        await _clientLock.WaitAsync(ct);
        try
        {
            var client = await EnsureConnectedCoreAsync(ct);
            var entries = await Task.Run(() => client.ListDirectory(targetPath).ToList(), ct);

            var items = new List<CloudItem>(entries.Count);
            foreach (ISftpFile entry in entries)
            {
                if (entry.Name is "." or "..") continue;
                items.Add(MapSftpFile(entry, folderId));
            }
            return items;
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
    {
        string targetPath = ResolveRemotePath(fileId);
        await _clientLock.WaitAsync(ct);
        try
        {
            var client = await EnsureConnectedCoreAsync(ct);
            return await Task.Run(() =>
            {
                if (!client.Exists(targetPath)) return null;
                ISftpFile entry = client.Get(targetPath);
                return MapSftpFile(entry, GetParentUnixPath(targetPath));
            }, ct);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
    {
        if (length <= 0) return [];
        string targetPath = ResolveRemotePath(fileId);

        await _clientLock.WaitAsync(ct);
        try
        {
            var client = await EnsureConnectedCoreAsync(ct);
            return await Task.Run(() =>
            {
                using var stream = client.OpenRead(targetPath);
                if (offset >= stream.Length) return [];

                stream.Seek(offset, SeekOrigin.Begin);
                int toRead = (int)Math.Min(length, stream.Length - offset);
                byte[] buffer = new byte[toRead];
                int readTotal = 0;
                while (readTotal < toRead)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = stream.Read(buffer, readTotal, toRead - readTotal);
                    if (n == 0) break;
                    readTotal += n;
                }

                return readTotal == buffer.Length ? buffer : buffer[..readTotal];
            }, ct);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public Task<CloudItem> UploadAsync(
        string parentFolderId,
        string fileName,
        Stream content,
        long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        string dirPath = ResolveRemotePath(parentFolderId);
        string targetPath = dirPath == "/" ? $"/{fileName}" : $"{dirPath.TrimEnd('/')}/{fileName}";
        return WriteRemoteFileAsync(targetPath, parentFolderId, content, progress, ct);
    }

    public Task<CloudItem> UpdateFileAsync(
        string fileId,
        string fileName,
        Stream content,
        long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        string targetPath = ResolveRemotePath(fileId);
        string parent = Path.GetDirectoryName(targetPath)?.Replace('\\', '/') ?? "/";
        return WriteRemoteFileAsync(targetPath, string.IsNullOrEmpty(parent) ? "/" : parent, content, progress, ct);
    }

    private async Task<CloudItem> WriteRemoteFileAsync(
        string targetPath,
        string parentFolderId,
        Stream content,
        IProgress<long>? progress,
        CancellationToken ct)
    {
        await _clientLock.WaitAsync(ct);
        try
        {
            var client = await EnsureConnectedCoreAsync(ct);
            return await Task.Run(() =>
            {
                using var remoteStream = client.Open(targetPath, FileMode.Create, FileAccess.Write);
                byte[] buffer = new byte[256 * 1024];
                long uploaded = 0;
                int read;
                while ((read = content.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    remoteStream.Write(buffer, 0, read);
                    uploaded += read;
                    progress?.Report(uploaded);
                }
                remoteStream.Flush();

                ISftpFile created = client.Get(targetPath);
                return MapSftpFile(created, parentFolderId);
            }, ct);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default)
    {
        string dirPath = ResolveRemotePath(parentFolderId);
        string targetPath = dirPath == "/" ? $"/{folderName}" : $"{dirPath.TrimEnd('/')}/{folderName}";

        await _clientLock.WaitAsync(ct);
        try
        {
            var client = await EnsureConnectedCoreAsync(ct);
            return await Task.Run(() =>
            {
                client.CreateDirectory(targetPath);
                ISftpFile created = client.Get(targetPath);
                return MapSftpFile(created, parentFolderId);
            }, ct);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task DeleteAsync(string fileId, CancellationToken ct = default)
    {
        string targetPath = ResolveRemotePath(fileId);
        await _clientLock.WaitAsync(ct);
        try
        {
            var client = await EnsureConnectedCoreAsync(ct);
            await Task.Run(() =>
            {
                if (client.Exists(targetPath))
                    client.Delete(targetPath);
            }, ct);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default)
    {
        string oldPath = ResolveRemotePath(fileId);
        string parent = !string.IsNullOrEmpty(newParentId)
            ? ResolveRemotePath(newParentId)
            : GetParentUnixPath(oldPath);
        string name = !string.IsNullOrEmpty(newName) ? newName : Path.GetFileName(oldPath.TrimEnd('/'));
        string newPath = parent == "/" ? $"/{name}" : $"{parent.TrimEnd('/')}/{name}";

        await _clientLock.WaitAsync(ct);
        try
        {
            var client = await EnsureConnectedCoreAsync(ct);
            return await Task.Run(() =>
            {
                client.RenameFile(oldPath, newPath);
                ISftpFile moved = client.Get(newPath);
                return MapSftpFile(moved, newParentId ?? parent);
            }, ct);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default)
        => Task.FromResult<string?>($"sftp://{_username}@{_host}:{_port}{ResolveRemotePath(fileId)}");

    public async Task<CloudStorageQuota?> GetStorageQuotaAsync(CancellationToken ct = default)
    {
        await _clientLock.WaitAsync(ct);
        try
        {
            var client = await EnsureConnectedCoreAsync(ct);
            return await Task.Run<CloudStorageQuota?>(() =>
            {
                try
                {
                    var stat = client.GetStatus(_remoteBasePath);
                    ulong blockUnit = stat.FileSystemBlockSize > 0 ? stat.FileSystemBlockSize : stat.BlockSize;
                    if (blockUnit == 0 || stat.TotalBlocks == 0)
                        return null;

                    ulong usedBlocks = stat.TotalBlocks > stat.FreeBlocks
                        ? stat.TotalBlocks - stat.FreeBlocks
                        : 0;
                    long totalBytes = (long)Math.Min(long.MaxValue, stat.TotalBlocks * blockUnit);
                    long usedBytes = (long)Math.Min(long.MaxValue, usedBlocks * blockUnit);
                    return new CloudStorageQuota(usedBytes, totalBytes);
                }
                catch
                {
                    return null;
                }
            }, ct);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        await _clientLock.WaitAsync(ct);
        try
        {
            await EnsureConnectedCoreAsync(ct);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    private async Task<SftpClient> EnsureConnectedCoreAsync(CancellationToken ct)
    {
        if (_client is { IsConnected: true })
            return _client;

        _client?.Dispose();

        ConnectionInfo connInfo;
        if (!string.IsNullOrWhiteSpace(_privateKeyPath) && File.Exists(_privateKeyPath))
        {
            var storedPassphrase = (await _credentialStore.LoadAsync(AccountId, ct))?.AccessToken;
            var keyFile = string.IsNullOrEmpty(storedPassphrase)
                ? new PrivateKeyFile(_privateKeyPath)
                : new PrivateKeyFile(_privateKeyPath, storedPassphrase);
            connInfo = new PrivateKeyConnectionInfo(_host, _port, _username, keyFile);
        }
        else
        {
            string password = (await _credentialStore.LoadAsync(AccountId, ct))?.AccessToken ?? string.Empty;
            connInfo = new PasswordConnectionInfo(_host, _port, _username, password);
        }

        _client = new SftpClient(connInfo);
        await Task.Run(() => _client.Connect(), ct);
        return _client;
    }

    private CloudItem MapSftpFile(ISftpFile entry, string parentId)
    {
        bool isEncrypted = !entry.IsDirectory && SoraEncryptedContainerMath.IsEncryptedFileName(entry.Name);
        long? plainSize = isEncrypted ? SoraEncryptedContainerMath.ComputePlaintextLength(entry.Length) : null;

        return new CloudItem
        {
            Id = entry.FullName,
            Name = entry.Name,
            ParentId = parentId,
            IsFolder = entry.IsDirectory,
            Size = entry.Length,
            CreatedTime = new DateTimeOffset(entry.LastWriteTimeUtc, TimeSpan.Zero),
            ModifiedTime = new DateTimeOffset(entry.LastWriteTimeUtc, TimeSpan.Zero),
            WebViewLink = $"sftp://{_username}@{_host}:{_port}{entry.FullName}",
            IsEncrypted = isEncrypted,
            PlaintextSize = plainSize
        };
    }

    private string ResolveRemotePath(string folderOrFileId)
    {
        if (string.IsNullOrWhiteSpace(folderOrFileId) || folderOrFileId == "root")
            return _remoteBasePath;
        return folderOrFileId;
    }

    private static string NormalizeUnixRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        string normalized = path.Replace('\\', '/').Trim();
        return normalized.StartsWith('/') ? normalized : "/" + normalized;
    }

    private static string GetParentUnixPath(string path)
    {
        int idx = path.TrimEnd('/').LastIndexOf('/');
        return idx <= 0 ? "/" : path[..idx];
    }

    public void Dispose()
    {
        _client?.Dispose();
        _clientLock.Dispose();
    }
}
