using System.Diagnostics;
using System.Text;
using FileViewer.Models;

namespace FileViewer.Services;

internal static class SevenZipArchive
{
    public static string FindExecutable()
    {
        string[] programFolders = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
        IEnumerable<string> pathFolders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator);
        foreach (string folder in programFolders.Where(folder => folder.Length != 0).Select(folder => Path.Combine(folder, "7-Zip"))
            .Concat(pathFolders.Select(folder => folder.Trim().Trim('"'))))
        {
            if (Path.IsPathFullyQualified(folder) && File.Exists(Path.Combine(folder, "7z.exe")))
                return Path.Combine(folder, "7z.exe");
        }
        throw new FileNotFoundException("7-Zip is required for packaging. Install it or add its folder to PATH.");
    }

    public static async Task<IReadOnlyList<string>> CreateAsync(string sevenZip, CopyArchive archive, CopyLocation[] sources,
        string output, IProgress<FileCopyProgress> progress, CancellationToken token)
    {
        using var storage = new LocalCopyStorage();
        foreach (CopyLocation source in sources)
        {
            CopyItem? item = await storage.StatAsync(source.Path, token);
            if (item is not { Kind: CopyEntryKind.File or CopyEntryKind.Directory })
                throw new InvalidOperationException($"7-Zip needs a regular file or folder at {source.Path}.");
        }

        if (Directory.Exists(output))
            Directory.Delete(output, recursive: true);
        Directory.CreateDirectory(output);
        string list = Path.Combine(Path.GetDirectoryName(output)!, "sources.txt");
        await File.WriteAllLinesAsync(list, sources.Select(source => Path.TrimEndingDirectorySeparator(source.Path)), Encoding.UTF8, token);

        string archivePath = Path.Combine(output, archive.Name);
        var start = new ProcessStartInfo(sevenZip)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in new[] { "a", "-t7z", "-scsUTF-8", "-sccUTF-8", "-spd", "-snl", "-bso0", "-bse2", "-bsp1", "-y" })
            start.ArgumentList.Add(argument);
        if (archive.VolumeMiB > 0)
            start.ArgumentList.Add(FormattableString.Invariant($"-v{archive.VolumeMiB}m"));
        start.ArgumentList.Add(archivePath);
        start.ArgumentList.Add("@" + list);

        token.ThrowIfCancellationRequested();
        progress.Report(new($"Creating {archive.Name} with 7-Zip…"));
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start 7-Zip.");
        Task progressReader = ReadProgressAsync(process.StandardOutput, archive.Name, progress);
        Task<string> errorReader = ReadErrorsAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
        finally
        {
            await Task.WhenAll(progressReader, errorReader);
        }

        if (process.ExitCode != 0)
            throw new IOException($"7-Zip exited with code {process.ExitCode}. {(await errorReader).Trim()}");

        string[] files = Directory.GetFiles(output);
        if (files.Length == 0 || (archive.VolumeMiB == 0 && !File.Exists(archivePath))
            || (archive.VolumeMiB != 0 && !File.Exists(archivePath + ".001")))
            throw new IOException("7-Zip did not produce the expected archive files.");
        // A split archive is opened from .001, so make that volume visible at the destination last.
        return files.OrderBy(path => path == archivePath + ".001").ThenBy(path => path, StringComparer.Ordinal).ToArray();
    }

    private static async Task ReadProgressAsync(StreamReader reader, string name, IProgress<FileCopyProgress> progress)
    {
        var buffer = new char[1024];
        var clock = Stopwatch.StartNew();
        int current = 0;
        int last = -1;
        int length;
        while ((length = await reader.ReadAsync(buffer.AsMemory())) != 0)
        {
            for (int index = 0; index < length; index++)
            {
                char character = buffer[index];
                if (char.IsAsciiDigit(character))
                {
                    current = Math.Min(101, current * 10 + character - '0');
                    continue;
                }
                if (character == '%' && current <= 100 && current != last && clock.ElapsedMilliseconds >= 200)
                {
                    progress.Report(new($"Creating {name} with 7-Zip · {current}%", current));
                    last = current;
                    clock.Restart();
                }
                current = 0;
            }
        }
    }

    private static async Task<string> ReadErrorsAsync(StreamReader reader)
    {
        const int limit = 4096;
        var errors = new StringBuilder();
        var buffer = new char[1024];
        int length;
        while ((length = await reader.ReadAsync(buffer.AsMemory())) != 0)
        {
            errors.Append(buffer, 0, length);
            if (errors.Length > limit)
                errors.Remove(0, errors.Length - limit);
        }
        return errors.ToString();
    }
}
