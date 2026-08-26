using System.Diagnostics;
using System.IO;

namespace CodeXUsageFloat.Services;

/// <summary>
/// Resolves one Codex CLI installation and builds every child-process command
/// from it. This avoids accidentally mixing the npm CLI with the VS Code
/// extension's bundled codex.exe when both are on PATH.
/// </summary>
internal sealed class CodexCliCommand
{
    private static readonly Lazy<CodexCliCommand> SharedInstance = new(Resolve, true);
    private static readonly string IsolatedCodexHome = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CodeXUsageFloat",
        "CodexHome");

    private CodexCliCommand(string executablePath, bool isCommandScript)
    {
        ExecutablePath = executablePath;
        IsCommandScript = isCommandScript;
    }

    public static CodexCliCommand Shared => SharedInstance.Value;

    public string ExecutablePath { get; }
    private bool IsCommandScript { get; }

    public ProcessStartInfo CreateStartInfo(
        IReadOnlyList<string> arguments,
        bool interactive,
        bool redirectStandardInput = false)
    {
        // The float is a separate Codex client. Never let its app-server or
        // login/logout commands read or mutate the auth store used by the
        // Codex CLI and the VS Code extension.
        Directory.CreateDirectory(IsolatedCodexHome);
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = interactive,
            CreateNoWindow = !interactive,
            RedirectStandardInput = !interactive && redirectStandardInput,
            RedirectStandardOutput = !interactive,
            RedirectStandardError = !interactive,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        startInfo.Environment["CODEX_HOME"] = IsolatedCodexHome;

        if (IsCommandScript)
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            startInfo.Arguments = BuildCommandShellArguments(ExecutablePath, arguments);
        }
        else
        {
            startInfo.FileName = ExecutablePath;
            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private static CodexCliCommand Resolve()
    {
        var npmCommand = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm",
            "codex.cmd");
        if (File.Exists(npmCommand)) return new CodexCliCommand(npmCommand, true);

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var directories = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var directory in directories)
        {
            var command = Path.Combine(directory, "codex.cmd");
            if (File.Exists(command)) return new CodexCliCommand(command, true);
            command = Path.Combine(directory, "codex.bat");
            if (File.Exists(command)) return new CodexCliCommand(command, true);
        }

        foreach (var directory in directories)
        {
            var command = Path.Combine(directory, "codex.exe");
            if (File.Exists(command)) return new CodexCliCommand(command, false);
        }

        // Keep the old command name as a last resort so the user gets the
        // normal "CLI not found" message instead of a startup crash.
        return new CodexCliCommand("codex", false);
    }

    private static string BuildCommandShellArguments(string scriptPath, IReadOnlyList<string> arguments)
    {
        var command = $"\"{scriptPath}\"";
        if (arguments.Count > 0)
        {
            command += " " + string.Join(" ", arguments.Select(QuoteCommandArgument));
        }

        return $"/d /s /c \"{command}\"";
    }

    private static string QuoteCommandArgument(string argument)
    {
        if (argument.Length == 0) return "\"\"";
        return argument.Any(char.IsWhiteSpace) || argument.Contains('"')
            ? $"\"{argument.Replace("\"", "\\\"")}\""
            : argument;
    }
}
