using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using TestStandMCP.Models;
using TestStandMCP.Services;
using TestStandMCP.Tools;
using TS = NationalInstruments.TestStand.Interop.API;

namespace TestStandMCP.IntegrationTests.Tests;

/// <summary>
/// Issue #55: the export model carries every step and sequence property its typed fields do not cover —
/// a custom step type's own config container, an NI_Wait's timeout options, the TS.* settings an author
/// changed, a sequence's entry-point and requirement settings — and the import writes them back.
/// <para>
/// The fixture builds a REAL custom step type (Engine.NewStepType with a <c>Config</c> container that holds
/// a string, a number, a boolean and an enum), because the property an instance inherits from its type is
/// the case the issue is about; a property added to one step instance is covered as well.
/// </para>
/// </summary>
[TestFixture]
[Category("ExportProperties")]
public class T39_ExportStepPropertiesTests : TestBase
{
    // ── Pure filter (no engine) ───────────────────────────────────────────────

    private static ModulePropModel P(string path, string? value, string type = "string", bool? isDefault = null) =>
        new() { Path = path, Value = value, Type = type, IsDefault = isDefault };

    [Test]
    public void DifferingFrom_KeepsOnlyWhatAFreshObjectDoesNotAlreadyHave()
    {
        var template = new[]
        {
            P("TS.UseMutex", "False", "boolean"),
            P("TS.LoopIncrement", "RunState.LoopIndex += 1"),
            P("TS.Scale", "Linear", "enum", isDefault: true),
        };
        var actual = new[]
        {
            P("TS.UseMutex", "False", "boolean"),                 // unchanged → dropped
            P("TS.LoopIncrement", "RunState.LoopIndex += 2"),     // changed value → kept
            P("TS.Scale", "Linear", "enum", isDefault: false),    // same value, now EXPLICIT → kept
            P("TS.Requirements.Links", "1", "array"),             // absent from the template → kept
        };

        var diff = StepCopyPolicy.DifferingFrom(actual, template).Select(p => p.Path).ToList();

        Assert.That(diff, Is.EqualTo(new[] { "TS.LoopIncrement", "TS.Scale", "TS.Requirements.Links" }));
    }

    // ── Fixture helpers ───────────────────────────────────────────────────────

    private string _destFile = "";
    private string _stepTypeName = "";
    private string _enumName = "";

    [SetUp]
    public void MakeNames()
    {
        // The engine refuses a second step type of the same name while one is in memory.
        string id = Guid.NewGuid().ToString("N")[..8];
        _stepTypeName = "Write_Measurement_" + id;
        _enumName     = "ScaleEnum_" + id;
        _destFile = Path.Combine(Path.GetTempPath(),
            $"TS_IntTest_dest_{TestContext.CurrentContext.Test.MethodName}_{Guid.NewGuid():N}.seq");
    }

    [TearDown]
    public void CleanDest()
    {
        try
        {
            if (File.Exists(_destFile))
            {
                try { Ts.CloseSequenceFileAsync(_destFile).GetAwaiter().GetResult(); } catch { }
                File.Delete(_destFile);
            }
            if (File.Exists(_destFile + ".import.json")) File.Delete(_destFile + ".import.json");
        }
        catch { /* best-effort cleanup */ }
    }

    private TS.Engine Engine =>
        (TS.Engine)typeof(TestStandService).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(Ts)!;

