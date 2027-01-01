using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

internal static class Program
{
    private const string LogFileName = "dev-clearner.log";

    private static int Main(string[] args)
    {
        try
        {
            var apply = ParseArguments(args);
            var executableDirectory = Path.GetDirectoryName(Environment.ProcessPath)
                ?? throw new InvalidOperationException("Could not determine the executable directory.");
            var settingsPath = Path.Combine(executableDirectory, "setting.json");
            var settings = LoadSettings(settingsPath);
            var target = ResolveTarget(settings.Target, Path.GetDirectoryName(settingsPath)!);

            if (!Directory.Exists(target))
                throw new DirectoryNotFoundException($"Target directory does not exist: {target}");

            var includes = settings.Include.Select(CompileGlob).ToArray();
            var excludes = settings.Exclude.Select(CompileGlob).ToArray();
            var plan = CreatePlan(target, includes, excludes);

            Log($"Mode: {(apply ? "APPLY" : "PREVIEW")}");
            Log($"Target: {target}");

            foreach (var directory in plan.Directories)
                Log($"{(apply ? "MOVE TO RECYCLE BIN" : "WOULD MOVE TO RECYCLE BIN")} DIRECTORY: {directory}");

            foreach (var file in plan.Files)
                Log($"{(apply ? "MOVE TO RECYCLE BIN" : "WOULD MOVE TO RECYCLE BIN")} FILE: {file}");

            foreach (var directory in plan.EmptyDirectories)
                Log($"{(apply ? "MOVE TO RECYCLE BIN" : "WOULD MOVE TO RECYCLE BIN")} EMPTY DIRECTORY: {directory}");

            if (apply)
            {
                // Delete matched directories as a single operation instead of deleting
                // every file inside them individually.
                foreach (var directory in plan.Directories)
                {
                    if (Directory.Exists(directory))
                    {
                        FileSystem.DeleteDirectory(
                            directory,
                            UIOption.OnlyErrorDialogs,
                            RecycleOption.SendToRecycleBin);
                    }
                }

                foreach (var file in plan.Files)
                {
                    if (File.Exists(file))
                    {
                        FileSystem.DeleteFile(
                            file,
                            UIOption.OnlyErrorDialogs,
                            RecycleOption.SendToRecycleBin);
                    }
                }

                foreach (var directory in plan.EmptyDirectories)
                {
                    if (Directory.Exists(directory))
                    {
                        FileSystem.DeleteDirectory(
                            directory,
                            UIOption.OnlyErrorDialogs,
                            RecycleOption.SendToRecycleBin);
                    }
                }

                Log($"Cleanup complete. Moved {plan.Directories.Length} director(ies), {plan.Files.Length} file(s), and {plan.EmptyDirectories.Length} empty director(ies) to the Recycle Bin.");
            }
            else
            {
                Log($"Preview complete. {plan.Directories.Length} director(ies), {plan.Files.Length} file(s), and {plan.EmptyDirectories.Length} empty director(ies) would be moved to the Recycle Bin; no files were changed.");
            }

            return 0;
        }
        catch (Exception exception)
        {
            ShowError(exception);
            return 1;
        }
    }

    private static bool ParseArguments(string[] args)
    {
        if (args.Length == 0)
            return false;

        if (args.Length == 1 && string.Equals(args[0], "--apply", StringComparison.OrdinalIgnoreCase))
            return true;

        throw new ArgumentException("Usage: dev-clearner.exe [--apply]. Without --apply, the utility only previews matching files and directories.");
    }

    private static Settings LoadSettings(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Required settings file was not found: {path}", path);

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("setting.json must contain a JSON object.");

        var root = document.RootElement;
        var target = GetRequiredString(root, "target");
        var include = GetRequiredPatterns(root, "include", requireAtLeastOne: true);
        var exclude = GetRequiredPatterns(root, "exclude", requireAtLeastOne: false);
        return new Settings(target, include, exclude);
    }

