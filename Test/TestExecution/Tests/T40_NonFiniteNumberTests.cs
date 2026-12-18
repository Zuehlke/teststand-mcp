using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using TestStandMCP.Models;
using TestStandMCP.Services;
using TestStandMCP.Tools;

namespace TestStandMCP.IntegrationTests.Tests;

/// <summary>
/// Issue #58: a NaN / IND / +-INF Number value made System.Text.Json throw, so every tool whose
/// response carried one (open_sequence_file, get_sequence, get_sequence_parameters,
/// get_property_tree, ...) failed as a whole. The responses now carry the TestStand expression
/// constant as a string (<see cref="NonFiniteDoubleConverter"/>).
/// </summary>
[TestFixture]
[Category("NonFinite")]
public class T40_NonFiniteNumberTests : TestBase
{
    private TestStandToolRegistry _registry = null!;
    private ISequenceEditorService _editor  = null!;

    [OneTimeSetUp]
    public void BuildRegistry()
    {
        _editor   = new SequenceEditorService(NullLogger<SequenceEditorService>.Instance);
        _registry = new TestStandToolRegistry(AssemblySetup.Ts, _editor,
            NullLogger<TestStandToolRegistry>.Instance);
    }

    [OneTimeTearDown]
    public void DisposeEditor() => _editor?.Dispose();

    private static string J(string s) => JsonSerializer.Serialize(s);

    private async Task<string> CallOk(string tool, string json)
    {
        var r = await _registry.CallToolAsync(tool, JsonDocument.Parse(json).RootElement);
        Assert.That(r.IsError, Is.False, $"{tool}: {r.Content[0].Text}");
        return r.Content[0].Text;
    }

    // ── Converter (pure) ──────────────────────────────────────────────────────

