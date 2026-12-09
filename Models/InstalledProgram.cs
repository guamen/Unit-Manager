using Microsoft.Win32;

namespace FileViewer.Models;

internal sealed record ProgramRegistration(RegistryHive Hive, RegistryView View, string KeyName);

internal sealed record InstalledProgram(string Id, string Name, string Version, string Publisher, string InstallLocation,
    string DisplayIcon, string UninstallCommand, Guid? ProductCode, ProgramRegistration? Registration,
    string? PackageName, string? PackageFamily, bool Protected)
{
    internal string Scope => PackageName is not null ? "Store / this user"
        : Registration?.Hive == RegistryHive.LocalMachine ? "All users" : "This user";
    internal bool CanUninstall => !Protected && (PackageName is not null || ProductCode is not null || UninstallCommand.Length != 0);
}

internal sealed record RemovalFootprint(string Id, string Name, string Publisher, string[] Aliases, string? InstallFolder,
    ProgramRegistration? Registration, string? PackageFamily, DateTime? RestartRequiredSince = null);

internal sealed record RegistryLeftover(RegistryHive Hive, RegistryView View, string KeyPath, string? ValueName = null,
    string? ExpectedValue = null);

internal sealed record ProgramLeftover(RemovalFootprint Program, string Kind, string Location,
    string? FileSystemPath = null, RegistryLeftover? Registry = null);