    private static string GetRequiredString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new InvalidDataException($"setting.json must contain a non-empty string property named \"{name}\".");
        }

        return value.GetString()!;
    }

    private static string[] GetRequiredPatterns(JsonElement root, string name, bool requireAtLeastOne)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"setting.json must contain an array property named \"{name}\".");

        var patterns = value.EnumerateArray().Select((item, index) =>
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                throw new InvalidDataException($"Every entry in \"{name}\" must be a non-empty string (invalid entry at index {index}).");

            return item.GetString()!;
        }).ToArray();

        if (requireAtLeastOne && patterns.Length == 0)
            throw new InvalidDataException("\"include\" must contain at least one glob pattern.");

        return patterns;
    }

    private static string ResolveTarget(string target, string settingsDirectory)
    {
        var expanded = Environment.ExpandEnvironmentVariables(target);
        var fullPath = Path.GetFullPath(Path.IsPathRooted(expanded)
            ? expanded
            : Path.Combine(settingsDirectory, expanded));
        var volumeRoot = Path.GetPathRoot(fullPath);

        if (string.Equals(fullPath, volumeRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The target cannot be a drive or filesystem root.");

        return fullPath;
    }

    private static Regex CompileGlob(string pattern)
    {
        var normalized = pattern.Replace('\\', '/');
        if (Path.IsPathRooted(pattern)
            || normalized.Split('/').Any(segment => segment == "..")
            || normalized.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Glob patterns must be relative and cannot traverse parent directories: {pattern}");
        }

        var expression = new StringBuilder("^");
        for (var index = 0; index < normalized.Length; index++)
        {
            var character = normalized[index];
            if (character == '*')
            {
                var isDoubleStar = index + 1 < normalized.Length && normalized[index + 1] == '*';
                if (isDoubleStar)
                {
                    index++;
                    if (index + 1 < normalized.Length && normalized[index + 1] == '/')
                    {
                        index++;
                        expression.Append("(?:.*/)?");
                    }
                    else
                    {
                        expression.Append(".*");
                    }
                }
                else
                {
                    expression.Append("[^/]*");
                }
            }
            else if (character == '?')
            {
                expression.Append("[^/]");
            }
            else
            {
                expression.Append(Regex.Escape(character.ToString()));
            }
        }

        expression.Append('$');
        return new Regex(expression.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    private static CleanupPlan CreatePlan(string target, Regex[] includes, Regex[] excludes)
    {
        var files = new List<string>();
        var directories = new List<string>();
        GatherEntries(target, target, includes, excludes, files, directories);

        var selectedFiles = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedDirectories = directories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidateDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in files.Concat(directories))
        {
            var parent = Path.GetDirectoryName(path);
            while (parent is not null
                   && !string.Equals(parent, target, StringComparison.OrdinalIgnoreCase)
                   && IsWithinTarget(parent, target))
            {
                candidateDirectories.Add(parent);
                parent = Path.GetDirectoryName(parent);
            }
        }

        var removableDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in candidateDirectories.OrderByDescending(GetDepth))
        {
            var willBeEmpty = Directory.EnumerateFileSystemEntries(directory).All(entry =>
                selectedFiles.Contains(entry)
                || selectedDirectories.Contains(entry)
                || removableDirectories.Contains(entry));

            if (willBeEmpty)
                removableDirectories.Add(directory);
        }

        return new CleanupPlan(
            directories.OrderByDescending(GetDepth).ToArray(),
            files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray(),
            removableDirectories.OrderByDescending(GetDepth).ToArray());
    }

    private static void GatherEntries(
        string target,
        string currentDirectory,
        Regex[] includes,
        Regex[] excludes,
        List<string> files,
        List<string> directories)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(currentDirectory))
        {
            var relativePath = Path.GetRelativePath(target, entry).Replace('\\', '/');
            var attributes = File.GetAttributes(entry);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            var isReparsePoint = (attributes & FileAttributes.ReparsePoint) != 0;

            if (isDirectory)
            {
                // Never follow excluded directories or reparse points (junctions/symlinks).
                if (IsExcludedPath(relativePath, excludes) || isReparsePoint)
                    continue;

                // A matching directory is the cleanup target. Select it immediately
                // and never inspect its children; nested excludes do not override a
                // directory that has already matched an include pattern.
                if (IsIncludedDirectory(relativePath, includes))
                {
                    directories.Add(entry);
                    continue;
                }

                GatherEntries(target, entry, includes, excludes, files, directories);
                continue;
            }

            if (includes.Any(pattern => pattern.IsMatch(relativePath))
                && !IsExcludedPath(relativePath, excludes))
            {
                files.Add(entry);
            }
        }
    }

    private static bool IsIncludedDirectory(string relativePath, Regex[] includes) =>
        includes.Any(pattern => pattern.IsMatch(relativePath) || pattern.IsMatch(relativePath + "/"));

    private static bool IsExcludedPath(string relativePath, Regex[] excludes) =>
        excludes.Any(pattern => pattern.IsMatch(relativePath) || pattern.IsMatch(relativePath + "/"));

    private static bool IsWithinTarget(string path, string target)
    {
        var relative = Path.GetRelativePath(target, path);
        return relative != "."
            && !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static int GetDepth(string path) =>
        path.Count(character => character == Path.DirectorySeparatorChar || character == Path.AltDirectorySeparatorChar);

    private static void Log(string message)
    {
        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ProjectWorkspaceToolkit",
            "Logs");
        Directory.CreateDirectory(logDirectory);
        File.AppendAllText(
            Path.Combine(logDirectory, LogFileName),
            $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {message}{Environment.NewLine}",
            new UTF8Encoding(false));
    }

    private static void ShowError(Exception exception)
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

        _ = MessageBoxW(IntPtr.Zero, message, "Dev Clearner - Error", 0x10);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBoxW(IntPtr window, string text, string caption, uint type);

    private sealed record Settings(string Target, string[] Include, string[] Exclude);

    private sealed record CleanupPlan(string[] Directories, string[] Files, string[] EmptyDirectories);
}