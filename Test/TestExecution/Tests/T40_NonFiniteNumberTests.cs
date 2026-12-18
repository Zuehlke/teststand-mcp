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
        // double.Parse gives .NET's NaN, whose bits are exactly TestStand's IND.
        foreach (var (name, value) in new[] { ("p_ind", "NaN"), ("p_inf", "Infinity"), ("p_ninf", "-Infinity") })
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
}
