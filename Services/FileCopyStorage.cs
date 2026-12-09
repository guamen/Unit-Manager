using System.Net.Security;
using FileViewer.Models;
using FluentFTP;
using FluentFTP.Exceptions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace FileViewer.Services;

internal enum CopyEntryKind { File, Directory, LinkOrSpecial }

internal sealed record CopyItem(string Name, CopyEntryKind Kind, long Length = 0, DateTime Modified = default);

internal abstract class FileCopyStorage : IDisposable
{
    public abstract Task<CopyItem?> StatAsync(string path, CancellationToken token);
    public abstract Task<IReadOnlyList<CopyItem>> ListAsync(string path, CancellationToken token);
    public abstract Task CreateDirectoryAsync(string path, CancellationToken token);
    public abstract Task<Stream> OpenReadAsync(string path, long offset, CancellationToken token);
    public abstract Task<Stream> OpenWriteAsync(string path, long offset, CancellationToken token);
    public abstract Task MoveAsync(string source, string destination, CancellationToken token);
    public virtual void Dispose() { }
}

internal sealed class LocalCopyStorage : FileCopyStorage
{
    public override Task<CopyItem?> StatAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Win32 GetFileAttributes requires a path below a UNC share root.
        if (path.StartsWith(@"\\", StringComparison.Ordinal) && Path.GetPathRoot(path) == path)
            return Task.FromResult<CopyItem?>(new(path, CopyEntryKind.Directory));
        try
        {
            return Task.FromResult<CopyItem?>(Describe(new FileInfo(path)));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult<CopyItem?>(null);
        }
    }

    public override Task<IReadOnlyList<CopyItem>> ListAsync(string path, CancellationToken token)
    {
        var results = new List<CopyItem>();
        foreach (FileSystemInfo item in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            results.Add(Describe(item));
        }
        return Task.FromResult<IReadOnlyList<CopyItem>>(results);
    }

    private static CopyItem Describe(FileSystemInfo item)
    {
        FileAttributes attributes = File.GetAttributes(item.FullName);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return new(item.Name, CopyEntryKind.LinkOrSpecial);
        if ((attributes & FileAttributes.Directory) != 0)
            return new(item.Name, CopyEntryKind.Directory);
        long size = item is FileInfo file ? file.Length : new FileInfo(item.FullName).Length;
        return new(item.Name, CopyEntryKind.File, size, item.LastWriteTimeUtc);
    }

    public override Task CreateDirectoryAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(path);
        return Task.CompletedTask;
    }

    public override Task<Stream> OpenReadAsync(string path, long offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.Position = offset;
        return Task.FromResult<Stream>(stream);
    }

    public override Task<Stream> OpenWriteAsync(string path, long offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stream = new FileStream(path, offset == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write,
            FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult<Stream>(stream);
    }

    public override Task MoveAsync(string source, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        File.Move(source, destination);
        return Task.CompletedTask;
    }
}

internal sealed class FtpCopyStorage(AsyncFtpClient client) : FileCopyStorage
{
    public static async Task<FtpCopyStorage> ConnectAsync(CopyServer server, CopyCredentials credentials, CancellationToken token)
    {
        var config = new FtpConfig
        {
            EncryptionMode = server.Protocol == "ftps" ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None,
            ConnectTimeout = 15_000,
            ReadTimeout = 15_000,
            DataConnectionConnectTimeout = 15_000,
            DataConnectionReadTimeout = 15_000,
            DataConnectionWriteTimeout = 15_000
        };
        var ftp = new AsyncFtpClient(server.Host, credentials.User, credentials.Password, server.Port, config);
        ftp.ValidateCertificate += (_, e) => e.Accept = e.PolicyErrors == SslPolicyErrors.None;
        try
        {
            await ftp.Connect(token);
            return new(ftp);
        }
        catch
        {
            ftp.Dispose();
            throw;
        }
    }

    public override async Task<CopyItem?> StatAsync(string path, CancellationToken token)
    {
        if (path == "/")
            return new("/", CopyEntryKind.Directory);
        FtpListItem? item = await client.GetObjectInfo(path, dateModified: true, token);
        if (item is { Type: FtpObjectType.File })
        {
            long size = await client.GetFileSize(path, defaultValue: item.Size, token);
            return Describe(item) with { Length = size };
        }
        return item is null ? null : Describe(item);
    }

    public override async Task<IReadOnlyList<CopyItem>> ListAsync(string path, CancellationToken token) =>
        (await client.GetListing(path, token)).Select(Describe).ToArray();

    private static CopyItem Describe(FtpListItem item) => new(item.Name, item.Type switch
    {
        FtpObjectType.File => CopyEntryKind.File,
        FtpObjectType.Directory => CopyEntryKind.Directory,
        _ => CopyEntryKind.LinkOrSpecial
    }, item.Size, item.Modified);

