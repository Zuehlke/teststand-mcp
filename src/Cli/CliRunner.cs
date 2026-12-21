using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using TestStandMCP.Models;
using TestStandMCP.Services;
using TestStandMCP.Tools;

namespace TestStandMCP.Cli;

/// <summary>
/// Runs a <see cref="CliCommand"/> through the server's own <see cref="TestStandToolRegistry"/>, so a tool
/// gives the same answer as over MCP. Answers go to <c>output</c>, everything else to <c>log</c>.
/// </summary>
internal sealed class CliRunner
{
    /// <summary>Exit codes: answered; the tool (or an export) failed; nothing was run.</summary>
    internal const int Answered = 0, Failed = 1, NotMade = 2;

    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true,
        Encoder       = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly TestStandToolRegistry _tools;
    private readonly ITestStandService _ts;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly TextWriter _log;

    public CliRunner(TestStandToolRegistry tools, ITestStandService ts, TextReader input, TextWriter output, TextWriter log)
    {
        (_tools, _ts, _input, _output, _log) = (tools, ts, input, output, log);
    }

    /// <summary>Runs the command and returns the exit code.</summary>
    public async Task<int> RunAsync(CliCommand command)
    {
        try
        {
            switch (command.Mode)
            {
                case CliMode.Help:  _output.WriteLine(CliCommand.Usage); return Answered;
                case CliMode.Brief:
                    // The rules file every release ships beside the exe, generated from the plugin skill.
                    _output.WriteLine(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "CLAUDE.md")));
                    return Answered;
                case CliMode.Tools:        return ListTools(command.Text ?? "");
                case CliMode.DescribeTool: return DescribeTool(command.Text!);
                case CliMode.Call:         return await CallAsync(command);
                default:                   return await ExportAsync(command);
            }
        }
        catch (Exception e) when (e is CliUsageException or IOException or UnauthorizedAccessException)
        {
            _log.WriteLine(e.Message);
            return NotMade;
        }
    }

    // ── Finding a tool ────────────────────────────────────────────────────────

    private int ListTools(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = _tools.GetTools()
            .Where(t => words.All(w => $"{t.Name} {t.Description}".Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        foreach (var tool in hits)
            _output.WriteLine($"{tool.Name}  -  {tool.Description.Split(". ")[0].TrimEnd('.')}");
        _log.WriteLine($"{hits.Count} of {_tools.GetTools().Count} tools. --describe-tool <name> prints one in full.");
        return Answered;
    }

    private int DescribeTool(string name)
    {
        _output.WriteLine(JsonSerializer.Serialize(Find(name), Readable));
        return Answered;
    }

    private McpTool Find(string name)
    {
        var tool = _tools.GetTools().FirstOrDefault(t => t.Name == name);
        if (tool != null) return tool;
        var similar = _tools.GetTools().Select(t => t.Name).Where(n => n.Contains(name, StringComparison.OrdinalIgnoreCase)).Take(10);
        throw new CliUsageException($"No tool is named '{name}'; --tools lists them. Similar: {string.Join(", ", similar)}");
    }

    // ── --call ────────────────────────────────────────────────────────────────

    private async Task<int> CallAsync(CliCommand command)
    {
        // Every call is checked before the first one runs: a typo in the third must not leave two done.
        var calls = command.Calls.Select(c => (c.Tool, Arguments: ReadArguments(c))).ToList();
        for (int i = 0; i < calls.Count; i++)
            WarnWhenUnsaved(calls[i].Tool, calls[i].Arguments, calls.Skip(i + 1).Any(c => c.Tool == "save_sequence_file"));

        if (command.Tsenv != null) await ConnectAsync(command.Tsenv);

        foreach (var (tool, arguments) in calls)
        {
            var result = await WithSignOfLife(tool, _tools.CallToolAsync(tool, JsonSerializer.SerializeToElement(arguments)));
            _output.WriteLine(TextOf(result));
            if (result.IsError == true) return Failed;
        }
        return Answered;
    }

    /// <summary>The call's arguments, checked against the tool's schema and adjusted to one process per call.</summary>
    private JsonObject ReadArguments(CliCall call)
    {
        var tool = Find(call.Tool);
        if (tool.Name == "start_execution")
            throw new CliUsageException("start_execution would be ended with this process. Use run_sequence: it waits and returns the results.");

        var arguments = ParseArguments(call);
        var schema = JsonNode.Parse(tool.InputSchema.GetRawText())!;
        var known = schema["properties"]!.AsObject();
        var missing = (schema["required"]?.AsArray() ?? new JsonArray()).Select(n => n!.GetValue<string>()).Where(n => !arguments.ContainsKey(n)).ToList();
        var unknown = arguments.Select(a => a.Key).Where(n => !known.ContainsKey(n)).ToList();
        if (missing.Count + unknown.Count > 0)
            throw new CliUsageException($"{tool.Name}: "
                + (missing.Count > 0 ? $"missing {string.Join(", ", missing)}. " : "")
                + (unknown.Count > 0 ? $"unknown {string.Join(", ", unknown)}. " : "")
                + $"Accepted: {string.Join(", ", known.Select(p => p.Key))}");

        // A background job would end with this process, and no client gives up on a long call here.
        if (known.ContainsKey("async")) arguments["async"] = false;
        return arguments;
    }

    private JsonObject ParseArguments(CliCall call)
    {
        if (call.ArgsSource is not { } source) return new JsonObject();
        var text = source == "-" ? _input.ReadToEnd()
            : source.TrimStart().StartsWith('{') ? source
            : File.ReadAllText(source);
        try
        {
            // Windows PowerShell 5.1 pipes and writes a BOM, which is not JSON.
            return JsonNode.Parse(text.TrimStart('\uFEFF')) as JsonObject ?? throw new JsonException("not an object");
        }
        catch (JsonException e)
        {
            throw new CliUsageException($"--args of {call.Tool} is not a JSON object: {e.Message} " +
                "Use a file and double the backslashes; inline JSON loses its quotes in some shells.");
        }
    }

    private void WarnWhenUnsaved(string tool, JsonObject arguments, bool savedLater)
    {
        var save = arguments["save"] ?? JsonNode.Parse(Find(tool).InputSchema.GetRawText())!["properties"]!["save"]?["default"];
        // enable_step and set_property have no save parameter: they only ever change the file in memory.
        bool unsaved = tool is "enable_step" or "set_property" || save?.ToJsonString() == "false";
        if (unsaved && !savedLater)
            _log.WriteLine($"[{tool}] does not save, and this process ends after the call: add --call save_sequence_file to keep the change.");
    }

    private static string TextOf(CallToolResult result) =>
        string.Join(Environment.NewLine, result.Content.Select(c => c.Text));

    private async Task<T> WithSignOfLife<T>(string what, Task<T> work)
    {
        var clock = Stopwatch.StartNew();
        while (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(30))) != work)
            _log.WriteLine($"[{what}] still running ({clock.Elapsed.TotalSeconds:F0} s)");
        return await work;
    }

    // ── export ────────────────────────────────────────────────────────────────

    private async Task<int> ExportAsync(CliCommand command)
    {
        var jobs = PlanExport(command.Inputs, command.Out);
        var state = ReadState(command.State);
        var version = VersionInfo.Current;
        int written = 0, unchanged = 0, failed = 0;
        bool connected = false;

        foreach (var (source, model) in jobs)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                // The version is part of it: a newer server may export more from the same file.
                var fingerprint = $"{version.Version}+{version.Commit} {Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source)))}";
                if (state != null && File.Exists(model) && state.GetValueOrDefault(model) == fingerprint)
                {
                    unchanged++;
                    _output.WriteLine($"unchanged  {source}");
                    continue;
                }

                if (!connected)
                {
                    await ConnectAsync(command.Tsenv);
                    connected = true;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(model)!);
                var result = await WithSignOfLife(source, _tools.CallToolAsync("export_sequence_file",
                    JsonSerializer.SerializeToElement(new { file_path = source, output_path = model })));
                // Closed before the next one, so that a file's types never meet those of the one before.
                await _ts.CloseSequenceFileAsync(source);
                if (result.IsError == true) throw new InvalidOperationException(TextOf(result));

                var summary = JsonNode.Parse(TextOf(result))!;
                written++;
                _output.WriteLine($"exported   {source} -> {model} ({summary["sequences"]} sequences, {summary["steps"]} steps, {clock.Elapsed.TotalSeconds:F1} s)");
                if (state != null)
                {
                    state[model] = fingerprint;
                    await File.WriteAllTextAsync(command.State!, JsonSerializer.Serialize(state, Readable));
                }
            }
            catch (Exception e) when (e is not CliUsageException)
            {
                failed++;
                _output.WriteLine($"FAILED     {source}: {e.Message}");
            }
        }

        _output.WriteLine($"{written} exported, {unchanged} unchanged, {failed} failed");
        return failed > 0 ? Failed : Answered;
    }

    /// <summary>Which file goes where. <c>--out</c> is a file for one .seq, and a folder for anything else.</summary>
    internal static List<(string Source, string Model)> PlanExport(IReadOnlyList<string> inputs, string? outPath)
    {
        const string suffix = ".model.json";
        var jobs = new List<(string Source, string Model)>();
        foreach (var input in inputs.Select(Path.GetFullPath))
        {
            if (File.Exists(input))
                jobs.Add((input, outPath == null ? input + suffix
                    : inputs.Count == 1 ? Path.GetFullPath(outPath)
                    : Path.GetFullPath(Path.Combine(outPath, Path.GetFileName(input) + suffix))));
            else if (Directory.Exists(input))
                jobs.AddRange(Directory.EnumerateFiles(input, "*.seq", SearchOption.AllDirectories)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .Select(f => (f, outPath == null ? f + suffix
                        : Path.GetFullPath(Path.Combine(outPath, Path.GetRelativePath(input, f) + suffix)))));
            else
                throw new CliUsageException($"There is no file or folder '{input}'.");
        }

        if (jobs.Count == 0) throw new CliUsageException("The folder holds no .seq file.");
        jobs = jobs.DistinctBy(j => (j.Source.ToUpperInvariant(), j.Model.ToUpperInvariant())).ToList();
        if (jobs.FirstOrDefault(j => jobs.Any(o => string.Equals(j.Model, o.Source, StringComparison.OrdinalIgnoreCase))).Model is { } overwritten)
            throw new CliUsageException($"--out '{overwritten}' is one of the sequence files.");
        var clash = jobs.GroupBy(j => j.Model, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (clash != null)
            throw new CliUsageException($"'{clash.Key}' would be written for more than one file: {string.Join(", ", clash.Select(j => j.Source))}. Export the common parent folder instead.");
        return jobs;
    }

    private static Dictionary<string, string>? ReadState(string? path)
    {
        if (path == null) return null;
        // Now, not after the first export: a state that cannot be written must stop the run, not fail each file.
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            if (File.Exists(path))
                return new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException e)
        {
            throw new CliUsageException($"--state '{path}' is not a state file of this command: {e.Message}");
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    // ── Engine ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Connects now instead of on the first tool call: the lazy reconnect replaces the reason of a failure
    /// (a bad environment, an unlicensed station) with "call connect_engine first".
    /// </summary>
    private async Task ConnectAsync(string? tsenv)
    {
        if (tsenv != null && !File.Exists(tsenv))
            throw new CliUsageException($"--tsenv: there is no environment file '{tsenv}'.");
        bool connected;
        try
        {
            connected = await _ts.ConnectAsync(null, tsenv == null ? null : Path.GetFullPath(tsenv));
        }
        catch (Exception e)
        {
            throw new CliUsageException($"Could not connect to TestStand: {e.Message}");
        }
        if (!connected) throw new CliUsageException("Could not connect to TestStand; the reason is logged above.");
    }
}
