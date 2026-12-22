using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using TestStandMCP.Cli;
using TestStandMCP.Services;
using TestStandMCP.Tools;

namespace TestStandMCP.UnitTests;

/// <summary>The command line (issue #61) as far as it goes without an engine: parsing, planning, refusals.</summary>
[TestFixture]
[Category("EngineFree")]
public class CliTests
{
    private string _dir = "";

    [SetUp]
    public void MakeFolder() => _dir = Directory.CreateTempSubdirectory("tsmcp_cli_").FullName;

    [TearDown]
    public void DeleteFolder() => Directory.Delete(_dir, recursive: true);

    private string Touch(string relativePath)
    {
        var path = Path.Combine(_dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    private static async Task<(int Code, string Output, string Log)> RunAsync(string input, params string[] args)
    {
        using var service = new TestStandService(NullLogger<TestStandService>.Instance);
        var registry = new TestStandToolRegistry(service,
            new SequenceEditorService(NullLogger<SequenceEditorService>.Instance), NullLogger<TestStandToolRegistry>.Instance);
        var output = new StringWriter();
        var log = new StringWriter();
        int code = await new CliRunner(registry, service, new StringReader(input), output, log).RunAsync(CliCommand.Parse(args)!);
        return (code, output.ToString(), log.ToString());
    }

    // ── Parsing ───────────────────────────────────────────────────────────────

    [TestCase()]
    [TestCase("--TestStand:EnvironmentPath=C:\\x.tsenv")]
    [TestCase("--setup-agents")]
    public void WhatStartsTheServerToday_StillDoes(params string[] args) =>
        Assert.That(CliCommand.Parse(args), Is.Null);

    [Test]
    public void Calls_KeepTheirOrder_AndTheirOwnArguments()
    {
        var command = CliCommand.Parse(new[] { "--call", "a", "--args", "a.json", "--call", "b", "--tsenv", "e.tsenv" })!;
        Assert.That(command.Calls, Is.EqualTo(new[] { new CliCall("a", "a.json"), new CliCall("b", null) }));
        Assert.That(command.Tsenv, Is.EqualTo("e.tsenv"));
    }

    [TestCase("export")]
    [TestCase("export", "a.seq", "--out")]
    [TestCase("export", "a.seq", "--ouput", "x")]
    [TestCase("--call")]
    [TestCase("--call", "--args", "x")]
    [TestCase("--args", "x", "--call", "a")]
    [TestCase("--call", "a", "stray")]
    [TestCase("--call", "a", "--args", "-", "--call", "b", "--args", "-")]
    public void AnUnusableCommandLine_IsRefused_NotServed(params string[] args) =>
        Assert.Throws<CliUsageException>(() => CliCommand.Parse(args));

    // ── Export plan ───────────────────────────────────────────────────────────

    [Test]
    public void Plan_OneFile_GoesToOut_OrBesideTheSource()
    {
        var seq = Touch("a.seq");
        var target = Path.Combine(_dir, "m.json");
        Assert.That(CliRunner.PlanExport(new[] { seq }, target), Is.EqualTo(new[] { (seq, target) }));
        Assert.That(CliRunner.PlanExport(new[] { seq }, null), Is.EqualTo(new[] { (seq, seq + ".model.json") }));
    }

    [Test]
    public void Plan_AFolder_KeepsItsStructureUnderOut()
    {
        var a = Touch("in\\a.seq");
        var b = Touch("in\\sub\\a.seq");
        Touch("in\\a.txt");
        var output = Path.Combine(_dir, "out");
        Assert.That(CliRunner.PlanExport(new[] { Path.Combine(_dir, "in") }, output), Is.EqualTo(new[]
        {
            (a, Path.Combine(output, "a.seq.model.json")),
            (b, Path.Combine(output, "sub", "a.seq.model.json")),
        }));
    }

    [Test]
    public void Plan_RefusesWhatWouldOverwrite()
    {
        var a = Touch("x\\a.seq");
        var b = Touch("y\\a.seq");
        Assert.Throws<CliUsageException>(() => CliRunner.PlanExport(new[] { a, b }, _dir), "two sources, one model");
        Assert.Throws<CliUsageException>(() => CliRunner.PlanExport(new[] { a }, a), "the model over its own source");
        Assert.Throws<CliUsageException>(() => CliRunner.PlanExport(new[] { Path.Combine(_dir, "none.seq") }, null));
    }

    // ── Calls that need no engine ─────────────────────────────────────────────

    [Test]
    public async Task Call_AnswersOnTheOutput_WithArgumentsFromAFileWithBom_AndFromStdin()
    {
        const string json = """{ "sequence_name": "S", "steps": [ { "step_name": "A", "step_type": "Statement" } ] }""";
        var file = Path.Combine(_dir, "args.json");
        File.WriteAllText(file, json, new System.Text.UTF8Encoding(true));

        var fromFile = await RunAsync("", "--call", "validate_sequence_plan", "--args", file);
        var fromStdin = await RunAsync(json, "--call", "validate_sequence_plan", "--args", "-");

        Assert.That(fromFile.Code, Is.EqualTo(CliRunner.Answered), fromFile.Log);
        Assert.That(JsonNode.Parse(fromFile.Output)!["valid"]!.GetValue<bool>(), Is.True);
        Assert.That(fromStdin.Output, Is.EqualTo(fromFile.Output));
    }

    [TestCase("no_such_tool", "{}", "No tool is named")]
    [TestCase("validate_sequence_plan", "{}", "missing sequence_name, steps")]
    [TestCase("validate_sequence_plan", """{"sequence_name":"S","steps":[],"stepz":1}""", "unknown stepz")]
    [TestCase("validate_sequence_plan", "{oops", "not a JSON object")]
    [TestCase("start_execution", "{}", "run_sequence")]
    public async Task ACallThatCannotWork_IsNotMade(string tool, string json, string reason)
    {
        // Second in line: the good call before it must not run either.
        var run = await RunAsync("", "--call", "validate_sequence_plan", "--args", """{"sequence_name":"S","steps":[]}""", "--call", tool, "--args", json);
        Assert.That(run.Code, Is.EqualTo(CliRunner.NotMade));
        Assert.That(run.Log, Does.Contain(reason));
        Assert.That(run.Output, Is.Empty);
    }

    [Test]
    public async Task Tools_FindsByEveryWord_AndDescribeShowsTheArguments()
    {
        var list = await RunAsync("", "--tools", "export", "whole");
        Assert.That(list.Output, Does.Contain("export_sequence_file").And.Not.Contain("connect_engine"));

        var one = await RunAsync("", "--describe-tool", "export_sequence_file");
        Assert.That(JsonNode.Parse(one.Output)!["inputSchema"]!["properties"]!["file_path"], Is.Not.Null);
    }
}
