using System.Text.Json;
using FileViewer.Models;

namespace FileViewer.Services;

internal static class FileCopyJournal
{
    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Guaroa Software", "Unit Manager", "File Copy");

    private static string ActiveJob => Path.Combine(Folder, "active.json");
    public static string JobFolder(FileCopyJob job) => Path.Combine(Folder, job.Id.ToString("N"));
    public static string WorkFolder(FileCopyJob job) => Path.Combine(job.Archive!.WorkFolder, $"UnitManager-FileCopy-{job.Id:N}");
    public static string CopyPlan(FileCopyJob job) => Path.Combine(JobFolder(job), "copy.json");
    private static string CompletedMarker(FileCopyJob job) => Path.Combine(JobFolder(job), "complete.json");

    public static FileStream Lock()
    {
        Directory.CreateDirectory(Folder);
        try
        {
            return new FileStream(Path.Combine(Folder, "active.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            throw new InvalidOperationException("Another Unit Manager window is using File Copy.", ex);
        }
    }

    public static FileCopyJob? Load() => Read<FileCopyJob>(ActiveJob);

    public static void Save(FileCopyJob job)
    {
        Directory.CreateDirectory(JobFolder(job));
        Write(ActiveJob, job);
    }

    public static bool IsComplete(FileCopyJob job) => File.Exists(CompletedMarker(job));
    public static void MarkComplete(FileCopyJob job) => Write(CompletedMarker(job), true);

    public static void Forget(FileCopyJob job)
    {
        using var jobLock = Lock();
        if (Load()?.Id != job.Id)
            throw new InvalidOperationException("The saved File Copy job has changed. Reopen Unit Manager to load it.");
        CleanWorkFolder(job);
        Directory.Delete(JobFolder(job), recursive: true);
        File.Delete(ActiveJob);
    }

    public static void CleanWorkFolder(FileCopyJob job)
    {
        if (job.Archive is not null && Directory.Exists(WorkFolder(job)))
            Directory.Delete(WorkFolder(job), recursive: true);
    }

    public static T? Read<T>(string path) where T : class
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(input) ?? throw new IOException($"The File Copy journal is empty: {path}");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public static void Write<T>(string path, T value)
    {
        string temporary = path + ".tmp";
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, value);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}

internal sealed record CopyPlanEntry(CopyLocation Source, string RelativePath, CopyEntryKind Kind, long Length, DateTime Modified);

internal sealed class CopyCheckpoint : IDisposable
{
    private const byte Ready = 1;
    private const byte Complete = 2;
    private readonly FileStream _stream;
    private readonly byte[] _states;

    public CopyCheckpoint(string path, int count)
    {
        _stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.RandomAccess);
        try
        {
            if (_stream.Length > count)
                throw new IOException("The transfer checkpoint does not match the saved list of files.");
            _states = new byte[count];
            _stream.ReadExactly(_states, 0, (int)_stream.Length);
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    public bool IsReady(int index) => _states[index] == Ready;
    public bool IsComplete(int index) => _states[index] == Complete;
    public int CompletedCount => _states.Count(state => state == Complete);
    public void MarkReady(int index) => Save(index, Ready);
    public void MarkComplete(int index) => Save(index, Complete);

    private void Save(int index, byte state)
    {
        _stream.Position = index;
        _stream.WriteByte(state);
        _stream.Flush(flushToDisk: true);
        _states[index] = state;
    }

    public void Dispose() => _stream.Dispose();
}