    public override async Task CreateDirectoryAsync(string path, CancellationToken token)
    {
        await client.CreateDirectory(path, force: false, token);
    }

    public override async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken token)
    {
        try
        {
            return await client.OpenRead(path, FtpDataType.Binary, offset, fileLen: -1, token);
        }
        catch (FtpCommandException ex) when (offset > 0 && Unsupported(ex))
        {
            throw new CopyResumeUnsupportedException(ex);
        }
    }

    public override async Task<Stream> OpenWriteAsync(string path, long offset, CancellationToken token)
    {
        if (offset == 0)
            return await client.OpenWrite(path, FtpDataType.Binary, fileLen: -1, token);
        try
        {
            return await client.OpenAppend(path, FtpDataType.Binary, fileLen: offset, token);
        }
        catch (FtpCommandException ex) when (Unsupported(ex))
        {
            throw new CopyResumeUnsupportedException(ex);
        }
    }

    private static bool Unsupported(FtpCommandException ex) => ex.CompletionCode is "500" or "501" or "502" or "504";

    public override async Task MoveAsync(string source, string destination, CancellationToken token)
    {
        if (!await client.MoveFile(source, destination, FtpRemoteExists.Skip, token))
            throw new IOException($"The server could not rename the partial file to {destination}.");
    }

    public override void Dispose() => client.Dispose();
}

internal sealed class SftpCopyStorage(SftpClient client, PrivateKeyFile? key) : FileCopyStorage
{
    public static async Task<SftpCopyStorage> ConnectAsync(CopyServer server, CopyCredentials credentials, CancellationToken token)
    {
        PrivateKeyFile? privateKey = null;
        SftpClient? sftp = null;
        string? actualFingerprint = null;
        try
        {
            if (credentials.KeyFile.Length != 0)
            {
                privateKey = credentials.Password.Length == 0
                    ? new PrivateKeyFile(credentials.KeyFile)
                    : new PrivateKeyFile(credentials.KeyFile, credentials.Password);
            }

            AuthenticationMethod authentication = privateKey is null
                ? new PasswordAuthenticationMethod(credentials.User, credentials.Password)
                : new PrivateKeyAuthenticationMethod(credentials.User, privateKey);
            var connection = new ConnectionInfo(server.Host, server.Port, credentials.User, authentication)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            sftp = new SftpClient(connection) { OperationTimeout = TimeSpan.FromSeconds(15) };
            sftp.HostKeyReceived += (_, e) =>
            {
                string fingerprint = "SHA256:" + e.FingerPrintSHA256;
                e.CanTrust = fingerprint.Equals(credentials.Fingerprint, StringComparison.Ordinal);
                if (!e.CanTrust)
                    actualFingerprint = fingerprint;
            };
            await sftp.ConnectAsync(token);
            return new(sftp, privateKey);
        }
        catch (SshConnectionException ex) when (actualFingerprint is not null)
        {
            sftp?.Dispose();
            privateKey?.Dispose();
            throw new InvalidOperationException($"The SFTP host key for {server.Address} differs from the expected key. The server presented {actualFingerprint}.", ex);
        }
        catch
        {
            sftp?.Dispose();
            privateKey?.Dispose();
            throw;
        }
    }

    public override async Task<CopyItem?> StatAsync(string path, CancellationToken token)
    {
        try
        {
            return Describe(await client.GetAsync(path, token));
        }
        catch (SftpPathNotFoundException)
        {
            return null;
        }
    }

    public override async Task<IReadOnlyList<CopyItem>> ListAsync(string path, CancellationToken token)
    {
        var results = new List<CopyItem>();
        await foreach (ISftpFile item in client.ListDirectoryAsync(path, token))
            results.Add(Describe(item));
        return results;
    }

    private static CopyItem Describe(ISftpFile item) => new(item.Name, item.IsDirectory ? CopyEntryKind.Directory
        : item.IsRegularFile ? CopyEntryKind.File : CopyEntryKind.LinkOrSpecial, item.Length, item.LastWriteTimeUtc);

    public override Task CreateDirectoryAsync(string path, CancellationToken token) => client.CreateDirectoryAsync(path, token);

    public override async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken token)
    {
        SftpFileStream stream = await client.OpenAsync(path, FileMode.Open, FileAccess.Read, token);
        try
        {
            stream.Position = offset;
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    public override async Task<Stream> OpenWriteAsync(string path, long offset, CancellationToken token) =>
        await client.OpenAsync(path, offset == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, token);

    public override Task MoveAsync(string source, string destination, CancellationToken token) =>
        client.RenameFileAsync(source, destination, token);

    public override void Dispose()
    {
        client.Dispose();
        key?.Dispose();
    }
}

internal sealed class CopyResumeUnsupportedException(Exception innerException)
    : IOException("The FTP server does not support resuming this file.", innerException);
