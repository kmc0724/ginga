using System.Diagnostics;
using System.Text;
using Porta.Pty;

namespace Ginga;

internal sealed record ShellProfile(string Name, string Executable, string[] Arguments,
    IReadOnlyDictionary<string, string>? Environment = null);

internal static class ShellSession
{
    public static bool KeepOutputOnExit(ShellProfile profile)
    {
        if (profile.Name == "Command Prompt")
        {
            // CMD settings accept a verbatim command line as well as one option per line.
            string? command = profile.Arguments.SelectMany(argument => argument.Split((char[]?)null,
                StringSplitOptions.RemoveEmptyEntries)).FirstOrDefault(token => token.StartsWith("/c", StringComparison.OrdinalIgnoreCase)
                    || token.StartsWith("/k", StringComparison.OrdinalIgnoreCase));
            return command?.StartsWith("/c", StringComparison.OrdinalIgnoreCase) == true;
        }

        if (profile.Name == "PowerShell")
            return !profile.Arguments.Contains("-NoExit", StringComparer.OrdinalIgnoreCase)
                && profile.Arguments.Any(argument => argument.Equals("-Command", StringComparison.OrdinalIgnoreCase)
                    || argument.Equals("-EncodedCommand", StringComparison.OrdinalIgnoreCase)
                    || argument.Equals("-File", StringComparison.OrdinalIgnoreCase));

        if (profile.Name != "zsh")
            return false;

        for (int i = 0; i < profile.Arguments.Length; i++)
        {
            string option = profile.Arguments[i];
            if (!option.StartsWith('-') || option is "-" or "--")
                break;
            if (option.StartsWith("--", StringComparison.Ordinal))
                continue;
            int name = option.IndexOf('o', 1);
            if (option.AsSpan(1, (name < 0 ? option.Length : name) - 1).Contains('c'))
                return true;
            if (name == option.Length - 1)
                i++; // -o consumes the following option name.
        }
        return false;
    }

    public static IReadOnlyList<ShellProfile> Profiles()
    {
        if (OperatingSystem.IsMacOS())
            return [new("zsh", "/bin/zsh", ["-f", "-i"])];
        if (!OperatingSystem.IsWindows())
            return [];

        var profiles = new List<ShellProfile> { new("Command Prompt", Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d"]) };
        string? powerShell = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => Path.Combine(path.Trim('"'), "pwsh.exe"))
            .FirstOrDefault(File.Exists);
        powerShell ??= Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(powerShell))
        {
            const string prompt = "${function:ginga_original_prompt} = ${function:prompt}; "
                + "function global:prompt { $p = (Get-Location).ProviderPath; "
                + "if ($p) { [Console]::Write(\"$([char]27)]9;9;$p$([char]7)\") }; ginga_original_prompt }";
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(prompt));
            profiles.Add(new("PowerShell", powerShell, ["-NoLogo", "-NoExit", "-EncodedCommand", encoded]));
        }
        return profiles;
    }

    public static Task<IPtyConnection> OpenAsync(int columns, int rows, ShellProfile profile, string directory)
    {
        bool commandPrompt = OperatingSystem.IsWindows() && profile.Name == "Command Prompt";
        var environment = new Dictionary<string, string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (OperatingSystem.IsMacOS())
        {
            environment["TERM"] = "xterm-256color";
            environment["COLORTERM"] = "truecolor";
        }
        else if (commandPrompt)
            environment["PROMPT"] = "$E]9;9;$P$E\\$P$G";
        if (profile.Environment is not null)
        {
            foreach (var (name, value) in profile.Environment)
                environment[name] = value;
        }
        if (commandPrompt && environment["PROMPT"].Length > 0)
            environment["PROMPT"] += "$E]133;B$E\\";
        string locale = environment.GetValueOrDefault("LANG", "en_US.UTF-8");
        string characterLocale = environment.GetValueOrDefault("LC_CTYPE", "en_US.UTF-8");
        string[] localeArguments = environment.ContainsKey("LC_ALL") ? [] : ["-u", "LC_ALL"];
        return PtyProvider.SpawnAsync(new PtyOptions
        {
            Name = "Ginga",
            Cols = columns,
            Rows = rows,
            Cwd = directory,
            App = OperatingSystem.IsMacOS() ? "/usr/bin/env" : profile.Executable,
            // Porta.Pty closes Windows ConPTY on process exit only when overlapped I/O is enabled.
            UseAsyncIo = OperatingSystem.IsWindows(),
            // Remove inherited LC_ALL before starting zsh so LC_CTYPE can enable UTF-8 editing.
            CommandLine = OperatingSystem.IsMacOS()
                ? [.. localeArguments, $"LANG={locale}", $"LC_CTYPE={characterLocale}", profile.Executable, .. profile.Arguments]
                : profile.Arguments,
            // cmd parses the command after /C or /K itself, including its original quotes and operators.
            VerbatimCommandLine = commandPrompt,
            Environment = environment
        }, CancellationToken.None);
    }

    public static async Task<string?> GetMacWorkingDirectoryAsync(int pid)
    {
        try
        {
            var start = new ProcessStartInfo("/usr/sbin/lsof") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (string argument in new[] { "-a", "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "-d", "cwd", "-Fn0" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null)
                return null;
            string fields = await process.StandardOutput.ReadToEndAsync();
            return fields.Split('\0').FirstOrDefault(part => part.StartsWith('n'))?[1..];
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
