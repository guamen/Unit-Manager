namespace FileViewer.Models;

internal sealed record CopyServer(string Protocol, string Host, int Port, string User)
{
    internal bool IsSftp => Protocol == "sftp";
    internal string Address => new UriBuilder(Protocol, Host, Port).Uri.GetLeftPart(UriPartial.Authority);
}

internal sealed record CopyLocation(CopyServer? Server, string Path)
{
    public static CopyLocation Local(string path) => new(null, System.IO.Path.GetFullPath(path));

    public static CopyLocation Parse(string text)
    {
        string value = text.Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            if (!System.IO.Path.IsPathFullyQualified(value) || value.StartsWith(@"\\.\", StringComparison.Ordinal)
                || value.StartsWith(@"\\?\", StringComparison.Ordinal))
                throw new ArgumentException("Enter an absolute Windows path or an ftp://, ftps://, or sftp:// URL.");
            string path = System.IO.Path.GetFullPath(value);
            string root = System.IO.Path.GetPathRoot(path) ?? string.Empty;
            foreach (string segment in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
                ValidateName(segment, windows: true);
            return new(null, path);
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host)
            || uri.Scheme is not ("ftp" or "ftps" or "sftp") || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Enter a valid FTP, FTPS, or SFTP URL. Encode characters such as # as %23.");

        string user = Uri.UnescapeDataString(uri.UserInfo);
        if (user.Contains(':') || user.Any(char.IsControl))
            throw new ArgumentException("Enter the password in the connection dialog, outside the URL.");
        string[] parts = Uri.UnescapeDataString(uri.AbsolutePath).Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
            ValidateName(part, windows: false);
        int port = uri.Port > 0 ? uri.Port : uri.Scheme == "sftp" ? 22 : 21;
        return new(new(uri.Scheme, uri.IdnHost, port, user), "/" + string.Join('/', parts));
    }

    internal CopyLocation? Parent
    {
        get
        {
            if (Server is null)
            {
                string? parent = System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(Path));
                return parent is null ? null : this with { Path = parent };
            }

            return Path == "/" ? null : this with { Path = Path[..Math.Max(1, Path.LastIndexOf('/'))] };
        }
    }

    internal string Name
    {
        get
        {
            if (Server is not null)
                return Path == "/" ? Server.Host.Replace(':', '-') : Path[(Path.LastIndexOf('/') + 1)..];

            string name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Path));
            if (name.Length != 0)
                return name;
            return Path.StartsWith(@"\\", StringComparison.Ordinal) ? Path.TrimEnd('\\').Split('\\')[^1] : $"Drive {Path[0]}";
        }
    }

    public CopyLocation Child(string name)
    {
        ValidateName(name, Server is null);
        return this with { Path = Server is null ? System.IO.Path.Combine(Path, name) : Path.TrimEnd('/') + "/" + name };
    }

    public CopyLocation Resolve(string relativePath)
    {
        CopyLocation result = this;
        foreach (string name in relativePath.Split('/'))
            result = result.Child(name);
        return result;
    }

    public bool Contains(CopyLocation other)
    {
        if (Server != other.Server)
            return false;

        char separator = Server is null ? '\\' : '/';
        StringComparison comparison = Server is null ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string parent = Path.TrimEnd(separator);
        string candidate = other.Path.TrimEnd(separator);
        return candidate.Equals(parent, comparison) || candidate.StartsWith(parent + separator, comparison);
    }

    public override string ToString()
    {
        if (Server is null)
            return Path;
        var uri = new UriBuilder(Server.Protocol, Server.Host, Server.Port)
        {
            UserName = Uri.EscapeDataString(Server.User),
            Path = string.Join('/', Path.Split('/').Select(Uri.EscapeDataString))
        };
        return uri.Uri.AbsoluteUri;
    }

    private static void ValidateName(string name, bool windows)
    {
        if (name is "" or "." or ".." || name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl))
            throw new ArgumentException($"Invalid path component: {name}");
        if (!windows)
            return;

        string device = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        bool reserved = device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal)
                || device.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(device[3]));
        if (reserved || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
            throw new ArgumentException($"Windows cannot use this file name: {name}");
    }
}

internal sealed record CopyArchive(string Name, int VolumeMiB, string WorkFolder);

internal sealed record FileCopyJob(Guid Id, CopyLocation[] Sources, CopyLocation Destination, CopyArchive? Archive);

internal sealed record CopyCredentials(string User, string Password, string Fingerprint, string KeyFile);
