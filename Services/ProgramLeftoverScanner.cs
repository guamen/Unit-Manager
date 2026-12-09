using System.Runtime.InteropServices;
using FileViewer.Models;
using Microsoft.Win32;

namespace FileViewer.Services;

internal static class ProgramLeftoverScanner
{
    private static readonly HashSet<string> SharedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Application Data", "AppData", "Cache", "Classes", "Clients", "Common Files", "Config", "Data", "Default",
        "Desktop", "Documents", "Downloads", "Install", "Installer", "Local", "LocalLow", "Logs", "Microsoft", "ODBC",
        "Package Cache", "Packages", "Policies", "Program Files", "Program Files (x86)", "ProgramData", "Programs",
        "Public", "RegisteredApplications", "Roaming", "Shared", "Software", "System", "System32", "Temp", "Users",
        "Windows", "WindowsApps", "WOW6432Node"
    };

    private static readonly Environment.SpecialFolder[] DataFolders = [Environment.SpecialFolder.LocalApplicationData,
        Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData];

    private static readonly Environment.SpecialFolder[] ShortcutFolders = [Environment.SpecialFolder.DesktopDirectory,
        Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms,
        Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup];

    private const string ExplorerRegistration = @"SOFTWARE\Microsoft\Windows\CurrentVersion";

    public static RemovalFootprint Capture(InstalledProgram program, InstalledProgram[] inventory)
    {
        string? icon = IconFolder(program);
        string? installation = new[] { LocalPath(program.InstallLocation), icon }.FirstOrDefault(folder => folder is not null
            && ProductFolderName(Path.GetFileName(folder), program) && IsRemovablePath(folder) && !IsUsed(folder, inventory, program.Id));
        string[] aliases = ProductAliases(program).Concat(installation is null ? [] : [Path.GetFileName(installation)])
            .Where(IsAlias).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(program.Id, program.Name, program.Publisher, aliases, installation, program.Registration, program.PackageFamily);
    }

    private static IEnumerable<string> ProductAliases(InstalledProgram program)
    {
        yield return program.Name;
        if (program.Version.Length > 0 && program.Name.EndsWith(" " + program.Version, StringComparison.OrdinalIgnoreCase))
            yield return program.Name[..^(program.Version.Length + 1)];
    }

    private static bool ProductFolderName(string name, InstalledProgram program) => IsAlias(name)
        && !name.Equals(program.Publisher, StringComparison.OrdinalIgnoreCase)
        && (ProductAliases(program).Contains(name, StringComparer.OrdinalIgnoreCase)
            || program.Name.StartsWith(name + " (", StringComparison.OrdinalIgnoreCase));

    private static bool IsAlias(string name) => name.Length >= 3 && !SharedNames.Contains(name)
        && !Guid.TryParse(name, out _) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !name.EndsWith(' ') && !name.EndsWith('.');

    public static ProgramLeftover[] Find(RemovalFootprint footprint, InstalledProgram[] inventory)
    {
        var items = new List<ProgramLeftover>();
        if (footprint.PackageFamily is { } family)
        {
            if (InstalledProgramCatalog.SafePackageName(family))
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (root.Length != 0)
                    AddDirectory(items, footprint, Path.Combine(root, "Packages", family), "Store app data", inventory);
            }
            return items.ToArray();
        }

        if (footprint.InstallFolder is { } folder && IsUsed(folder, inventory))
            footprint = footprint with { InstallFolder = null };
        string[] aliases = footprint.Aliases.Where(alias => IsAlias(alias) && !inventory.Any(program => ProductAliases(program)
            .Contains(alias, StringComparer.OrdinalIgnoreCase) || IsPublisherName(alias, program.Publisher))).ToArray();
        string? publisher = IsAlias(footprint.Publisher) ? footprint.Publisher : null;
        if (footprint.InstallFolder is { } install)
            AddDirectory(items, footprint, install, "Installation folder", inventory);

        IEnumerable<string> roots = DataFolders.Where(special => special != Environment.SpecialFolder.CommonApplicationData
            || footprint.Registration?.Hive == RegistryHive.LocalMachine).Select(special => Environment.GetFolderPath(special));
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length != 0)
            roots = roots.Append(Path.Combine(profile, "AppData", "LocalLow"));
        foreach (string root in roots)
        {
            if (root.Length == 0)
                continue;
            foreach (string alias in aliases)
            {
                AddDirectory(items, footprint, Path.Combine(root, alias), "App data and logs", inventory);
                if (publisher is not null)
                    AddDirectory(items, footprint, Path.Combine(root, publisher, alias), "App data and logs", inventory);
            }
        }
        foreach (string alias in aliases)
            AddFile(items, footprint, Path.Combine(Path.GetTempPath(), alias + ".log"), "Application log");

        FindRegistry(items, footprint, aliases, publisher);
        if (footprint.InstallFolder is not null && aliases.Length > 0)
            FindShortcuts(items, footprint, aliases);

        string[] directories = items.Where(item => item.FileSystemPath is not null && Directory.Exists(item.FileSystemPath))
            .Select(item => item.FileSystemPath!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return items.Where(item => item.FileSystemPath is not { } path || !directories.Any(directory =>
                !directory.Equals(path, StringComparison.OrdinalIgnoreCase) && Contains(directory, path)))
            .DistinctBy(item => item.Location, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void FindRegistry(List<ProgramLeftover> items, RemovalFootprint program, string[] aliases, string? publisher)
    {
        var locations = new List<(RegistryHive Hive, RegistryView View)> { (RegistryHive.CurrentUser, InstalledProgramCatalog.NativeView) };
        if (program.Registration?.Hive == RegistryHive.LocalMachine)
        {
            locations.Add((RegistryHive.LocalMachine, InstalledProgramCatalog.NativeView));
            if (Environment.Is64BitOperatingSystem)
                locations.Add((RegistryHive.LocalMachine, RegistryView.Registry32));
        }
        foreach (var location in locations)
        {
            using var root = RegistryKey.OpenBaseKey(location.Hive, location.View);
            if (program.Registration is { } registration && registration.Hive == location.Hive && registration.View == location.View)
            {
                string path = $@"{InstalledProgramCatalog.UninstallKey}\{registration.KeyName}";
                using RegistryKey? key = root.OpenSubKey(path);
                if (key is { ValueCount: 0, SubKeyCount: 0 })
                    Add("Empty uninstall key", path);
            }
            foreach (string alias in aliases)
            {
                if (!IsPublisherName(alias, program.Publisher) || alias.Equals(program.Name, StringComparison.OrdinalIgnoreCase)
                    && !alias.Equals(program.Publisher, StringComparison.OrdinalIgnoreCase))
                    AddKey($@"SOFTWARE\{alias}");
                if (publisher is not null && !publisher.Equals(alias, StringComparison.OrdinalIgnoreCase))
                    AddKey($@"SOFTWARE\{publisher}\{alias}");
            }

            if (program.InstallFolder is not null)
            {
                foreach (string subKey in new[] { "Run", "RunOnce" })
                {
                    string path = $@"{ExplorerRegistration}\{subKey}";
                    using RegistryKey? startup = root.OpenSubKey(path);
                    foreach (string name in startup?.GetValueNames() ?? [])
                    {
                        if (GetRawString(startup!, name) is { } command && PointsIntoFolder(command, program.InstallFolder))
                            Add("Startup entry", path, name, command);
                    }
                }
                string appPaths = $@"{ExplorerRegistration}\App Paths";
                using RegistryKey? paths = root.OpenSubKey(appPaths);
                foreach (string name in paths?.GetSubKeyNames() ?? [])
                {
                    using RegistryKey? key = paths!.OpenSubKey(name);
                    if (key is not null && GetRawString(key, null) is { } command && PointsIntoFolder(command, program.InstallFolder))
                        Add("App Paths entry", $@"{appPaths}\{name}", null, command);
                }
            }

            void AddKey(string path)
            {
                using RegistryKey? key = root.OpenSubKey(path);
                if (key is not null)
                    Add("Registry key", path);
            }

            void Add(string kind, string path, string? value = null, string? expected = null)
            {
                string target = $@"{root.Name}\{path}" + (value is null ? string.Empty : $" → {value}");
                // HKLM\SOFTWARE can expose different keys in the 32-bit and 64-bit views.
                if (location.Hive == RegistryHive.LocalMachine && Environment.Is64BitOperatingSystem)
                    target += location.View == RegistryView.Registry32 ? " (32-bit)" : " (64-bit)";
                items.Add(new(program, kind, target, Registry: new(location.Hive, location.View, path, value, expected)));
            }
        }
    }

    private static void FindShortcuts(List<ProgramLeftover> items, RemovalFootprint program, string[] aliases)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
            return;
        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell is null)
                return;
            var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint };
            var folders = program.Registration?.Hive == RegistryHive.LocalMachine ? ShortcutFolders :
                [Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.Programs, Environment.SpecialFolder.Startup];
            foreach (string folder in folders.Select(special => Environment.GetFolderPath(special)).Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (string file in Directory.EnumerateFiles(folder, "*.lnk", options))
                {
                    if (!aliases.Contains(Path.GetFileNameWithoutExtension(file), StringComparer.OrdinalIgnoreCase) || !SafeExistingPath(file))
                        continue;
                    object? shortcut = null;
                    try
                    {
                        shortcut = ((dynamic)shell).CreateShortcut(file);
                        string target = ((dynamic)shortcut).TargetPath;
                        if (LocalPath(target) is { } executable && Contains(program.InstallFolder!, executable))
                            AddFile(items, program, file, "Shortcut");
                    }
                    catch (COMException) { }
                    finally
                    {
                        if (shortcut is not null && Marshal.IsComObject(shortcut))
                            Marshal.FinalReleaseComObject(shortcut);
                    }
                }
            }
        }
        catch (COMException) { }
        finally
        {
            if (shell is not null && Marshal.IsComObject(shell))
                Marshal.FinalReleaseComObject(shell);
        }
    }

    private static bool PointsIntoFolder(string command, string folder) =>
        InstalledProgramCatalog.Executable(command) is { } parsed && LocalPath(parsed.File) is { } path && Contains(folder, path);

    private static bool IsPublisherName(string alias, string publisher) => publisher.Equals(alias, StringComparison.OrdinalIgnoreCase)
        || publisher.Length > alias.Length && publisher.StartsWith(alias, StringComparison.OrdinalIgnoreCase)
            && publisher[alias.Length] is ' ' or ',' or '.';

    private static string? GetRawString(RegistryKey key, string? name) =>
        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

    private static void AddDirectory(List<ProgramLeftover> items, RemovalFootprint program, string folder, string kind, InstalledProgram[] inventory)
    {
        if (IsRemovablePath(folder) && Directory.Exists(folder) && SafeExistingPath(folder) && !IsUsed(folder, inventory))
            items.Add(new(program, kind, folder, FileSystemPath: folder));
    }

    private static void AddFile(List<ProgramLeftover> items, RemovalFootprint program, string file, string kind)
    {
        if (IsRemovablePath(file) && File.Exists(file) && SafeExistingPath(file))
            items.Add(new(program, kind, file, FileSystemPath: file));
    }

    private static bool IsUsed(string folder, InstalledProgram[] inventory, string? except = null) => inventory.Any(program => program.Id != except
        && (OverlapsActiveFolder(folder, LocalPath(program.InstallLocation)) || OverlapsActiveFolder(folder, IconFolder(program))));

    private static bool OverlapsActiveFolder(string target, string? inUse) => inUse is not null && IsRemovablePath(inUse)
        && (Contains(target, inUse) || Contains(inUse, target));

    private static string? IconFolder(InstalledProgram program) => InstalledProgramCatalog.Executable(program.DisplayIcon) is { } icon
        && LocalPath(icon.File) is { } exe ? Path.GetDirectoryName(exe) : null;

    internal static string? LocalPath(string value)
    {
        string path = Environment.ExpandEnvironmentVariables(value).Trim().Trim('"').Replace('/', '\\');
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.AsSpan(3).Contains(':'))
            return null;
        try
        {
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(part => part.EndsWith('.') || part.EndsWith(' ')) ? null : path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static bool Contains(string parent, string path) => string.Equals(parent, path, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool IsRemovablePath(string path) => LocalPath(path) is { } full && full.Length > 3
        && !SharedNames.Contains(Path.GetFileName(full))
        && !Contains(Environment.GetFolderPath(Environment.SpecialFolder.Windows), full)
        && !Contains(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps"), full)
        && !Contains(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Package Cache"), full)
        && !Contains(full, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
        && !Contains(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), full)
        && !DataFolders.Concat(ShortcutFolders).Append(Environment.SpecialFolder.UserProfile).Any(special =>
            string.Equals(Environment.GetFolderPath(special), full, StringComparison.OrdinalIgnoreCase));

    private static bool SafeExistingPath(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return false;
        }
        return true;
    }

    public static void Remove(ProgramLeftover target)
    {
        if (target.FileSystemPath is { } path)
        {
            if (!IsRemovablePath(path) || !SafeExistingPath(path))
                throw new InvalidOperationException("The path is protected or now contains a filesystem link.");
            if (target.Kind is "Application log" or "Shortcut")
                File.Delete(path);
            else
                Directory.Delete(path, recursive: true);
            return;
        }
        if (target.Registry is not { } registry)
            throw new InvalidOperationException("The selected item has no removal target.");
        using var root = RegistryKey.OpenBaseKey(registry.Hive, registry.View);
        using (RegistryKey? key = root.OpenSubKey(registry.KeyPath, writable: registry.ValueName is not null))
        {
            if (key is null || registry.ExpectedValue is { } expected && GetRawString(key, registry.ValueName) != expected)
                throw new InvalidOperationException("The registry entry changed after it was reviewed.");
            if (target.Kind == "Empty uninstall key" && (key.ValueCount != 0 || key.SubKeyCount != 0))
                throw new InvalidOperationException("The uninstall key is no longer empty.");
            if (registry.ValueName is { } value)
            {
                key.DeleteValue(value, throwOnMissingValue: true);
                return;
            }
        }
        root.DeleteSubKeyTree(registry.KeyPath, throwOnMissingSubKey: true);
    }
}
