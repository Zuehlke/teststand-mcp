using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using TestStandMCP.Cli;
using TestStandMCP.Services;
using TestStandMCP.Tools;

namespace TestStandMCP.IntegrationTests.Tests;

/// <summary>Issue #61: the command line against a real engine.</summary>
[TestFixture]
[Category("Cli")]
public class T41_CliTests : TestBase
{
    private string _dir = "";

    [SetUp]
    public void MakeFolder() => _dir = Directory.CreateTempSubdirectory("TS_IntTest_cli_").FullName;

    [TearDown]
    public void DeleteFolder()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* the engine releases handles late */ }
    }

    private TestStandToolRegistry Registry() => new(Ts,
        new SequenceEditorService(NullLogger<SequenceEditorService>.Instance), NullLogger<TestStandToolRegistry>.Instance);

    private async Task<(int Code, string Output, string Log)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var log = new StringWriter();
        int code = await new CliRunner(Registry(), Ts, TextReader.Null, output, log).RunAsync(CliCommand.Parse(args)!);
        return (code, output.ToString(), log.ToString());
    }

    private async Task<string> MakeSequenceFile(string name)
    {
        var path = Path.Combine(_dir, "in", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await Ts.CreateSequenceFileAsync(path);
        await Ts.CloseSequenceFileAsync(path);
        return path;
    }

    [Test]
    public async Task RunSequence_ForwardSlashesInThePath_EndsAsWithBackslashes()
    {
        var seq = (await MakeSequenceFile("slash.seq")).Replace('\\', '/');

        var run = await RunAsync("--call", "run_sequence", "--args",
            JsonSerializer.Serialize(new { sequence_file_path = seq, sequence_name = "Single Pass", timeout_seconds = 30 }));

        Assert.That(run.Output, Does.Contain("\"result\":\"Passed\""), run.Log);
    }

    [Test]
    public async Task Diff_LeavesTheReportOfAnotherServerAlone()
    {
        // The report name was built from the file names, so two servers comparing files of the same names
        // deleted each other's report: "FileDiffer.exe produced no report".
        var first = await MakeSequenceFile("a.seq");
        var second = Path.Combine(_dir, "in", "b.seq");
        File.Copy(first, second);
        var othersReport = Path.Combine(Path.GetTempPath(), "ts_mcp_diff_a_vs_b.xml");
        File.WriteAllText(othersReport, "");
        try
        {
            Assert.That((await Ts.DiffSequenceFilesAsync(first, second)).Identical, Is.True);
            Assert.That(File.Exists(othersReport), Is.True);
        }
        finally { File.Delete(othersReport); }
    }

    [Test]
    public async Task Export_WritesWhatTheToolWrites()
    {
        var seq = await MakeSequenceFile("a.seq");
        var viaTool = Path.Combine(_dir, "tool.json");
        var viaCli = Path.Combine(_dir, "new", "cli.json");
        await Registry().CallToolAsync("export_sequence_file",
            JsonSerializer.SerializeToElement(new { file_path = seq, output_path = viaTool }));

        var run = await RunAsync("export", seq, "--out", viaCli);

        Assert.That(run.Code, Is.EqualTo(CliRunner.Answered), run.Output + run.Log);
        Assert.That(File.ReadAllText(viaCli), Is.EqualTo(File.ReadAllText(viaTool)));
    }

    [Test]
    public async Task Export_OfAFolder_GoesOnAfterABadFile_AndSkipsOnlyWhatIsUnchanged()
    {
        var good = await MakeSequenceFile("a.seq");
        var bad = Path.Combine(_dir, "in", "b.seq");
        File.WriteAllText(bad, "not a sequence file");
        var other = await MakeSequenceFile("sub\\c.seq");
        var output = Path.Combine(_dir, "out");
        var args = new[] { "export", Path.Combine(_dir, "in"), "--out", output, "--state", Path.Combine(_dir, "cache", "state.json") };

        var first = await RunAsync(args);
        Assert.That(first.Code, Is.EqualTo(CliRunner.Failed), first.Output);
        Assert.That(first.Output, Does.Contain("2 exported, 0 unchanged, 1 failed").And.Contain($"FAILED     {bad}"));

        // A failed file is tried again, a changed one and one whose model is gone are written again.
        File.Delete(bad);
        Assert.That((await RunAsync(args)).Output, Does.Contain("0 exported, 2 unchanged, 0 failed"));
        await Ts.InsertSequenceAsync(good, "Added");
        await Ts.SaveSequenceFileAsync(good);
        File.Delete(Path.Combine(output, "sub", "c.seq.model.json"));
        var third = await RunAsync(args);
        Assert.That(third.Output, Does.Contain("2 exported, 0 unchanged, 0 failed"));
        Assert.That(File.ReadAllText(Path.Combine(output, "a.seq.model.json")), Does.Contain("Added"));
        Assert.That(other, Does.Exist);
    }

    [Test]
    public async Task Calls_ShareOneProcess_StopAtTheFirstError_AndNameAnUnsavedChange()
    {
        var seq = await MakeSequenceFile("a.seq");
        string Args(object value) => JsonSerializer.Serialize(value);
        var set = Args(new { lookup_string = "StationGlobals.DoesNotExist_Cli", value = "1" });

        var run = await RunAsync("--call", "get_sequence", "--args", Args(new { file_path = seq, sequence_name = "MainSequence" }),
            "--call", "get_sequence", "--args", Args(new { file_path = seq, sequence_name = "NoSuchSequence" }),
            "--call", "set_property", "--args", set);

        Assert.That(run.Code, Is.EqualTo(CliRunner.Failed), run.Output);
        Assert.That(run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries), Has.Length.EqualTo(2), "the third call must not run");
        Assert.That(run.Log, Does.Contain("[set_property] does not save"));
    }
}
