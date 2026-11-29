using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Diagnostics;

namespace TrayWisp.Desktop.Hosting;

// The startup arguments (docs/desktop-tray.md, "Startup"). Exact option names, a value as the next argument or after '=',
// no duplicates, nothing expanded; every path is checked with the same syntax rules as the CLI before anything touches the
// file system. There is no configuration file.
internal sealed record DesktopOptions
{
    public const int MaxArguments = 16;

    public const int MaxArgumentLength = 8192;

    public const string Usage =
        "Usage: TrayWisp.Desktop.exe [--root PATH] [--data-dir PATH] [--powershell PATH] [--python PATH] [--node PATH]\n\n"
        + "--root PATH        The plugin folder (default %LOCALAPPDATA%\\TrayWisp\\plugins). It is never created.\n"
        + "--data-dir PATH    TrayWisp's data folder: approvals in PATH\\trust\\approvals.json (default %LOCALAPPDATA%\\TrayWisp).\n"
        + "--powershell PATH  Use exactly this PowerShell executable (no fallback).\n"
        + "--python PATH      Use exactly this Python executable (no fallback).\n"
        + "--node PATH        Use exactly this Node.js executable (no fallback).\n"
        + "--help             Show this help.\n\n"
        + "Paths must be fully qualified local paths, such as C:\\plugins.";

    public PluginRoot? Root { get; init; }

    public PluginRoot? DataDirectory { get; init; }

    public string? PowerShellPath { get; init; }

    public string? PythonPath { get; init; }

    public string? NodePath { get; init; }

    public bool Help { get; init; }

    // Parses the arguments; on failure returns null with a message that never repeats an argument's value.
    public static DesktopOptions? Parse(IReadOnlyList<string> args, out string? error)
    {
        error = null;
        if (args.Count > MaxArguments)
        {
            error = $"Too many arguments (at most {MaxArguments}).";
            return null;
        }

        var options = new DesktopOptions();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Count; i++)
        {
            string argument = args[i];
            if (argument.Length > MaxArgumentLength || argument.Contains('\0', StringComparison.Ordinal))
            {
                error = "An argument is too long or contains a NUL character.";
                return null;
            }

            if (argument is "--help" or "-h" or "/?")
            {
                return options with { Help = true };
            }

            string name = argument;
            string? value = null;
            int equals = argument.IndexOf('=', StringComparison.Ordinal);
            if (argument.StartsWith("--", StringComparison.Ordinal) && equals > 2)
            {
                name = argument[..equals];
                value = argument[(equals + 1)..];
            }

            if (name is not ("--root" or "--data-dir" or "--powershell" or "--python" or "--node"))
            {
                error = IsPlainName(name) ? $"Unknown argument {name}." : "Unknown argument (not shown).";
                return null;
            }

            if (!seen.Add(name))
            {
                error = $"{name} was given more than once.";
                return null;
            }

            if (value is null)
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith('-'))
                {
                    error = $"{name} needs a value.";
                    return null;
                }

                value = args[++i];
                if (value.Length > MaxArgumentLength || value.Contains('\0', StringComparison.Ordinal))
                {
                    error = "An argument is too long or contains a NUL character.";
                    return null;
                }
            }

            switch (name)
            {
                case "--root" or "--data-dir":
                    if (!PluginRoot.TryCreate(value, out PluginRoot? path))
                    {
                        error = $"The value of {name} is not a fully qualified local directory path (no relative, drive-relative, UNC, device or alternate-data-stream paths, no '.' or '..' segments).";
                        return null;
                    }

                    options = name == "--root" ? options with { Root = path } : options with { DataDirectory = path };
                    break;

                default:
                    if (!InterpreterLookup.IsValidConfiguredPath(value))
                    {
                        error = $"The value of {name} is not a fully qualified local path to an .exe file.";
                        return null;
                    }

                    options = name switch
                    {
                        "--powershell" => options with { PowerShellPath = value },
                        "--python" => options with { PythonPath = value },
                        _ => options with { NodePath = value },
                    };
                    break;
            }
        }

        return options;
    }

    private static bool IsPlainName(string value) => value.Length <= 32 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
