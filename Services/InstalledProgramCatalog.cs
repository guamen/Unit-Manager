using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FileViewer.Models;
using Microsoft.Win32;

namespace FileViewer.Services;

internal sealed record ProgramInventory(InstalledProgram[] Programs, string? StoreError);

internal static partial class InstalledProgramCatalog
{
    internal const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    internal static RegistryView NativeView => Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32;

    public static bool IsAdministrator()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static async Task<ProgramInventory> ReadAsync()
    {
        var programs = ReadDesktop();
        string? storeError = null;
        try
        {
            programs.AddRange(await ReadStoreAsync());
        }
        catch (Exception ex) when (IsOperationError(ex))
        {
            storeError = ex.Message;
        }
        return new(programs.OrderBy(program => program.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(), storeError);
    }

    private static List<InstalledProgram> ReadDesktop()
    {
        var programs = new List<InstalledProgram>();
        (RegistryHive Hive, RegistryView View)[] locations = Environment.Is64BitOperatingSystem
            ? [(RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, NativeView)]
            : [(RegistryHive.LocalMachine, NativeView), (RegistryHive.CurrentUser, NativeView)];
        foreach (var location in locations)
        {
            using var registry = RegistryKey.OpenBaseKey(location.Hive, location.View);
            using RegistryKey? uninstall = registry.OpenSubKey(UninstallKey);
            if (uninstall is null)
                continue;
            foreach (string name in uninstall.GetSubKeyNames())
            {
                using RegistryKey? key = uninstall.OpenSubKey(name);
                if (key is not null && ReadEntry(new(location.Hive, location.View, name), key) is { } program)
                    programs.Add(program);
            }
        }
        return programs;
    }

    internal static InstalledProgram? ReadRegistration(ProgramRegistration registration)
    {
        using var registry = RegistryKey.OpenBaseKey(registration.Hive, registration.View);
        using RegistryKey? key = registry.OpenSubKey($@"{UninstallKey}\{registration.KeyName}");
        return key is null ? null : ReadEntry(registration, key);
    }

    private static InstalledProgram? ReadEntry(ProgramRegistration registration, RegistryKey key)
    {
        string name = ReadString(key, "DisplayName");
        if (name.Length == 0)
            return null;
        string publisher = ReadString(key, "Publisher");
        string command = ReadString(key, "UninstallString");
        if (command.Length == 0)
            command = ReadString(key, "QuietUninstallString");
        Guid? code = null;
        if (key.GetValue("WindowsInstaller") is 1 || Executable(command)?.File is { } executable
            && Path.GetFileName(executable).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (Guid.TryParse(registration.KeyName, out Guid keyCode))
                code = keyCode;
            else if (Guid.TryParse(ProductCodePattern().Match(command).Value, out Guid commandCode))
                code = commandCode;
        }
        bool protectedProgram = key.GetValue("SystemComponent") is 1 || key.GetValue("NoRemove") is 1
            || ReadString(key, "ParentKeyName").Length != 0 || ReadString(key, "ReleaseType").Length != 0
            || name.Equals("Unit Manager", StringComparison.OrdinalIgnoreCase);
        string id = $"{registration.Hive}:{registration.View}:{registration.KeyName}";
        return new(id, name, ReadString(key, "DisplayVersion"), publisher, ReadString(key, "InstallLocation"), ReadString(key, "DisplayIcon"),
            command, code, registration, null, null, protectedProgram);
    }

    private static string ReadString(RegistryKey key, string value) => (key.GetValue(value) as string ?? string.Empty).Trim();

    private static async Task<IEnumerable<InstalledProgram>> ReadStoreAsync()
    {
        const string script = """
            $packages = @(Get-AppxPackage -PackageTypeFilter Main,Bundle | Group-Object PackageFamilyName | ForEach-Object {
                $_.Group | Sort-Object IsBundle -Descending | Select-Object -First 1
            })
            $titles = @{}
            if (Get-Command Get-StartApps -ErrorAction Ignore) {
                Get-StartApps | ForEach-Object { $titles[($_.AppID -split '!', 2)[0]] = $_.Name }
            }
            ConvertTo-Json -Compress -InputObject @($packages | ForEach-Object {
                $title = $titles[$_.PackageFamilyName]
                if (-not $title) { $title = $_.Name }
                [PSCustomObject]@{ Name = $title; FullName = $_.PackageFullName; Family = $_.PackageFamilyName;
                    Version = $_.Version.ToString(); Publisher = $_.Publisher; Protected = [bool]($_.NonRemovable -or $_.IsFramework -or $_.IsResourcePackage -or $_.Name -eq 'Microsoft.WindowsStore') }
            })
            """;
        (int code, string output, string error) = await RunPowerShellAsync(script);
        if (code != 0)
            throw new InvalidOperationException(error.Length == 0 ? $"Microsoft Store inventory exited with code {code}." : error);
        StoreEntry[] entries = JsonSerializer.Deserialize<StoreEntry[]>(output) ?? [];
        return entries.Where(entry => SafePackageName(entry.Family) && SafePackageName(entry.FullName))
            .Select(entry => new InstalledProgram("Store:" + entry.Family, entry.Name, entry.Version, entry.Publisher, string.Empty,
                string.Empty, string.Empty, null, null, entry.FullName, entry.Family, entry.Protected));
    }

    internal static bool SafePackageName(string value) => value.Length is > 0 and < 260
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    internal static async Task<(int Code, string Output, string Error)> RunPowerShellAsync(string script)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("$ErrorActionPreference = 'Stop'; [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); " + script);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, (await output).Trim(), (await error).Trim());
    }

    internal static (string File, string Arguments)? Executable(string command)
    {
        string value = Environment.ExpandEnvironmentVariables(command).Trim();
        if (value.StartsWith('"'))
        {
            int end = value.IndexOf('"', 1);
            return end > 1 ? (value[1..end], value[(end + 1)..].TrimStart()) : null;
        }
        Match match = ExecutableEnd().Match(value);
        if (match.Success)
            return (value[..(match.Index + match.Length)], value[(match.Index + match.Length)..].TrimStart());
        if (value.Equals("msiexec", StringComparison.OrdinalIgnoreCase) || value.StartsWith("msiexec ", StringComparison.OrdinalIgnoreCase))
            return ("msiexec.exe", value[7..].TrimStart());
        return null;
    }

    internal static bool IsOperationError(Exception error) => error is IOException or UnauthorizedAccessException or SecurityException
        or Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException or JsonException;

    [GeneratedRegex(@"\.exe(?=\s|,|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExecutableEnd();

    [GeneratedRegex(@"\{[A-Fa-f0-9-]{36}\}")]
    private static partial Regex ProductCodePattern();

    private sealed record StoreEntry(string Name, string FullName, string Family, string Version, string Publisher, bool Protected);
}
