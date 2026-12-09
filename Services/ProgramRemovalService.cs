using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FileViewer.Models;

namespace FileViewer.Services;

internal sealed record LeftoverReview(ProgramLeftover[] Items, string[] Messages);

internal sealed class ProgramRemovalService(string? stateFolder = null)
{
    private readonly string _state = stateFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Guaroa Software", "Unit Manager", "Uninstall");

    public bool HasPending => Directory.Exists(_state) && Directory.EnumerateFiles(_state, "*.json").Any();

    public async Task RunBatchAsync(InstalledProgram[] selected, InstalledProgram[] inventory, IProgress<string> progress, CancellationToken stop)
    {
        using var operation = Lock();
        for (int index = 0; index < selected.Length && !stop.IsCancellationRequested; index++)
        {
            InstalledProgram program = selected[index];
            progress.Report($"[{index + 1}/{selected.Length}] Uninstalling {program.Name}…");
            try
            {
                if (!program.CanUninstall)
                    throw new InvalidOperationException("Windows does not expose a removal command for this program.");
                if (program.Registration is { } registration && InstalledProgramCatalog.ReadRegistration(registration) != program)
                    throw new InvalidOperationException("The registration changed. Refresh the list and select the program again.");
                RemovalFootprint footprint = ProgramLeftoverScanner.Capture(program, inventory);
                // Keep the identity if the uninstaller restarts Windows or exits after launching a child process.
                Save(footprint);
                int code = await RunUninstallerAsync(program);
                string message;
                switch (code)
                {
                    case 0:
                        message = "The uninstaller finished. Review leftovers after Windows removes the registration.";
                        break;
                    case 1641:
                    case 3010:
                        Save(footprint with { RestartRequiredSince = DateTime.UtcNow });
                        message = "Restart Windows to finish, then review leftovers.";
                        break;
                    case 1605 when program.ProductCode is not null:
                        message = "Windows Installer reports that the product is absent. Any active registration will be preserved.";
                        break;
                    default:
                        Forget(footprint.Id);
                        message = code == 1602 ? "Uninstall canceled." : $"The uninstaller exited with code {code}.";
                        break;
                }
                progress.Report($"{program.Name} · {message}");
            }
            catch (Exception ex) when (InstalledProgramCatalog.IsOperationError(ex))
            {
                string message = ex is Win32Exception { NativeErrorCode: 1223 } ? "Uninstall canceled." : ex.Message;
                progress.Report($"{program.Name} · {message}");
            }
        }
        if (stop.IsCancellationRequested)
            progress.Report("Queue stopped. Review leftovers from the programs that finished.");
    }

    private static async Task<int> RunUninstallerAsync(InstalledProgram program)
    {
        if (program.PackageName is { } package)
        {
            if (!InstalledProgramCatalog.SafePackageName(package))
                throw new InvalidOperationException("Windows returned an invalid package identifier.");
            (int code, _, string error) = await InstalledProgramCatalog.RunPowerShellAsync($"Remove-AppxPackage -Package '{package}'");
            if (code != 0 && error.Length != 0)
                throw new InvalidOperationException(error);
            return code;
        }

        ProcessStartInfo start = BuildDesktopStart(program);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the registered uninstaller.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    internal static ProcessStartInfo BuildDesktopStart(InstalledProgram program)
    {
        if (program.ProductCode is Guid code)
        {
            var msi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = true };
            msi.ArgumentList.Add("/x");
            msi.ArgumentList.Add(code.ToString("B"));
            msi.ArgumentList.Add("/passive");
            msi.ArgumentList.Add("/norestart");
            return msi;
        }

        var registered = InstalledProgramCatalog.Executable(program.UninstallCommand);
        if (registered is null || ProgramLeftoverScanner.LocalPath(registered.Value.File) is not { } executable
            || !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(executable))
            throw new FileNotFoundException("The registered uninstaller is missing or does not specify a local executable.");

        return new ProcessStartInfo(executable, registered.Value.Arguments)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
    }

    public async Task<LeftoverReview> ReviewAsync()
    {
        using var operation = Lock();
        return await ReviewCoreAsync();
    }

