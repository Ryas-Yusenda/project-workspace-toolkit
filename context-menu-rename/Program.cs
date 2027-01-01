using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

internal static class Program
{
    private const string RegistryKeyPath =
        @"Software\Classes\Directory\Background\shell\rename_case";

    private static readonly string[] Styles =
    [
        "camel", "pascal", "snake", "constant", "kebab",
        "dot", "sentence", "title", "lower", "upper"
    ];

    private static readonly string[] StyleLabels =
    [
        "camelCase", "PascalCase", "snake_case", "CONSTANT_CASE", "kebab-case",
        "dot.case", "sentence case", "Title Case", "lower case", "UPPER CASE"
    ];

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                ToggleContextMenu();
                return 0;
            }

            var options = ParseArguments(args);
            RenameEntries(options);
            return 0;
        }
        catch (Exception exception)
        {
            ShowError(exception, "Context Menu Rename - Error");
            return 1;
        }
    }

    private static void ToggleContextMenu()
    {
        bool installed;
        using (var existingKey = Registry.CurrentUser.OpenSubKey(RegistryKeyPath))
        {
            installed = existingKey is not null;
        }

        if (installed)
        {
            Registry.CurrentUser.DeleteSubKeyTree(RegistryKeyPath, throwOnMissingSubKey: true);
            Log("Explorer context menu uninstalled.");
            return;
        }

        InstallContextMenu();
        Log("Explorer context menu installed.");
    }

    private static void InstallContextMenu()
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Could not determine the executable path.");
        var icon = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "imageres.dll") + ",109";

        using var root = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, writable: true)
            ?? throw new InvalidOperationException("Could not create the context menu registry key.");
        root.SetValue("SubCommands", string.Empty, RegistryValueKind.String);
        root.SetValue("MUIVerb", "Rename Case", RegistryValueKind.String);
        root.SetValue("Icon", icon, RegistryValueKind.String);

        using var shell = root.CreateSubKey("shell", writable: true)
            ?? throw new InvalidOperationException("Could not create context menu commands.");

        for (var index = 0; index < Styles.Length; index++)
        {
            var commandKey = $"Z{index + 2:000}CMD";
            using var item = shell.CreateSubKey(commandKey, writable: true)
                ?? throw new InvalidOperationException($"Could not create the {StyleLabels[index]} command.");
            item.SetValue("MUIVerb", StyleLabels[index], RegistryValueKind.String);
            item.SetValue("Icon", icon, RegistryValueKind.String);

            using var command = item.CreateSubKey("command", writable: true)
                ?? throw new InvalidOperationException($"Could not register the {StyleLabels[index]} command.");
            command.SetValue(
                string.Empty,
                $"\"{executable}\" --{Styles[index]} --path \"%V\"",
                RegistryValueKind.String);
        }
    }

    private static RenameOptions ParseArguments(string[] args)
    {
        var recursive = false;
        var filesOnly = false;
        var directoriesOnly = false;
        string? root = null;
        var selectedStyles = new List<string>();

        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            switch (argument.ToLowerInvariant())
            {
                case "--recursive":
                case "-recursive":
                    recursive = true;
                    break;
                case "--files":
                case "-files":
                    filesOnly = true;
                    break;
                case "--dirs":
                case "-dirs":
                    directoriesOnly = true;
                    break;
                case "--path":
                    if (++index >= args.Length)
                    {
                        throw new ArgumentException("--path requires a directory.");
                    }
                    root = args[index];
                    break;
                default:
                    var style = argument.TrimStart('-').ToLowerInvariant();
                    if (!Styles.Contains(style, StringComparer.Ordinal))
                    {
                        throw new ArgumentException(
                            $"Unknown argument: {argument}{Environment.NewLine}Select exactly one style: --camel, --pascal, --snake, --constant, --kebab, --dot, --sentence, --title, --lower, or --upper.");
                    }
                    selectedStyles.Add(style);
                    break;
            }
        }

        if (selectedStyles.Count != 1)
        {
            throw new ArgumentException(
                "Select exactly one style: --camel, --pascal, --snake, --constant, --kebab, --dot, --sentence, --title, --lower, or --upper.");
        }

        return new RenameOptions(
            recursive,
            filesOnly,
            directoriesOnly,
            selectedStyles[0],
            root);
    }

    private static void RenameEntries(RenameOptions options)
    {
        var root = Path.GetFullPath(options.Root ?? Environment.CurrentDirectory);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"Path not found: {root}");
        }

        Log($"Rename root: {root}");
        var paths = GatherPaths(root, options.Recursive);
        if (options.Recursive)
        {
            paths = paths
                .OrderByDescending(GetDepth)
                .ThenByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else
        {
            paths = paths
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        foreach (var path in paths)
        {
            var attributes = File.GetAttributes(path);
            var name = Path.GetFileName(path);
            if (name.StartsWith(".", StringComparison.Ordinal)
                || (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                continue;
            }

            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if ((options.FilesOnly && isDirectory) || (options.DirectoriesOnly && !isDirectory))
            {
                continue;
            }
            RenamePath(path, options.Style, isDirectory);
        }
    }

    private static List<string> GatherPaths(string root, bool recursive)
    {
        var paths = new List<string>();
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var attributes = File.GetAttributes(path);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if (recursive
                && isDirectory
                && (attributes & FileAttributes.ReparsePoint) == 0)
            {
                paths.AddRange(GatherPaths(path, recursive: true));
            }
            paths.Add(path);
        }
        return paths;
    }

    private static void RenamePath(string path, string style, bool isDirectory)
    {
        var originalName = Path.GetFileName(path);
        var stem = isDirectory ? originalName : Path.GetFileNameWithoutExtension(originalName);
        var extension = isDirectory ? string.Empty : Path.GetExtension(originalName);
        var newName = ConvertName(GetWords(stem), style) + extension;
        if (newName == originalName)
        {
            return;
        }

        var parent = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"Could not determine the parent of {path}.");
        var destination = Path.Combine(parent, newName);
        if (EntryExists(destination))
        {
            if (string.Equals(newName, originalName, StringComparison.OrdinalIgnoreCase))
            {
                var temporary = Path.Combine(parent, $"__rename_temp__{originalName}_{Guid.NewGuid():N}");
                MoveEntry(path, temporary, isDirectory);
                try
                {
                    MoveEntry(temporary, destination, isDirectory);
                }
                catch (Exception moveException)
                {
                    try
                    {
                        MoveEntry(temporary, path, isDirectory);
                    }
                    catch (Exception rollbackException)
                    {
                        throw new AggregateException(
                            $"Rename failed and the original name could not be restored: {rollbackException.Message}",
                            moveException,
                            rollbackException);
                    }
                    throw;
                }
                Log($"{originalName} -> {newName}");
                return;
            }

            Log($"[SKIP] {originalName} -> {newName} (already exists)");
            return;
        }

        MoveEntry(path, destination, isDirectory);
        Log($"{originalName} -> {newName}");
    }

    private static string[] GetWords(string name)
    {
        var normalized = Regex.Replace(name, @"[_\-]+", " ");
        normalized = Regex.Replace(normalized, @"([a-z0-9])([A-Z])", "$1 $2");
        return Regex.Matches(normalized, @"[A-Za-z0-9]+")
            .Select(match => match.Value.ToLowerInvariant())
            .ToArray();
    }

    private static string ConvertName(string[] words, string style)
    {
        if (words.Length == 0)
        {
            return string.Empty;
        }

        var titleInfo = CultureInfo.CurrentCulture.TextInfo;
        return style switch
        {
            "camel" => words[0] + string.Concat(words.Skip(1).Select(titleInfo.ToTitleCase)),
            "pascal" => string.Concat(words.Select(titleInfo.ToTitleCase)),
            "snake" => string.Join('_', words),
            "constant" => string.Join('_', words).ToUpperInvariant(),
            "kebab" => string.Join('-', words),
            "dot" => string.Join('.', words),
            "sentence" or "lower" => string.Join(' ', words),
            "title" => string.Join(' ', words.Select(titleInfo.ToTitleCase)),
            "upper" => string.Join(' ', words).ToUpperInvariant(),
            _ => throw new ArgumentOutOfRangeException(nameof(style), style, "Unknown naming style.")
        };
    }

    private static int GetDepth(string path) =>
        path.Count(character =>
            character == Path.DirectorySeparatorChar || character == Path.AltDirectorySeparatorChar);

    private static bool EntryExists(string path) => File.Exists(path) || Directory.Exists(path);

    private static void MoveEntry(string source, string destination, bool isDirectory)
    {
        if (isDirectory)
        {
            Directory.Move(source, destination);
        }
        else
        {
            File.Move(source, destination);
        }
    }

    private static void Log(string message)
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ProjectWorkspaceToolkit",
            "Logs");
        Directory.CreateDirectory(directory);
        File.AppendAllText(
            Path.Combine(directory, "plugin-rename-file-folder.log"),
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}",
            new UTF8Encoding(false));
    }

    private static void ShowError(Exception exception, string caption)
    {
        var message = exception.Message;
        try
        {
            Log($"ERROR: {exception}");
        }
        catch (Exception logException)
        {
            message += $"{Environment.NewLine}{Environment.NewLine}Logging also failed: {logException.Message}";
        }
        _ = MessageBoxW(IntPtr.Zero, message, caption, 0x10);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBoxW(IntPtr window, string text, string caption, uint type);

    private sealed record RenameOptions(
        bool Recursive,
        bool FilesOnly,
        bool DirectoriesOnly,
        string Style,
        string? Root);
}
