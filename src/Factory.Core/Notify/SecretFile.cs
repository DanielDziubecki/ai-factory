namespace Factory.Core.Notify;

/// <summary>
/// A KEY=VALUE file holding secrets on the VPS (Langfuse keys, the ntfy topic). Refused when
/// anyone but its owner can read or write it, like SSH does with keys.
/// </summary>
public static class SecretFile
{
    /// <summary>The file's values, or null when the file doesn't exist.</summary>
    public static Dictionary<string, string>? Read(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            {
                throw new InvalidOperationException($"{path} is readable or writable by others; run: chmod 600 {path}");
            }
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (line.Length == 0 || line.StartsWith('#') || eq <= 0)
            {
                continue;
            }

            values[line[..eq].Trim()] = line[(eq + 1)..].Trim().Trim('"');
        }

        return values;
    }

    /// <summary>~/.config/factory/&lt;name&gt;, or the path in the environment variable when set.</summary>
    public static string PathFor(string fileName, string environmentVariable) =>
        Environment.GetEnvironmentVariable(environmentVariable)
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "factory", fileName);
}