    private async Task<LeftoverReview> ReviewCoreAsync()
    {
        var items = new List<ProgramLeftover>();
        var messages = new List<string>();
        string[] files = Directory.GetFiles(_state, "*.json");
        if (files.Length == 0)
            return new([], []);

        ProgramInventory inventory = await InstalledProgramCatalog.ReadAsync();
        foreach (string file in files)
        {
            try
            {
                RemovalFootprint footprint = JsonSerializer.Deserialize<RemovalFootprint>(File.ReadAllBytes(file))
                    ?? throw new IOException("The saved program record is empty.");
                if (WaitReason(footprint, inventory) is { } reason)
                {
                    messages.Add($"{footprint.Name} · {reason}");
                    continue;
                }
                ProgramLeftover[] found = ProgramLeftoverScanner.Find(footprint, inventory.Programs);
                if (found.Length == 0)
                {
                    messages.Add($"{footprint.Name} · No application-owned leftovers found.");
                    File.Delete(file);
                }
                items.AddRange(found);
            }
            catch (Exception ex) when (InstalledProgramCatalog.IsOperationError(ex))
            {
                messages.Add($"Could not scan a saved removal: {ex.Message}");
            }
        }
        return new(items.DistinctBy(item => (item.Kind, item.Location), LeftoverLocationComparer.Instance).ToArray(), messages.ToArray());
    }

    public async Task RemoveLeftoversAsync(ProgramLeftover[] selected, IProgress<string> progress)
    {
        using var operation = Lock();
        LeftoverReview current = await ReviewCoreAsync();
        var available = current.Items.ToHashSet(ProgramLeftoverComparer.Instance);
        var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ProgramLeftover target in selected)
        {
            try
            {
                if (!available.Contains(target))
                    throw new InvalidOperationException("The item changed or the program is registered again. Review the remaining items.");
                if (target.Program.Registration is { } registration && InstalledProgramCatalog.ReadRegistration(registration) is not null)
                    throw new InvalidOperationException("Windows lists the program again. The leftover was preserved.");
                ProgramLeftoverScanner.Remove(target);
                completed.Add(target.Program.Id);
                progress.Report($"Removed {target.Location}");
            }
            catch (Exception ex) when (InstalledProgramCatalog.IsOperationError(ex))
            {
                failed.Add(target.Program.Id);
                progress.Report($"{target.Location} · {ex.Message}");
            }
        }

        foreach (string id in completed.Except(failed))
        {
            if (current.Items.Where(item => item.Program.Id == id).All(item => selected.Contains(item, ProgramLeftoverComparer.Instance)))
                Forget(id);
        }
    }

    private static string? WaitReason(RemovalFootprint footprint, ProgramInventory inventory)
    {
        DateTime boot = DateTime.UtcNow.AddMilliseconds(-Environment.TickCount64);
        if (footprint.RestartRequiredSince is { } restart && boot <= restart)
            return "Restart Windows before cleaning leftovers.";
        if (footprint.PackageFamily is not null && inventory.StoreError is not null)
            return "The Microsoft Store inventory is unavailable.";
        if (footprint.Registration is { } registration && InstalledProgramCatalog.ReadRegistration(registration) is not null
            || inventory.Programs.Any(program => program.Id.Equals(footprint.Id, StringComparison.OrdinalIgnoreCase)
                || program.Name.Equals(footprint.Name, StringComparison.OrdinalIgnoreCase)
                && program.Publisher.Equals(footprint.Publisher, StringComparison.OrdinalIgnoreCase)))
            return "Windows still lists the program. Finish its uninstaller, then review again.";
        return null;
    }

    private FileStream Lock()
    {
        Directory.CreateDirectory(_state);
        return new FileStream(Path.Combine(_state, "operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private void Save(RemovalFootprint footprint)
    {
        string path = GetRecordPath(footprint.Id);
        string temporary = path + ".tmp";
        using (FileStream output = File.Create(temporary))
        {
            JsonSerializer.Serialize(output, footprint);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private void Forget(string id) => File.Delete(GetRecordPath(id));

    private string GetRecordPath(string id) => Path.Combine(_state, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))) + ".json");

    private sealed class LeftoverLocationComparer : IEqualityComparer<(string Kind, string Location)>
    {
        public static LeftoverLocationComparer Instance { get; } = new();
        public bool Equals((string Kind, string Location) left, (string Kind, string Location) right) =>
            left.Kind == right.Kind && StringComparer.OrdinalIgnoreCase.Equals(left.Location, right.Location);
        public int GetHashCode((string Kind, string Location) item) => HashCode.Combine(item.Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(item.Location));
    }

    private sealed class ProgramLeftoverComparer : IEqualityComparer<ProgramLeftover>
    {
        public static ProgramLeftoverComparer Instance { get; } = new();
        public bool Equals(ProgramLeftover? left, ProgramLeftover? right) => left is not null && right is not null
            && left.Kind == right.Kind && left.Location == right.Location && left.Program.Id == right.Program.Id && left.Registry == right.Registry;
        public int GetHashCode(ProgramLeftover item) => HashCode.Combine(item.Kind, item.Location, item.Program.Id, item.Registry);
    }
}
