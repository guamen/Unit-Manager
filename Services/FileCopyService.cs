using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using FileViewer.Models;
using FluentFTP;
using FluentFTP.Exceptions;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace FileViewer.Services;

internal sealed record FileCopyProgress(string Text, int? Percent = null, bool Log = false);

internal static class FileCopyService
{
    private const int RetryLimit = 2;

    public static bool IsOperationError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception
        or JsonException or FtpException or SshException or SocketException or TimeoutException or AuthenticationException;

    public static void Validate(FileCopyJob job)
    {
        if (job.Sources.Length == 0)
            throw new ArgumentException("Add at least one source file or folder.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CopyLocation source in job.Sources)
        {
            if (!names.Add(source.Name))
                throw new ArgumentException($"Two source items have the same name: {source.Name}");
            if (job.Archive is null && (source.Contains(job.Destination) || source.Contains(job.Destination.Child(source.Name))))
                throw new ArgumentException($"The destination would copy {source} onto itself or into its own folder.");
        }

        if (job.Archive is not null)
        {
            CopyLocation work = CopyLocation.Local(FileCopyJournal.WorkFolder(job));
            if (job.Sources.Any(source => source.Contains(work)))
                throw new ArgumentException("Choose a 7-Zip working folder outside the selected sources.");
            if (work.Contains(job.Destination))
                throw new ArgumentException("Choose a destination outside the 7-Zip working folder.");
            work.Child(job.Archive.Name);
            job.Destination.Child(job.Archive.Name);
        }
    }

    public static async Task<bool> RunAsync(FileCopyJob job, IReadOnlyDictionary<CopyServer, CopyCredentials> credentials,
        IProgress<FileCopyProgress> progress, CancellationToken token)
    {
        using var jobLock = FileCopyJournal.Lock();
        FileCopyJob? saved = FileCopyJournal.Load();
        if (saved is null)
            FileCopyJournal.Save(job);
        else if (saved.Id != job.Id)
            throw new InvalidOperationException("Another File Copy job is already saved. Reopen Unit Manager to load it.");
        if (FileCopyJournal.IsComplete(job))
            return true;

        if (job.Archive is not null && !await PrepareArchiveAsync(job, credentials, progress, token))
            return false;

        string planPath = FileCopyJournal.CopyPlan(job);
        CopyPlanEntry[]? plan = FileCopyJournal.Read<CopyPlanEntry[]>(planPath);
        if (plan is null)
        {
            plan = await BuildPlanWithRetryAsync(job.Sources, credentials, progress, token);
            FileCopyJournal.Write(planPath, plan);
        }

        if (!await TransferAsync(job, plan, job.Destination, "copy", "Copying", credentials, progress, token))
            return false;

        FileCopyJournal.MarkComplete(job);
        try
        {
            FileCopyJournal.CleanWorkFolder(job);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report(progress, $"Could not remove the 7-Zip working folder: {ex.Message}");
        }
        return true;
    }

    private static async Task<bool> PrepareArchiveAsync(FileCopyJob job, IReadOnlyDictionary<CopyServer, CopyCredentials> credentials,
        IProgress<FileCopyProgress> progress, CancellationToken token)
    {
        string jobFolder = FileCopyJournal.JobFolder(job);
        string copyPlan = FileCopyJournal.CopyPlan(job);
        if (File.Exists(copyPlan))
            return true;

        string sevenZip = SevenZipArchive.FindExecutable();
        CopyLocation work = CopyLocation.Local(FileCopyJournal.WorkFolder(job));
        CopyLocation input = work.Child("input");
        CopyLocation[] remote = job.Sources.Where(source => source.Server is not null).ToArray();
        if (remote.Length != 0)
        {
            string stagePlan = Path.Combine(jobFolder, "stage.json");
            CopyPlanEntry[]? stage = FileCopyJournal.Read<CopyPlanEntry[]>(stagePlan);
            if (stage is null)
            {
                stage = await BuildPlanWithRetryAsync(remote, credentials, progress, token);
                FileCopyJournal.Write(stagePlan, stage);
            }
            if (!await TransferAsync(job, stage, input, "stage", "Downloading for 7-Zip", credentials, progress, token))
                return false;
        }

        CopyLocation[] archiveSources = job.Sources.Select(source => source.Server is null ? source : input.Child(source.Name)).ToArray();
        string output = work.Child("archive").Path;
        IReadOnlyList<string> files = await SevenZipArchive.CreateAsync(sevenZip, job.Archive!, archiveSources, output, progress, token);
        var volumes = files.Select(path => new FileInfo(path)).Select(file =>
            new CopyPlanEntry(CopyLocation.Local(file.FullName), file.Name, CopyEntryKind.File, file.Length, file.LastWriteTimeUtc)).ToArray();
        FileCopyJournal.Write(copyPlan, volumes);
        Report(progress, $"7-Zip created {volumes.Length:N0} file(s).");
        return true;
    }

    private static async Task<CopyPlanEntry[]> BuildPlanWithRetryAsync(IEnumerable<CopyLocation> sources,
        IReadOnlyDictionary<CopyServer, CopyCredentials> credentials, IProgress<FileCopyProgress> progress, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var connections = new CopyConnections(credentials);
            try
            {
                return await BuildPlanAsync(sources, connections, progress, token);
            }
            catch (Exception ex) when (attempt < RetryLimit && IsTransient(ex))
            {
                await RetryAsync(progress, "Reading the sources", ex, attempt, token);
            }
        }
    }