    private TS.SequenceFile SeqFile(string path) =>
        (TS.SequenceFile)typeof(TestStandService)
            .GetMethod("GetOrLoadSeqFile", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(Ts, new object[] { path })!;

    /// <summary>
    /// Source file: MainSequence with
    /// <list type="bullet">
    /// <item>"Meas1": the custom type, Config = {CH1, mV, 2.5, True, Log}, plus TS.UseMutex/MutexNameOrRef/
    /// LoopIncrement changed and an instance-only property Extra.Note;</item>
    /// <item>"Wait1": an NI_Wait with its timeout enabled;</item>
    /// <item>sequence settings RTS.EPMenuHint and one Requirements.Links entry.</item>
    /// </list>
    /// </summary>
    private async Task BuildSourceAsync()
    {
        await Ts.CreateSequenceFileAsync(TempSeqFile, overwrite: true, fileFormat: "xml");
        await Ts.CreateEnumAsync(TempSeqFile, _enumName,
            new List<EnumValueInfo> { new() { Name = "Linear", Value = 0 }, new() { Name = "Log", Value = 1 } });

        var sf  = SeqFile(TempSeqFile);
        var eng = Engine;
        TS.StepType st = eng.NewStepType();
        st.Name = _stepTypeName;
        var stPo = st.AsPropertyObject();
        stPo.NewSubProperty("Config", TS.PropertyValueTypes.PropValType_Container, false, "", 0);
        stPo.NewSubProperty("Config.ChannelName", TS.PropertyValueTypes.PropValType_String, false, "", 0);
        stPo.NewSubProperty("Config.Unit", TS.PropertyValueTypes.PropValType_String, false, "", 0);
        stPo.NewSubProperty("Config.Factor", TS.PropertyValueTypes.PropValType_Number, false, "", 0);
        stPo.NewSubProperty("Config.Enabled", TS.PropertyValueTypes.PropValType_Boolean, false, "", 0);
        stPo.NewSubProperty("Config.Scale", TS.PropertyValueTypes.PropValType_NamedType, false, _enumName, 0);
        var tul = sf.AsPropertyObjectFile().TypeUsageList;
        tul.InsertType(st.AsPropertyObject(), tul.NumTypes, TS.TypeCategories.TypeCategory_StepTypes);

        await Ts.InsertStepAsync(TempSeqFile, "MainSequence", "Main", _stepTypeName, "Meas1", adapterName: "None");
        await Ts.InsertStepAsync(TempSeqFile, "MainSequence", "Main", "NI_Wait", "Wait1");

        async Task Set(string step, string path, string value, string type) =>
            await Ts.SetStepPropertyAsync(TempSeqFile, "MainSequence", "Main", step, path, value, type, save: false);
        await Set("Meas1", "Config.ChannelName", "CH1", "string");
        await Set("Meas1", "Config.Unit", "mV", "string");
        await Set("Meas1", "Config.Factor", "2.5", "number");
        await Set("Meas1", "Config.Enabled", "True", "boolean");
        await Set("Meas1", "Config.Scale", "Log", "string");
        await Set("Meas1", "TS.UseMutex", "True", "boolean");
        await Set("Meas1", "TS.MutexNameOrRef", "\"M1\"", "string");
        await Set("Meas1", "TS.LoopIncrement", "RunState.LoopIndex += 2", "string");
        await Ts.CreateStepPropertyAsync(TempSeqFile, "MainSequence", "Main", "Meas1",
            "Extra", "container", save: false);
        await Ts.CreateStepPropertyAsync(TempSeqFile, "MainSequence", "Main", "Meas1",
            "Extra.Note", "string", value: "instance only", save: false);
        await Set("Wait1", "TimeoutEnabled", "True", "boolean");
        await Set("Wait1", "TimeoutExpr", "5", "string");
        await Ts.SetStepCommentAsync(TempSeqFile, "MainSequence", "Main", "Meas1", "a step comment");

        var seqPo = sf.GetSequenceByName("MainSequence").AsPropertyObject();
        seqPo.SetValString("RTS.EPMenuHint", 0, "menu hint");
        var links = seqPo.GetPropertyObject("Requirements.Links", 0);
        links.SetNumElements(1, 0);
        seqPo.SetValString("Requirements.Links[0]", 0, "REQ-42");

        await Ts.SaveSequenceFileAsync(TempSeqFile);
    }

    private static Dictionary<string, ModulePropModel> ByPath(IEnumerable<ModulePropModel>? list) =>
        (list ?? Enumerable.Empty<ModulePropModel>()).ToDictionary(p => p.Path);

    // ── Export ────────────────────────────────────────────────────────────────

    [Test]
    public async Task Export_CustomStepTypeConfig_IsInTheModel_WithItsEnumByName()
    {
        await BuildSourceAsync();

        var model = await Ts.ExportSequenceFileAsync(TempSeqFile);
        var meas  = model.Sequences.Single(s => s.Name == "MainSequence").Steps.Single(s => s.Name == "Meas1");
        var props = ByPath(meas.Properties);

        Assert.Multiple(() =>
        {
            Assert.That(props["Config.ChannelName"].Value, Is.EqualTo("CH1"));
            Assert.That(props["Config.Unit"].Value, Is.EqualTo("mV"));
            Assert.That(props["Config.Factor"].Value, Is.EqualTo("2.5"));
            Assert.That(props["Config.Factor"].Type, Is.EqualTo("number"));
            Assert.That(props["Config.Enabled"].Value, Is.EqualTo("True"));
            Assert.That(props["Config.Scale"].Type, Is.EqualTo("enum"));
            Assert.That(props["Config.Scale"].Value, Is.EqualTo("Log"), "an enum must not read back empty");
            Assert.That(props["Config.Scale"].Ordinal, Is.EqualTo(1));
            Assert.That(props["Extra.Note"].Value, Is.EqualTo("instance only"));
        });
    }

    [Test]
    public async Task Export_TsSettings_OnlyThoseThatDifferFromAFreshStep()
    {
        await BuildSourceAsync();

        var model = await Ts.ExportSequenceFileAsync(TempSeqFile);
        var meas  = model.Sequences.Single().Steps.Single(s => s.Name == "Meas1");
        var ts    = meas.Properties!.Where(p => p.Path.StartsWith("TS.", StringComparison.Ordinal))
                        .Select(p => p.Path).ToList();

        // Exactly the three that were changed: no defaults (LoopInitialize, SwitchEnabled, ...), nothing a
        // typed field already carries (PreCond, LoadOpt, ...), no identity (Id) and no module (SData).
        Assert.That(ts, Is.EquivalentTo(new[] { "TS.UseMutex", "TS.MutexNameOrRef", "TS.LoopIncrement" }));
    }

    [Test]
    public async Task Export_NiWaitOptions_AreListed_ButNotTheModelledWaitTime()
    {
        await BuildSourceAsync();

        var model = await Ts.ExportSequenceFileAsync(TempSeqFile);
        var wait  = model.Sequences.Single().Steps.Single(s => s.Name == "Wait1");
        var props = ByPath(wait.Properties);

        Assert.Multiple(() =>
        {
            Assert.That(props["TimeoutEnabled"].Value, Is.EqualTo("True"));
            Assert.That(props["TimeoutExpr"].Value, Is.EqualTo("5"));
            Assert.That(props, Does.ContainKey("ErrorOnTimeout"), "step-type config is listed in full");
            Assert.That(props, Does.Not.ContainKey("TimeExpr"), "TimeExpr is Module.WaitTimeExpression");
            Assert.That(props.Keys.Any(k => k.StartsWith("Result", StringComparison.Ordinal)), Is.False);
        });
    }

    [Test]
    public async Task Export_SequenceSettings_OnlyThoseThatDifferFromAFreshSequence()
    {
        await BuildSourceAsync();

        var model = await Ts.ExportSequenceFileAsync(TempSeqFile);
        var props = ByPath(model.Sequences.Single().Properties);

        Assert.Multiple(() =>
        {
            Assert.That(props["RTS.EPMenuHint"].Value, Is.EqualTo("menu hint"));
            Assert.That(props["Requirements.Links"].Type, Is.EqualTo("array"));
            Assert.That(props["Requirements.Links"].Value, Is.EqualTo("1"));
            Assert.That(props["Requirements.Links[0]"].Value, Is.EqualTo("REQ-42"));
            Assert.That(props, Does.Not.ContainKey("RTS.EPEnabledExpr"), "a default must not be listed");
            Assert.That(props, Does.Not.ContainKey("RecordResults"), "carried by DisableResults");
        });
    }

    [Test]
    public async Task Export_UntouchedSequence_CarriesNoProperties()
    {
        await Ts.CreateSequenceFileAsync(TempSeqFile, overwrite: true);
        var model = await Ts.ExportSequenceFileAsync(TempSeqFile);
        Assert.That(model.Sequences.Single().Properties, Is.Null);
    }

    // ── copy_step_module ──────────────────────────────────────────────────────

    [TestCase(false)]
    [TestCase(true)]
    public async Task CopyStepModule_CopiesTheStepTypeConfig_OnlyWhenAsked(bool includeStepConfig)
    {
        await BuildSourceAsync();
        await Ts.CreateSequenceFileAsync(_destFile, overwrite: true);
        await Ts.InsertStepAsync(_destFile, "MainSequence", "Main", _stepTypeName, "Copy1", adapterName: "None");

        var res = await Ts.CopyStepModuleAsync(TempSeqFile, "MainSequence", "Main", "Meas1",
            _destFile, "MainSequence", "Main", "Copy1", includeUnmodelledStepConfig: includeStepConfig);
        var copied = (List<string>)res["copiedPaths"];
        var step = SeqFile(_destFile).GetSequenceByName("MainSequence")
            .GetStep(0, TS.StepGroups.StepGroup_Main).AsPropertyObject();

        if (includeStepConfig)
            Assert.Multiple(() =>
            {
                Assert.That(step.GetValString("Config.ChannelName", 0), Is.EqualTo("CH1"));
                Assert.That(step.GetValString("Config.Scale", 128), Is.EqualTo("Log"));
                Assert.That(step.GetValBoolean("TS.UseMutex", 0), Is.True);
                Assert.That(step.GetValString("Extra.Note", 0), Is.EqualTo("instance only"));
                Assert.That((List<string>)res["warnings"], Is.Empty);
            });
        else
            Assert.That(step.GetValString("Config.ChannelName", 0), Is.Empty,
                "the default copy stays the module plus the fixed config paths: " + string.Join(",", copied));

        var audit = await Ts.AuditTypeConsistencyAsync(_destFile, TempSeqFile);
        Assert.That(audit.ErrorCount, Is.Zero);
    }

    // ── Import round trip ─────────────────────────────────────────────────────

    private async Task<FileDifferReport> RoundTripAsync(SequenceFileModel model, string modules)
    {
        await Ts.CreateSequenceFileAsync(_destFile, overwrite: true);
        var outcome = await Ts.ImportSequenceFileAsync(model, _destFile, modules: modules, variables: modules);
        foreach (var w in outcome.Warnings) TestContext.WriteLine("WARN " + w);
        var diff = await Ts.DiffSequenceFilesAsync(TempSeqFile, _destFile);
        foreach (var c in diff.Changes.Take(40))
            TestContext.WriteLine($"  [{c.ChangeType}] {c.Path} > {c.Name}: '{c.File1Value}' vs '{c.File2Value}'");
        Assert.That(outcome.Warnings, Is.Empty, "the import should apply every property");
        return diff;
    }

    [TestCase("model")]   // the path issue #55 is about: nothing is cloned, the model alone rebuilds the step
    [TestCase("copy")]    // the default: the source is cloned, the list is informational
    public async Task Import_RebuildsTheFile_Identical(string modules)
    {
        await BuildSourceAsync();
        var model = await Ts.ExportSequenceFileAsync(TempSeqFile);

        var diff = await RoundTripAsync(model, modules);
        var dest = await Ts.ExportSequenceFileAsync(_destFile);
        Assert.That(dest.Sequences.Select(s => s.Name), Is.EqualTo(new[] { "MainSequence" }));

        Assert.That(diff.Identical, Is.True, $"modules='{modules}' must rebuild the file without differences");
        var audit = await Ts.AuditTypeConsistencyAsync(_destFile, TempSeqFile);
        Assert.That(audit.ErrorCount, Is.Zero, "a by-value write must not register a type twice");
    }

    [Test]
    public async Task Import_ModelWithMainSequence_ReplacesTheEmptyDefault_InsteadOfAddingASecond()
    {
        // create_sequence_file always makes an empty MainSequence; InsertSequence does not replace it, it
        // adds a second one. Before the fix the rebuild held two 'MainSequence's and no warning said so.
        await Ts.CreateSequenceFileAsync(TempSeqFile, overwrite: true);
        await Ts.InsertStepAsync(TempSeqFile, "MainSequence", "Main", "Statement", "S1");
        var model = await Ts.ExportSequenceFileAsync(TempSeqFile);

        await Ts.CreateSequenceFileAsync(_destFile, overwrite: true);
        var outcome = await Ts.ImportSequenceFileAsync(model, _destFile);

        var dest = await Ts.ExportSequenceFileAsync(_destFile);
        Assert.Multiple(() =>
        {
            Assert.That(dest.Sequences.Select(s => s.Name), Is.EqualTo(new[] { "MainSequence" }));
            Assert.That(dest.Sequences[0].Steps.Select(s => s.Name), Is.EqualTo(new[] { "S1" }));
            Assert.That(outcome.Warnings, Is.Empty);
        });
    }

    [Test]
    public async Task Import_SkipsASequenceTheDestinationAlreadyHolds_AndWarns()
    {
        await Ts.CreateSequenceFileAsync(TempSeqFile, overwrite: true);
        await Ts.InsertStepAsync(TempSeqFile, "MainSequence", "Main", "Statement", "FromModel");
        var model = await Ts.ExportSequenceFileAsync(TempSeqFile);

        await Ts.CreateSequenceFileAsync(_destFile, overwrite: true);
        await Ts.InsertStepAsync(_destFile, "MainSequence", "Main", "Statement", "Existing");
        var outcome = await Ts.ImportSequenceFileAsync(model, _destFile);

        var dest = await Ts.ExportSequenceFileAsync(_destFile);
        Assert.Multiple(() =>
        {
            Assert.That(dest.Sequences.Select(s => s.Name), Is.EqualTo(new[] { "MainSequence" }),
                "a clash is skipped, not imported as a second sequence");
            Assert.That(dest.Sequences[0].Steps.Select(s => s.Name), Is.EqualTo(new[] { "Existing" }),
                "content in the destination must be left untouched");
            Assert.That(outcome.DefaultMainSequenceRemoved, Is.False);
            Assert.That(outcome.Warnings, Has.Some.Contains("already has a sequence of that name"));
        });
    }

    [Test]
    public async Task Import_ModelMode_TakesAnEditedValueFromTheModel()
    {
        await BuildSourceAsync();
        var model = await Ts.ExportSequenceFileAsync(TempSeqFile);
        var meas  = model.Sequences.Single().Steps.Single(s => s.Name == "Meas1");
        meas.Properties!.Single(p => p.Path == "Config.ChannelName").Value = "CH2";
        meas.Properties!.Single(p => p.Path == "Config.Scale").Value = "Linear";

        await Ts.CreateSequenceFileAsync(_destFile, overwrite: true);
        var outcome = await Ts.ImportSequenceFileAsync(model, _destFile, modules: "model", variables: "model");
        Assert.That(outcome.Warnings, Is.Empty);

        var step = SeqFile(_destFile).GetSequenceByName("MainSequence")
            .GetStep(0, TS.StepGroups.StepGroup_Main).AsPropertyObject();
        Assert.Multiple(() =>
        {
            Assert.That(step.GetValString("Config.ChannelName", 0), Is.EqualTo("CH2"));
            Assert.That(step.GetValString("Config.Scale", 128 /* CoerceToString */), Is.EqualTo("Linear"));
        });
    }
}
