using System;
using System.Collections.Generic;
using System.Linq;

namespace TestStandMCP.Cli;

/// <summary>What a command line without an MCP client asks for (issue #61, docs/cli-mode.md).</summary>
internal enum CliMode { Help, Tools, DescribeTool, Brief, Call, Export }

/// <summary>One <c>--call</c> with the source of its arguments (a file, inline JSON, <c>-</c>, or null).</summary>
internal sealed record CliCall(string Tool, string? ArgsSource);

/// <summary>A command line that cannot be carried out as written; the message is for the user.</summary>
internal sealed class CliUsageException : Exception
{
    public CliUsageException(string message) : base(message) { }
}

/// <summary>The parsed command line. Pure, so it is tested without a process or an engine.</summary>
internal sealed class CliCommand
{
    public CliMode Mode { get; private init; }
    /// <summary>The <c>--tools</c> query or the <c>--describe-tool</c> name.</summary>
    public string? Text { get; private init; }
    public List<CliCall> Calls { get; } = new();
    /// <summary>Files and folders to export.</summary>
    public List<string> Inputs { get; } = new();
    public string? Out { get; private set; }
    public string? State { get; private set; }
    public string? Tsenv { get; private set; }

    public const string Usage =
        """
        TestStand MCP Server

          TestStandMCP                         run as an MCP server over stdio (default)

          TestStandMCP export <file.seq|folder>... [--out <path>] [--state <file>] [--tsenv <file>]
                                               write the JSON model of each sequence file, as
                                               export_sequence_file does. A folder is searched with its
                                               subfolders. --out is the model file for one .seq, otherwise a
                                               folder (default: <file.seq>.model.json beside the source).
                                               --state remembers what was exported and skips unchanged files.
                                               Exit code 0 all written, 1 at least one failed, 2 not started

          TestStandMCP --call <tool> [--args <file.json>] [--tsenv <file>]
                                               run one tool with no MCP server and print its answer. --args
                                               also takes - for stdin, or inline JSON. Repeat --call to run
                                               several tools in one process, in order, up to the first error.
                                               Exit code 0 answered, 1 the tool failed, 2 not called
          TestStandMCP --tools [words]         find a tool: the ones that contain every word
          TestStandMCP --describe-tool <tool>  one tool's description and arguments, as JSON
          TestStandMCP --brief                 print the working rules for an agent

          TestStandMCP --list-tools [--json]   all tools
          TestStandMCP --setup-agents          link the shipped Claude agents into the user profile
          TestStandMCP --version
          TestStandMCP --help

        --tsenv names the TestStand environment (.tsenv). Station settings such as
        --TestStand:ConnectTimeoutSeconds=300 are accepted too.
        Guide: https://github.com/Zuehlke/teststand-mcp/blob/main/docs/cli-mode.md
        """;

    /// <summary>The command, or null when the arguments ask for none, so the process serves MCP.</summary>
    /// <exception cref="CliUsageException">A CLI command was asked for, but not in a usable form.</exception>
    public static CliCommand? Parse(string[] args)
    {
        if (args.Length == 0) return null;
        if (args.Contains("--help")) return new CliCommand { Mode = CliMode.Help };
        if (args.Contains("--brief")) return new CliCommand { Mode = CliMode.Brief };
        if (args[0] == "--tools")
            return new CliCommand { Mode = CliMode.Tools, Text = string.Join(' ', args.Skip(1)) };
        if (args[0] == "--describe-tool")
            return new CliCommand { Mode = CliMode.DescribeTool, Text = Value(args, 0) };

        bool export = args[0] == "export";
        if (!export && !args.Contains("--call")) return null;

        var command = new CliCommand { Mode = export ? CliMode.Export : CliMode.Call };
        for (int i = export ? 1 : 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--tsenv":            command.Tsenv = Value(args, i++); break;
                case "--out" when export:  command.Out   = Value(args, i++); break;
                case "--state" when export: command.State = Value(args, i++); break;
                case "--call" when !export: command.Calls.Add(new CliCall(Value(args, i++), null)); break;
                case "--args" when !export:
                    if (command.Calls.Count == 0 || command.Calls[^1].ArgsSource != null)
                        throw new CliUsageException("--args belongs behind the --call it is for, once.");
                    command.Calls[^1] = command.Calls[^1] with { ArgsSource = Value(args, i++) };
                    break;
                // Station settings, read by the configuration exactly as for the server.
                case var a when a.StartsWith("--TestStand:", StringComparison.OrdinalIgnoreCase):
                    if (!a.Contains('=')) throw new CliUsageException($"Write {a}=<value>.");
                    break;
                case var a when export && !a.StartsWith('-'): command.Inputs.Add(a); break;
                default: throw new CliUsageException($"Unexpected argument '{args[i]}'.");
            }
        }

        if (export && command.Inputs.Count == 0)
            throw new CliUsageException("export needs a .seq file or a folder.");
        if (command.Calls.Count(c => c.ArgsSource == "-") > 1)
            throw new CliUsageException("Only one --args can read stdin.");
        return command;
    }

    private static string Value(string[] args, int flag) =>
        flag + 1 < args.Length && !args[flag + 1].StartsWith("--", StringComparison.Ordinal)
            ? args[flag + 1]
            : throw new CliUsageException($"{args[flag]} needs a value.");
}