    private static async Task<CopyPlanEntry[]> BuildPlanAsync(IEnumerable<CopyLocation> sources, CopyConnections connections,
        IProgress<FileCopyProgress> progress, CancellationToken token)
    {
        var plan = new List<CopyPlanEntry>();
        var clock = Stopwatch.StartNew();
        foreach (CopyLocation source in sources)
        {
            progress.Report(new($"Reading {source}…"));
            FileCopyStorage storage = await connections.GetAsync(source.Server, token);
            CopyItem root = await storage.StatAsync(source.Path, token) ?? throw new FileNotFoundException($"Source not found: {source}");
            if (root.Kind == CopyEntryKind.LinkOrSpecial)
                throw new InvalidOperationException($"Select a regular file or folder instead of {source}.");
            var pending = new Stack<(CopyLocation Source, string Relative, CopyEntryKind Kind)>();
            pending.Push((source, source.Name, root.Kind));
            while (pending.TryPop(out var item))
            {
                token.ThrowIfCancellationRequested();
                if (item.Kind == CopyEntryKind.Directory)
                {
                    plan.Add(new(item.Source, item.Relative, item.Kind, 0, default));
                    IReadOnlyList<CopyItem> children = await storage.ListAsync(item.Source.Path, token);
                    foreach (CopyItem child in children.Reverse())
                    {
                        if (child.Name is "." or "..")
                            continue;
                        if (child.Kind == CopyEntryKind.LinkOrSpecial)
                        {
                            Report(progress, $"Skipped link or special file: {item.Source}/{child.Name}");
                            continue;
                        }
                        pending.Push((item.Source.Child(child.Name), item.Relative + "/" + child.Name, child.Kind));
                    }
                }
                else
                {
                    CopyItem? file = await storage.StatAsync(item.Source.Path, token);
                    if (file is not { Kind: CopyEntryKind.File, Length: >= 0 })
                        throw new IOException($"Could not read the size of {item.Source}.");
                    plan.Add(new(item.Source, item.Relative, item.Kind, file.Length, file.Modified));
                }
                if (clock.ElapsedMilliseconds >= 200)
                {
                    progress.Report(new($"Reading sources · {plan.Count:N0} items found"));
                    clock.Restart();
                }
            }
        }
        return plan.ToArray();
    }