    [Test]
    public void Converter_WritesConstants_AndKeepsFiniteNumbers()
    {
        var opts = new JsonSerializerOptions { Converters = { new NonFiniteDoubleConverter() } };
        // Bit patterns measured on TestStand 2026 by evaluating NAN and IND; both carry the sign bit.
        double tsNan = BitConverter.Int64BitsToDouble(unchecked((long)0xFFFF000000000001));
        double tsInd = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000000));
        // Boxed in an object graph, as the tool results carry them.
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["nan"] = tsNan, ["ind"] = tsInd,
            ["inf"] = double.PositiveInfinity, ["ninf"] = double.NegativeInfinity,
            ["finite"] = 1.5
        }, opts);
        Assert.That(json, Is.EqualTo(
            "{\"nan\":\"NAN\",\"ind\":\"IND\",\"inf\":\"INF\",\"ninf\":\"-INF\",\"finite\":1.5}"));
    }

    [TestCase("NAN", unchecked((long)0xFFFF000000000001))]
    [TestCase("NaN", unchecked((long)0xFFFF000000000001))]   // TestStand reads NaN as its NAN, not as IND
    [TestCase("ind", unchecked((long)0xFFF8000000000000))]
    [TestCase("+Inf", 0x7FF0000000000000)]
    [TestCase("-INF", unchecked((long)0xFFF0000000000000))]
    [TestCase("Infinity", 0x7FF0000000000000)]
    [TestCase("1.5", 0x3FF8000000000000)]
    public void Parse_AcceptsTestStandConstants(string text, long bits)
    {
        Assert.That(BitConverter.DoubleToInt64Bits(NonFiniteDoubleConverter.Parse(text)), Is.EqualTo(bits));
        // Format/Parse round-trips the exact pattern, which the export model relies on.
        Assert.That(BitConverter.DoubleToInt64Bits(
            NonFiniteDoubleConverter.Parse(NonFiniteDoubleConverter.Format(BitConverter.Int64BitsToDouble(bits)))),
            Is.EqualTo(bits));
    }

    // ── Engine: the constants evaluate to values the converter names back ─────────

    [TestCase("NAN")]
    [TestCase("IND")]
    [TestCase("INF")]
    [TestCase("-INF")]
    public async Task EvaluateExpression_NonFinite_RoundTripsToItsConstant(string constant)
    {
        var doc = JsonDocument.Parse(await CallOk("evaluate_expression",
            $"{{\"expression\":{J(constant)}}}")).RootElement;
        Assert.That(doc.GetProperty("value").GetString(), Is.EqualTo(constant));
    }

    // ── The issue's repro: Number parameters with non-finite defaults ─────────────

    [Test]
    public async Task ReadTools_SucceedOnNonFiniteParameterDefaults()
    {
        await Ts.CreateSequenceFileAsync(TempSeqFile, overwrite: true);
        await Ts.InsertSequenceAsync(TempSeqFile, "subSeq");
        // .NET spellings for the infinities still parse next to the TestStand constants.
        foreach (var (name, value) in new[] { ("p_ind", "IND"), ("p_inf", "Infinity"), ("p_ninf", "-Infinity") })
        {
            await Ts.InsertSequenceParameterAsync(TempSeqFile, "subSeq", name, "Number");
            await Ts.SetPropertyNodeAsync(TempSeqFile, "Parameters", "subSeq", name, "number", null,
                value, null, null, null, createMissingParents: true, save: true);
        }

        var file = J(TempSeqFile);
        var seqArgs = $"{{\"file_path\":{file},\"sequence_name\":\"subSeq\"}}";
        var parms = await CallOk("get_sequence_parameters", seqArgs);
        await CallOk("get_sequence", seqArgs);
        await CallOk("open_sequence_file", $"{{\"file_path\":{file}}}");
        var tree = await CallOk("get_property_tree",
            $"{{\"root\":\"SequenceFile\",\"file_path\":{file},\"sequence_name\":\"subSeq\",\"lookup_string\":\"Parameters\"}}");

        foreach (var text in new[] { parms, tree })
        {
            Assert.That(text, Does.Contain("\"IND\""));
            Assert.That(text, Does.Contain("\"INF\""));
            Assert.That(text, Does.Contain("\"-INF\""));
        }
    }

    // ── Write tools take the constants, and export/import carries them ─────────────

    [Test]
    public async Task WriteTools_AcceptConstants_AndExportImportKeepsThem()
    {
        await Ts.CreateSequenceFileAsync(TempSeqFile, overwrite: true);
        var file = J(TempSeqFile);
        await CallOk("insert_variables_bulk",
            $"{{\"file_path\":{file},\"scope\":\"Parameters\",\"sequence_name\":\"MainSequence\",\"variables\":[" +
            "{\"name\":\"pNan\",\"data_type\":\"number\",\"value\":\"NAN\"}," +
            "{\"name\":\"pInd\",\"data_type\":\"number\",\"value\":\"IND\"}]}");
        await CallOk("insert_local_variable",
            $"{{\"file_path\":{file},\"sequence_name\":\"MainSequence\",\"variable_name\":\"lInf\",\"data_type\":\"number\"}}");
        await CallOk("set_local_variable",
            $"{{\"file_path\":{file},\"sequence_name\":\"MainSequence\",\"variable_name\":\"lInf\",\"value\":\"-INF\"}}");
        await CallOk("set_property_nodes",
            $"{{\"file_path\":{file},\"nodes\":[{{\"scope\":\"FileGlobals\",\"lookup_string\":\"gNan\",\"value_type\":\"number\",\"value\":\"nan\"}}]}}");
        // A FileGlobals bulk insert used to drop 'value' silently.
        await CallOk("insert_variables_bulk",
            $"{{\"file_path\":{file},\"scope\":\"FileGlobals\",\"variables\":[{{\"name\":\"gInd\",\"data_type\":\"number\",\"value\":\"IND\"}}]}}");
        Assert.That(await CallOk("get_file_globals", $"{{\"sequence_file_path\":{file}}}"), Does.Contain("\"value\":\"IND\""));

        void AssertValues(string parms, string locals)
        {
            Assert.That(parms,  Does.Contain("\"name\":\"pNan\"").And.Contain("\"defaultValue\":\"NAN\""));
            Assert.That(parms,  Does.Contain("\"defaultValue\":\"IND\""));
            Assert.That(locals, Does.Contain("\"value\":\"-INF\""));
        }
        var seqArgs = $"{{\"file_path\":{file},\"sequence_name\":\"MainSequence\"}}";
        AssertValues(await CallOk("get_sequence_parameters", seqArgs), await CallOk("get_local_variables", seqArgs));
        Assert.That(await CallOk("get_file_globals", $"{{\"sequence_file_path\":{file}}}"), Does.Contain("\"value\":\"NAN\""));

        // variables='model' writes the values from the model text instead of cloning them.
        var dest = TempSeqFile.Replace(".seq", "_dest.seq");
        try
        {
            await CallOk("export_sequence_file", $"{{\"file_path\":{file}}}");
            await CallOk("create_sequence_file", $"{{\"file_path\":{J(dest)},\"overwrite\":true}}");
            await CallOk("import_sequence_file",
                $"{{\"model_path\":{J(TempSeqFile + ".model.json")},\"dest_file_path\":{J(dest)},\"variables\":\"model\"}}");
            var destArgs = $"{{\"file_path\":{J(dest)},\"sequence_name\":\"MainSequence\"}}";
            AssertValues(await CallOk("get_sequence_parameters", destArgs), await CallOk("get_local_variables", destArgs));
        }
        finally
        {
            try { await Ts.CloseSequenceFileAsync(dest); } catch { }
            foreach (var f in new[] { dest, TempSeqFile + ".model.json", dest + ".import.json" })
                try { System.IO.File.Delete(f); } catch { }
        }
    }

    // ── Results: nested subsequence results, loops, non-finite measurements ─────────

    [Test]
    public async Task ExecutionResults_ReachSubsequenceSteps_WithEveryLoopIteration()
    {
        await Ts.CreateSequenceFileAsync(TempSeqFile, overwrite: true);
        var file = J(TempSeqFile);
        await Ts.InsertSequenceAsync(TempSeqFile, "Sub");
        await Ts.InsertLocalVariableAsync(TempSeqFile, "Sub", "i", "Number", null);
        await CallOk("insert_steps_bulk",
            $"{{\"sequence_file_path\":{file},\"sequence_name\":\"Sub\",\"step_group\":\"Main\",\"steps\":[" +
            "{\"step_name\":\"Loop\",\"step_type\":\"NI_Flow_For\",\"init_expr\":\"Locals.i = 0\",\"expression\":\"Locals.i < 3\",\"increment_expr\":\"Locals.i += 1\"}," +
            "{\"step_name\":\"Measure\",\"step_type\":\"NumericLimitTest\"}," +
            "{\"step_name\":\"EndLoop\",\"step_type\":\"NI_Flow_End\"}," +
            "{\"step_name\":\"LogNan\",\"step_type\":\"NumericLimitTest\"}]}");
        await Ts.SetStepMeasurementAsync(TempSeqFile, "Sub", "Main", "Measure", "Locals.i");
        await Ts.SetNumericLimitsAsync(TempSeqFile, "Sub", "Main", "Measure", 0, 10, "", "GELE");
        await Ts.SetStepMeasurementAsync(TempSeqFile, "Sub", "Main", "LogNan", "NAN");
        await CallOk("set_step_property",
            $"{{\"sequence_file_path\":{file},\"sequence_name\":\"Sub\",\"step_group\":\"Main\",\"step_name\":\"LogNan\",\"property_path\":\"Comp\",\"value\":\"LOG\",\"value_type\":\"string\"}}");
        await CallOk("insert_steps_bulk",
            $"{{\"sequence_file_path\":{file},\"sequence_name\":\"MainSequence\",\"step_group\":\"Main\",\"steps\":[" +
            "{\"step_name\":\"CallSub\",\"step_type\":\"SequenceCall\",\"target_sequence_name\":\"Sub\"}]}");

        var run = await Ts.RunSequenceAsync(TempSeqFile, "SinglePass", null, 60);
        var exec = J(run.ExecutionId);

        // Model callback -> MainSequence -> CallSub -> Sub: three levels below the process model.
        var all = await CallOk("get_execution_results", $"{{\"execution_id\":{exec}}}");
        Assert.That(all, Does.Contain("\"step_name\":\"LogNan\"").And.Contain("\"numeric_value\":\"NAN\""));
        Assert.That(all, Does.Contain("\"sequence_name\":\"Sub\""));

        var measure = JsonDocument.Parse(await CallOk("get_step_result",
            $"{{\"execution_id\":{exec},\"sequence_name\":\"Sub\",\"step_name\":\"Measure\"}}")).RootElement;
        Assert.That(measure.GetProperty("status").GetString(), Is.EqualTo("Passed"));
        Assert.That(measure.GetProperty("occurrence_count").GetInt32(), Is.EqualTo(3));
        Assert.That(measure.GetProperty("occurrences")[2].GetProperty("numeric_value").GetDouble(), Is.EqualTo(2));

        // The sequence name filters: the step does not exist in MainSequence.
        var wrong = await CallOk("get_step_result",
            $"{{\"execution_id\":{exec},\"sequence_name\":\"MainSequence\",\"step_name\":\"Measure\"}}");
        Assert.That(wrong, Does.Contain("not found"));
    }
}
