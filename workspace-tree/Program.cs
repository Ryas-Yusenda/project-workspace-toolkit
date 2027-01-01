using System.Text;
using System.Runtime.InteropServices;

internal static class Program
{
    private static readonly string[] Folders =
    [
        Path.Combine("Projects", "Web"),
        Path.Combine("Projects", "Mobile"),
        Path.Combine("Projects", "Desktop"),
        Path.Combine("Projects", "APIs"),
        Path.Combine("Projects", "Automation"),
        Path.Combine("Projects", "AI"),
        Path.Combine("Projects", "Libraries"),
        Path.Combine("Projects", "ReverseEngineering"),
        "Archives",
        "Templates"
    ];

    private static int Main()
    {
        try
        {
            var root = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            Log($"Creating workspace structure in {root}");

            foreach (var folder in Folders)
            {
                var path = Path.Combine(root, folder);
                Directory.CreateDirectory(path);
                Log($"Created or verified {path}");
            }

            Log("Folder structure created successfully.");
            return 0;
        }
        catch (Exception exception)
        {
            ShowError(exception, "Workspace Tree - Error");
            return 1;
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
            Path.Combine(directory, "plugin-workspace-group.log"),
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
}