    private static async Task<bool> TransferAsync(FileCopyJob job, CopyPlanEntry[] plan, CopyLocation destination, string phase,
        string action, IReadOnlyDictionary<CopyServer, CopyCredentials> credentials, IProgress<FileCopyProgress> progress, CancellationToken token)
    {
        using var checkpoint = new CopyCheckpoint(Path.Combine(FileCopyJournal.JobFolder(job), phase + ".checkpoint"), plan.Length);
        using var sources = new CopyConnections(credentials);
        using var destinations = new CopyConnections(credentials);
        var knownDirectories = new HashSet<CopyLocation>();
        var buffer = new byte[128 * 1024];
        var clock = Stopwatch.StartNew();
        int completed = checkpoint.CompletedCount;
        if (completed > 0)
            Report(progress, $"{action}: {completed:N0} of {plan.Length:N0} items already completed.");

        for (int index = 0; index < plan.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (checkpoint.IsComplete(index))
                continue;
            if (phase == "copy" && job.Archive is { VolumeMiB: > 0 } && index == plan.Length - 1 && completed != index)
                break;
            CopyPlanEntry entry = plan[index];
            bool mustRestartFile = false;

            void ShowProgress(long bytes, bool force = false)
            {
                if (!force && clock.ElapsedMilliseconds < 200)
                    return;
                double fraction = entry.Length == 0 ? 0 : (double)bytes / entry.Length;
                string size = entry.Kind == CopyEntryKind.File ? $" · {FormatSize(bytes)} / {FormatSize(entry.Length)}" : string.Empty;
                progress.Report(new($"{action} · {completed:N0}/{plan.Length:N0} · {entry.RelativePath}{size}",
                    Math.Min(99, (int)((completed + fraction) / plan.Length * 100))));
                clock.Restart();
            }

            ShowProgress(0);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    CopyLocation target = destination.Resolve(entry.RelativePath);
                    FileCopyStorage output = await destinations.GetAsync(target.Server, token);
                    if (entry.Kind == CopyEntryKind.Directory)
                        await EnsureDirectoryAsync(output, target, knownDirectories, token);
                    else
                    {
                        CopyLocation parent = target.Parent!;
                        await EnsureDirectoryAsync(output, parent, knownDirectories, token);
                        string partial = parent.Child($"UnitManager-{job.Id:N}-{index:x}.part").Path;
                        FileCopyStorage input = await sources.GetAsync(entry.Source.Server, token);
                        await CopyFileAsync(input, output, entry, target.Path, partial, checkpoint, index, mustRestartFile,
                            buffer, ShowProgress, progress, token);
                    }
                }
                catch (CopyResumeUnsupportedException) when (!mustRestartFile)
                {
                    sources.Reset();
                    destinations.Reset();
                    knownDirectories.Clear();
                    mustRestartFile = true;
                    Report(progress, $"{entry.RelativePath}: this FTP server requires restarting the current file.");
                    continue;
                }
                catch (Exception ex) when (IsOperationError(ex))
                {
                    token.ThrowIfCancellationRequested();
                    sources.Reset();
                    destinations.Reset();
                    knownDirectories.Clear();
                    if (attempt < RetryLimit && (IsTransient(ex) || ex is IOException and not FileNotFoundException))
                    {
                        await RetryAsync(progress, entry.RelativePath, ex, attempt, token);
                        continue;
                    }
                    if (IsTransient(ex) || ex is CopyConnectionException)
                        throw;
                    Report(progress, $"{entry.RelativePath}: {ex.Message}");
                    break;
                }

                checkpoint.MarkComplete(index);
                completed++;
                break;
            }
        }

        if (completed == plan.Length)
        {
            progress.Report(new($"{action} completed · {completed:N0} items", 100));
            return true;
        }
        Report(progress, $"{action} paused with {plan.Length - completed:N0} item(s) pending. Use Resume after resolving the errors.");
        return false;
    }

    private static async Task EnsureDirectoryAsync(FileCopyStorage storage, CopyLocation directory, HashSet<CopyLocation> known,
        CancellationToken token)
    {
        var ancestors = new Stack<CopyLocation>();
        for (CopyLocation? current = directory; current is not null && !known.Contains(current); current = current.Parent)
            ancestors.Push(current);
        while (ancestors.TryPop(out CopyLocation? path))
        {
            CopyItem? item = await storage.StatAsync(path.Path, token);
            if (item is null)
            {
                await storage.CreateDirectoryAsync(path.Path, token);
                item = await storage.StatAsync(path.Path, token);
            }
            if (item?.Kind != CopyEntryKind.Directory)
                throw new InvalidOperationException($"The destination path is not a regular folder: {path}");
            known.Add(path);
        }
    }

    private static async Task CopyFileAsync(FileCopyStorage input, FileCopyStorage output, CopyPlanEntry entry, string target,
        string partial, CopyCheckpoint checkpoint, int index, bool restart, byte[] buffer, Action<long, bool> update,
        IProgress<FileCopyProgress> progress, CancellationToken token)
    {
        CopyItem? final = await output.StatAsync(target, token);
        CopyItem? temporary = await output.StatAsync(partial, token);
        if (final is not null)
        {
            // A crash can occur after the rename but before the final checkpoint write.
            if (checkpoint.IsReady(index) && temporary is null && final is { Kind: CopyEntryKind.File } && final.Length == entry.Length)
                return;
            throw new InvalidOperationException($"A destination item already exists: {target}");
        }
        if (temporary is not null && (temporary.Kind != CopyEntryKind.File || temporary.Length < 0 || temporary.Length > entry.Length))
            throw new InvalidOperationException($"The partial file has an unexpected type or size: {partial}");

        await CheckSourceAsync(input, entry, token);
        long offset = restart ? 0 : temporary?.Length ?? 0;
        if (offset != 0)
            Report(progress, $"Resuming {entry.RelativePath} at byte {offset:N0}.");
        update(offset, true);
        if (temporary is null || offset < entry.Length || restart)
        {
            await CopyDataAsync(input, output, entry, partial, offset, buffer, update, token);
            await CheckSourceAsync(input, entry, token);
        }

        if (await output.StatAsync(partial, token) is not { Kind: CopyEntryKind.File } result || result.Length != entry.Length)
            throw new IOException($"The partial file does not have the expected size: {partial}");
        checkpoint.MarkReady(index);
        await output.MoveAsync(partial, target, token);
    }

    private static async Task CheckSourceAsync(FileCopyStorage input, CopyPlanEntry entry, CancellationToken token)
    {
        CopyItem? file = await input.StatAsync(entry.Source.Path, token);
        if (file is not { Kind: CopyEntryKind.File } || file.Length != entry.Length || file.Modified != entry.Modified)
            throw new InvalidOperationException($"The source changed since the job was prepared: {entry.Source}");
    }

    private static async Task CopyDataAsync(FileCopyStorage input, FileCopyStorage output, CopyPlanEntry entry, string partial,
        long offset, byte[] buffer, Action<long, bool> update, CancellationToken token)
    {
        Stream? reader = null;
        Stream? writer = null;
        try
        {
            writer = await output.OpenWriteAsync(partial, offset, token);
            reader = await input.OpenReadAsync(entry.Source.Path, offset, token);
            long copied = offset;
            int bytes;
            while ((bytes = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
            {
                if (bytes > entry.Length - copied)
                {
                    var error = new IOException($"The source delivered more bytes than expected: {entry.Source}");
                    if (offset > 0 && input is FtpCopyStorage)
                        throw new CopyResumeUnsupportedException(error);
                    throw error;
                }
                await writer.WriteAsync(buffer.AsMemory(0, bytes), token);
                copied += bytes;
                update(copied, false);
            }

            await writer.FlushAsync(token);
            if (writer is FileStream local)
                local.Flush(flushToDisk: true);
            await CloseStreamAsync(reader, token);
            reader = null;
            await CloseStreamAsync(writer, token);
            writer = null;
            if (copied != entry.Length)
                throw new IOException($"The transfer stopped at byte {copied:N0} of {entry.Length:N0}.");
        }
        finally
        {
            await CloseAfterFailureAsync(reader);
            await CloseAfterFailureAsync(writer);
        }
    }

    private static async ValueTask CloseStreamAsync(Stream stream, CancellationToken token)
    {
        if (stream is FtpDataStream ftp)
            await ftp.CloseAsync(token);
        await stream.DisposeAsync();
    }

    private static async ValueTask CloseAfterFailureAsync(Stream? stream)
    {
        if (stream is null)
            return;
        try
        {
            await CloseStreamAsync(stream, CancellationToken.None);
        }
        catch (Exception ex) when (IsOperationError(ex)) { }
    }

    private static bool IsTransient(Exception ex) => ex is SocketException or TimeoutException or SshOperationTimeoutException
        or SshConnectionException { DisconnectReason: DisconnectReason.None or DisconnectReason.ConnectionLost or DisconnectReason.ByApplication }
        or FtpCommandException { CompletionCode: "421" or "425" or "426" or "450" or "451" or "452" };

    private static async Task RetryAsync(IProgress<FileCopyProgress> progress, string item, Exception ex, int attempt, CancellationToken token)
    {
        Report(progress, $"{item}: {ex.Message} Retrying ({attempt + 1}/{RetryLimit})…");
        await Task.Delay(TimeSpan.FromSeconds(attempt + 1), token);
    }

    private static string FormatSize(long bytes) => bytes < 1024 * 1024
        ? $"{bytes:N0} B" : $"{bytes / (1024d * 1024):N1} MiB";

    private static void Report(IProgress<FileCopyProgress> progress, string text) => progress.Report(new(text, Log: true));

    private sealed class CopyConnections(IReadOnlyDictionary<CopyServer, CopyCredentials> credentials) : IDisposable
    {
        private readonly LocalCopyStorage _local = new();
        private readonly Dictionary<CopyServer, FileCopyStorage> _servers = [];

        public async Task<FileCopyStorage> GetAsync(CopyServer? server, CancellationToken token)
        {
            if (server is null)
                return _local;
            if (_servers.TryGetValue(server, out FileCopyStorage? existing))
                return existing;
            CopyCredentials login = credentials[server];
            FileCopyStorage storage;
            try
            {
                storage = server.IsSftp
                    ? await SftpCopyStorage.ConnectAsync(server, login, token)
                    : await FtpCopyStorage.ConnectAsync(server, login, token);
            }
            catch (Exception ex) when (IsOperationError(ex) && !IsTransient(ex))
            {
                throw new CopyConnectionException($"Could not connect to {server.Address}. {ex.Message}", ex);
            }
            _servers.Add(server, storage);
            return storage;
        }

        public void Reset()
        {
            foreach (FileCopyStorage storage in _servers.Values)
                storage.Dispose();
            _servers.Clear();
        }

        public void Dispose() => Reset();
    }

    private sealed class CopyConnectionException(string message, Exception inner) : InvalidOperationException(message, inner);
}
