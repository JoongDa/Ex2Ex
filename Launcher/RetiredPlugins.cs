namespace Ex2Ex.Maintenance;

using System;
using System.Collections.Generic;
using System.IO;

internal static class RetiredPlugins
{
    private static readonly HashSet<string> Names = Load();

    internal static bool Contains(string name) => Names.Contains(name);

    private static HashSet<string> Load()
    {
        using var stream = typeof(RetiredPlugins).Assembly.GetManifestResourceStream("RetiredPlugins.txt")
            ?? throw new InvalidDataException("Missing retired plugin list");
        using var reader = new StreamReader(stream);
        return new(reader.ReadToEnd().Split(new[] { '\r', '\n' },
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
    }

#if EX2EX_LAUNCHER
    internal static void Clean(string install)
    {
        var root = new DirectoryInfo(Path.Combine(install, "Plugins"));
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        foreach (var name in Names)
        {
            try
            {
                var dir = new DirectoryInfo(Path.Combine(root.FullName, name));
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    File.Exists(Path.Combine(dir.FullName, "plugin.json"))) continue;
                // Never remove directories, dependencies, or user configuration.
                foreach (var suffix in new[] { ".dll", ".pdb", ".deps.json", ".runtimeconfig.json" })
                {
                    var file = new FileInfo(Path.Combine(dir.FullName, name + suffix));
                    if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)) file.Delete();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not clean retired plugin {name}: {ex.Message}");
            }
        }
    }
#endif
}
