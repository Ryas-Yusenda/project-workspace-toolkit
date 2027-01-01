using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

internal static class Program
{
    private static readonly Regex VersionSubject = new(@"^v(\d+)$", RegexOptions.Compiled);

    private static async Task<int> Main()
    {
        try
        {
            var repositoryDirectory = Path.GetDirectoryName(Environment.ProcessPath)
                ?? throw new InvalidOperationException("Could not determine the executable directory.");
            Log($"Repository directory: {repositoryDirectory}");

            ulong version;
            if (!Directory.Exists(Path.Combine(repositoryDirectory, ".git"))
                && !File.Exists(Path.Combine(repositoryDirectory, ".git")))
            {
                Log("Git repository not found; initializing Git.");
                var init = await RunGitAsync(repositoryDirectory, ["init"]);
                EnsureSuccess(init, "git init");
                version = 1;
            }
            else
            {
                var history = await RunGitAsync(
                    repositoryDirectory,
                    ["log", "--pretty=format:%s"],
                    logOutput: false);
                ulong highest = 0;
                if (history.ExitCode == 0)
                {
                    foreach (var subject in history.StandardOutput.Split(
                                 ['\r', '\n'],
                                 StringSplitOptions.RemoveEmptyEntries))
                    {
                        var match = VersionSubject.Match(subject);
                        if (match.Success
                            && ulong.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                        {
                            highest = Math.Max(highest, number);
                        }
                    }
                }
                version = checked(highest + 1);
            }

            Log($"Commit version: v{version}");
            var add = await RunGitAsync(repositoryDirectory, ["add", "."]);
            EnsureSuccess(add, "git add");

            var commit = await RunGitAsync(repositoryDirectory, ["commit", "-m", $"v{version}"]);
            EnsureSuccess(commit, "git commit");

            Log($"Successfully committed v{version}.");
            return 0;
        }
        catch (Exception exception)
        {
            ShowError(exception, "Git Version - Error");
            return 1;
        }
    }

    private static async Task<GitResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        bool logOutput = true)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start git {string.Join(' ', arguments)}.");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (logOutput)
        {
            LogLines(stdout);
            LogLines(stderr);
        }
        return new GitResult(process.ExitCode, stdout, stderr);
    }

    private static void EnsureSuccess(GitResult result, string command)
    {
        if (result.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            throw new InvalidOperationException(
                $"{command} exited with code {result.ExitCode}.{(detail.Length == 0 ? "" : $"{Environment.NewLine}{detail}")}");
        }
    }

    private static void LogLines(string output)
    {
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            Log(line);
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
            Path.Combine(directory, "plugin-git-version.log"),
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

    private sealed record GitResult(int ExitCode, string StandardOutput, string StandardError);
}
