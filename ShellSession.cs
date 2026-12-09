using System.Diagnostics;
using System.Text;
using Porta.Pty;

namespace Ginga;

internal sealed record ShellProfile(string Name, string Executable, string[] Arguments,
    IReadOnlyDictionary<string, string>? Environment = null);

internal static class ShellSession
{
    private static readonly Lazy<string> zshIntegration = new(CreateZshIntegration);

    private static string CreateZshIntegration()
    {
        string directory = Directory.CreateTempSubdirectory("ginga-zsh-").FullName;
        File.WriteAllText(Path.Combine(directory, ".zshrc"), """
            # Keep Ginga's stock zsh startup and load only these hooks.
            unsetopt rcs
            if [[ -n ${GINGA_ORIGINAL_ZDOTDIR_SET-} ]]; then
                export ZDOTDIR=$GINGA_ORIGINAL_ZDOTDIR
            else
                unset ZDOTDIR
            fi
            unset GINGA_ORIGINAL_ZDOTDIR_SET GINGA_ORIGINAL_ZDOTDIR
            _ginga_preexec() {
                _ginga_command_running=1
                printf '\033]133;C\007'
            }
            _ginga_precmd() {
                local result=$?
                if [[ -n ${_ginga_command_running-} ]]; then
                    printf '\033]133;D;%s\007' "$result"
                    unset _ginga_command_running
                fi
                printf '\033]133;A\007'
            }
            preexec_functions+=(_ginga_preexec)
            precmd_functions+=(_ginga_precmd)
            """);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        };
        return directory;
    }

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
            const string prompt = """
                $global:gingaOriginalPrompt = ${function:prompt}
                $global:gingaOriginalReadLine = ${function:PSConsoleHostReadLine}
                if ($global:gingaOriginalReadLine) {
                    function global:PSConsoleHostReadLine {
                        $line = $global:gingaOriginalReadLine.InvokeReturnAsIs()
                        if (-not [string]::IsNullOrWhiteSpace($line)) {
                            $global:gingaCommandRunning = $true
                            [Console]::Write("$([char]27)]133;C$([char]7)")
                        }
                        $line
                    }
                }
                function global:prompt {
                    $succeeded = $?
                    if ($global:gingaCommandRunning) {
                        $result = if ($succeeded) { 0 } else { 1 }
                        [Console]::Write("$([char]27)]133;D;$result$([char]7)")
                        $global:gingaCommandRunning = $false
                    }
                    $p = (Get-Location).ProviderPath
                    if ($p) { [Console]::Write("$([char]27)]9;9;$p$([char]7)") }
                    if ($global:gingaOriginalReadLine) {
                        [Console]::Write("$([char]27)]133;A$([char]7)")
                    }
                    & $global:gingaOriginalPrompt
                }
                """;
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
        string[] arguments = profile.Arguments;
        if (OperatingSystem.IsMacOS() && profile.Executable == "/bin/zsh" && arguments.SequenceEqual(new[] { "-f", "-i" }))
        {
            string? original = environment.GetValueOrDefault("ZDOTDIR") ?? Environment.GetEnvironmentVariable("ZDOTDIR");
            if (original is not null)
            {
                environment["GINGA_ORIGINAL_ZDOTDIR_SET"] = "1";
                environment["GINGA_ORIGINAL_ZDOTDIR"] = original;
            }
            environment["ZDOTDIR"] = zshIntegration.Value;
            arguments = ["-d", "-i"];
        }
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
                ? [.. localeArguments, $"LANG={locale}", $"LC_CTYPE={characterLocale}", profile.Executable, .. arguments]
                : arguments,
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
