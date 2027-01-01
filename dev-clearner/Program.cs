using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

internal static class Program
{
    private const string LogFileName = "dev-clearner.log";
    private static readonly int MaxIoConcurrency = Math.Clamp(Environment.ProcessorCount * 2, 2, 8);

    private static async Task<int> Main(string[] args)
    {
        try
        {
            var apply = ParseArguments(args);
            var executableDirectory = Path.GetDirectoryName(Environment.ProcessPath)
                ?? throw new InvalidOperationException("Could not determine the executable directory.");
            var settingsPath = Path.Combine(executableDirectory, "setting.json");
            var settings = await LoadSettingsAsync(settingsPath);
            var target = ResolveTarget(settings.Target, Path.GetDirectoryName(settingsPath)!);

            if (!Directory.Exists(target))
                throw new DirectoryNotFoundException($"Target directory does not exist: {target}");

            var includes = settings.Include.Select(CompileGlob).ToArray();
            var excludes = settings.Exclude.Select(CompileGlob).ToArray();
            var plan = await CreatePlanAsync(target, includes, excludes);

            var action = apply ? "MOVE TO RECYCLE BIN" : "WOULD MOVE TO RECYCLE BIN";
            await LogMessagesAsync(
                new[] { $"Mode: {(apply ? "APPLY" : "PREVIEW")}", $"Target: {target}" }
                    .Concat(plan.Directories.Select(directory => $"{action} DIRECTORY: {directory}"))
                    .Concat(plan.Files.Select(file => $"{action} FILE: {file}"))
                    .Concat(plan.EmptyDirectories.Select(directory => $"{action} EMPTY DIRECTORY: {directory}")));

            if (apply)
            {
                await ApplyPlanAsync(plan);
                await LogAsync($"Cleanup complete. Moved {plan.Directories.Length} director(ies), {plan.Files.Length} file(s), and {plan.EmptyDirectories.Length} empty director(ies) to the Recycle Bin.");
            }
            else
            {
                await LogAsync($"Preview complete. {plan.Directories.Length} director(ies), {plan.Files.Length} file(s), and {plan.EmptyDirectories.Length} empty director(ies) would be moved to the Recycle Bin; no files were changed.");
            }

            return 0;
        }
        catch (Exception exception)
        {
            await ShowErrorAsync(exception);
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

    private static async Task<Settings> LoadSettingsAsync(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Required settings file was not found: {path}", path);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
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

    private static async Task<CleanupPlan> CreatePlanAsync(string target, Regex[] includes, Regex[] excludes)
    {
        var selectedFiles = new ConcurrentBag<string>();
        var selectedDirectories = new ConcurrentBag<string>();
        var pendingDirectories = new List<string> { target };
        var parallelOptions = CreateParallelOptions();

        while (pendingDirectories.Count > 0)
        {
            var childDirectories = new ConcurrentBag<string>();
            await Parallel.ForEachAsync(pendingDirectories, parallelOptions, (currentDirectory, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var entry in Directory.EnumerateFileSystemEntries(currentDirectory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relativePath = Path.GetRelativePath(target, entry).Replace('\\', '/');
                    var attributes = File.GetAttributes(entry);
                    var isDirectory = (attributes & FileAttributes.Directory) != 0;

                    if (isDirectory)
                    {
                        if (IsExcludedPath(relativePath, excludes)
                            || (attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        if (IsIncludedDirectory(relativePath, includes))
                            selectedDirectories.Add(entry);
                        else
                            childDirectories.Add(entry);

                        continue;
                    }

                    if (includes.Any(pattern => pattern.IsMatch(relativePath))
                        && !IsExcludedPath(relativePath, excludes))
                    {
                        selectedFiles.Add(entry);
                    }
                }

                return ValueTask.CompletedTask;
            });

            pendingDirectories = childDirectories.ToList();
        }

        var files = selectedFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        var directories = selectedDirectories.OrderByDescending(GetDepth).ToArray();
        var selectedFileSet = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedDirectorySet = directories.ToHashSet(StringComparer.OrdinalIgnoreCase);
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
        foreach (var depthGroup in candidateDirectories
                     .GroupBy(GetDepth)
                     .OrderByDescending(group => group.Key))
        {
            var newlyRemovable = new ConcurrentBag<string>();
            await Parallel.ForEachAsync(depthGroup, parallelOptions, (directory, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var willBeEmpty = Directory.EnumerateFileSystemEntries(directory).All(entry =>
                    selectedFileSet.Contains(entry)
                    || selectedDirectorySet.Contains(entry)
                    || removableDirectories.Contains(entry));

                if (willBeEmpty)
                    newlyRemovable.Add(directory);

                return ValueTask.CompletedTask;
            });

            removableDirectories.UnionWith(newlyRemovable);
        }

        return new CleanupPlan(
            directories,
            files,
            removableDirectories.OrderByDescending(GetDepth).ToArray());
    }

    private static async Task ApplyPlanAsync(CleanupPlan plan)
    {
        var parallelOptions = CreateParallelOptions();
        await Parallel.ForEachAsync(plan.Directories, parallelOptions, (directory, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(directory))
            {
                FileSystem.DeleteDirectory(
                    directory,
                    UIOption.OnlyErrorDialogs,
                    RecycleOption.SendToRecycleBin);
            }

            return ValueTask.CompletedTask;
        });

        await Parallel.ForEachAsync(plan.Files, parallelOptions, (file, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(file))
            {
                FileSystem.DeleteFile(
                    file,
                    UIOption.OnlyErrorDialogs,
                    RecycleOption.SendToRecycleBin);
            }

            return ValueTask.CompletedTask;
        });

        foreach (var depthGroup in plan.EmptyDirectories
                     .GroupBy(GetDepth)
                     .OrderByDescending(group => group.Key))
        {
            await Parallel.ForEachAsync(depthGroup, parallelOptions, (directory, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Directory.Exists(directory))
                {
                    FileSystem.DeleteDirectory(
                        directory,
                        UIOption.OnlyErrorDialogs,
                        RecycleOption.SendToRecycleBin);
                }

                return ValueTask.CompletedTask;
            });
        }
    }

    private static ParallelOptions CreateParallelOptions() =>
        new() { MaxDegreeOfParallelism = MaxIoConcurrency };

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

    private static Task LogAsync(string message) =>
        LogMessagesAsync(new[] { message });

    private static async Task LogMessagesAsync(IEnumerable<string> messages)
    {
        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ProjectWorkspaceToolkit",
            "Logs");
        Directory.CreateDirectory(logDirectory);
        var logPath = Path.Combine(logDirectory, LogFileName);
        await using var stream = new FileStream(
            logPath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));

        foreach (var message in messages)
            await writer.WriteLineAsync($"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {message}");

        await writer.FlushAsync();
    }

    private static async Task ShowErrorAsync(Exception exception)
    {
        var message = exception.Message;
        try
        {
            await LogAsync($"ERROR: {exception}");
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