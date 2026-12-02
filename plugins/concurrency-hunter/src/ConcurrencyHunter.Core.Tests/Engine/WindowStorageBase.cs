using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using Xunit;
using Xunit.Abstractions;

namespace ConcurrencyHunter.Core.Tests.Engine;

/// <summary>Whether the two sites of a finding race on its storage on .NET, on the reachable branches of the probe.</summary>
[JsonConverter(typeof(StorageRaceConverter))]
internal enum StorageRace
{
    /// <summary>Both sites access the storage the identity names and one of them writes; written <c>real</c>.</summary>
    Real,

    /// <summary>The sites do not race on that storage; written <c>false</c>.</summary>
    False,

    /// <summary>The probe does not decide it; written <c>undecided</c>.</summary>
    Undecided
}

/// <summary>Reads <see cref="StorageRace"/> from a single JSON string that is exactly <c>real</c>, <c>false</c> or <c>undecided</c>,
/// and writes it so. Anything else does not load: another token (a number, <c>null</c>), another word, an empty string, another
/// case, spaces around the word, or several names joined by a comma.</summary>
internal sealed class StorageRaceConverter : JsonConverter<StorageRace>
{
    private static readonly Dictionary<string, StorageRace> Races = new(StringComparer.Ordinal)
    {
        ["real"] = StorageRace.Real,
        ["false"] = StorageRace.False,
        ["undecided"] = StorageRace.Undecided
    };

    /// <summary>Accepts the null token too, so that it reaches <see cref="Read"/> and is refused there.</summary>
    public override bool HandleNull => true;

    /// <summary>Reads a race written exactly as one of its three names.</summary>
    /// <param name="reader">The reader, at the race's token.</param>
    /// <param name="typeToConvert">The type to convert, <see cref="StorageRace"/>.</param>
    /// <param name="options">The serializer options.</param>
    public override StorageRace Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && reader.GetString() is { } name && Races.TryGetValue(name, out var race)
            ? race
            : throw new JsonException($"a race is one of {string.Join(", ", Races.Keys)}, written as a string");

    /// <summary>Writes a race as its name.</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="value">The race.</param>
    /// <param name="options">The serializer options.</param>
    public override void Write(Utf8JsonWriter writer, StorageRace value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Races.Single(race => race.Value == value).Key);
}

/// <summary>The label of a finding of a probe, by its storage, its sites and its rule, whatever name it is shown under.</summary>
/// <param name="Identity">The resource identity of the finding.</param>
/// <param name="Sites">The two sides' sites, as the third part of a site-qualified finding writes them.</param>
/// <param name="Rule">The finding's rule, such as <c>DCA1001</c>.</param>
/// <param name="Race">Whether the sites race on that storage on .NET.</param>
/// <param name="Names">The resource names the finished version may show the storage under (ADR 0045).</param>
/// <param name="Why">What .NET does at the two sites.</param>
/// <param name="Storage">For a real label only, the storage the two sites race on on .NET, in the notation of <paramref name="Names"/>
/// as the finished version names it without the depth bound. It describes the race and tells no two races apart: a race is its sites
/// and its rule, so two real labels of a probe with the same sites and rule name one race under two identities.</param>
internal sealed record StorageLabel(string Identity, string Sites, string Rule, StorageRace Race, string[] Names, string Why,
                                    string? Storage = null);

/// <summary>A name today's answer shows a finding under in place of one its label allows.</summary>
/// <param name="Name">The name shown.</param>
/// <param name="Cause">What keeps the finished name from being shown: <c>issue &lt;n&gt;</c> or <c>TD-&lt;nnn&gt;</c>.</param>
internal sealed record InterimName(string Name, string Cause);

/// <summary>The state of a label against today's answer of its probe, keyed like the label. Each field excuses something today's
/// answer shows, and one that excuses nothing is refused.</summary>
/// <param name="Identity">The resource identity of the label.</param>
/// <param name="Sites">The sites of the label.</param>
/// <param name="Rule">The rule of the label.</param>
/// <param name="Cause">Why today's answer gives a finding the label calls false or undecided.</param>
/// <param name="Interim">The name today's answer shows the finding under in place of one the label allows.</param>
/// <param name="Missed">The issue that tracks why today's answer does not give the race a real label names; the race is named in
/// <see cref="WindowStorageBase.AcceptedLosses"/>.</param>
internal sealed record StorageNote(string Identity, string Sites, string Rule, string? Cause = null, InterimName? Interim = null,
                                   string? Missed = null);

/// <summary>What the judging of one probe reads.</summary>
/// <param name="Base">The probe's findings in the base.</param>
/// <param name="Answer">The probe's findings today, each as often as the analysis gives it.</param>
/// <param name="Labels">The labels of the probe: the base's and those of findings the base lacks.</param>
/// <param name="Notes">The notes of the probe.</param>
internal sealed record ProbeState(string[] Base, string[] Answer, StorageLabel[] Labels, StorageNote[] Notes);

/// <summary>A race the owner accepted the state may miss.</summary>
/// <param name="Family">The class that owns the probe.</param>
/// <param name="Probe">The probe's name.</param>
/// <param name="Sites">The race's sites.</param>
/// <param name="Rule">The race's rule.</param>
internal sealed record AcceptedLoss(string Family, string Probe, string Sites, string Rule);

/// <summary>A finding of the base that today's answer of its probe does not give.</summary>
/// <param name="Family">The class that owns the probe.</param>
/// <param name="Probe">The probe's name.</param>
/// <param name="Finding">The finding in the base's format.</param>
/// <param name="Label">The finding's label.</param>
/// <param name="RaceGiven">Whether today's answer gives the label's race under another key; false for a label that is not real.</param>
/// <param name="Missed">Whether a note says the label's race is missed.</param>
internal sealed record RemovedFinding(string Family, string Probe, string Finding, StorageLabel Label, bool RaceGiven, bool Missed);

/// <summary>The window storage base covers the three families of window probes exactly, its labels are whole, and the checks over
/// it refuse what they must.</summary>
/// <param name="output">The test's output, where the list of removed findings is printed.</param>
public sealed class WindowStorageBaseTests(ITestOutputHelper output)
{
    private const string SPAN_READ = "span-read";
    private const string NO_FINDING_PROBE = "as-memory-window-against-another-cell";
    private const string RACE = nameof(StorageLabel.Race);

    /// <summary>The base records each probe of the three classes, 48, 94 and 55, and no other, on a named engine commit.</summary>
    [Fact]
    public void Base_records_every_probe_of_the_three_families()
    {
        var families = new Dictionary<string, TheoryData<string>>
        {
            [nameof(WindowFieldProbeTests)] = WindowFieldProbeTests.Names(),
            [nameof(WindowHeapProbeTests)] = WindowHeapProbeTests.Names(),
            [nameof(MemoryWindowProbeTests)] = MemoryWindowProbeTests.Names()
        };

        Assert.Matches("^[0-9a-f]{40}$", WindowStorageBase.Engine);
        Assert.Equal(families.Keys.Order(StringComparer.Ordinal), WindowStorageBase.Probes.Keys.Order(StringComparer.Ordinal));
        foreach (var (family, names) in families)
            Assert.Equal(((IEnumerable<object[]>)names).Select(row => (string)row[0]).Order(StringComparer.Ordinal),
                         WindowStorageBase.Probes[family].Keys.Order(StringComparer.Ordinal));
        Assert.Equal([48, 94, 55], families.Keys.Select(family => WindowStorageBase.Probes[family].Count));
    }

    /// <summary>The labels of the base are whole (<see cref="WindowStorageBase.AssertWhole"/>) and cover its 162 findings.</summary>
    [Fact]
    public void Every_finding_of_the_base_has_one_label()
    {
        WindowStorageBase.AssertWhole(WindowStorageBase.Parse(WindowStorageBase.Text));
        Assert.Equal(162, WindowStorageBase.Probes.Values.Sum(probes => probes.Values.Sum(findings => findings.Length)));
    }

    /// <summary>A label of <c>span-read</c> copied into a probe whose base has no finding leaves that probe with a label of no finding
    /// of its own, and the base is not whole.</summary>
    [Fact]
    public void A_label_of_no_finding_is_refused()
    {
        var text = JsonNode.Parse(WindowStorageBase.Text)!;
        var labels = text["Labels"]![nameof(MemoryWindowProbeTests)]!.AsObject();
        Assert.Empty(WindowStorageBase.Probes[nameof(MemoryWindowProbeTests)][NO_FINDING_PROBE]);
        labels[NO_FINDING_PROBE] = new JsonArray(labels[SPAN_READ]![0]!.DeepClone());

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WindowStorageBase.AssertWhole(WindowStorageBase.Parse(text.ToJsonString())));
    }

    /// <summary>A probe named twice in one family of the labels does not load, whichever of its two label lists would have won; the
    /// same text with the probe named once loads.</summary>
    [Fact]
    public void A_probe_named_twice_does_not_load()
    {
        var label = JsonNode.Parse(WindowStorageBase.Text)!["Labels"]![nameof(MemoryWindowProbeTests)]![SPAN_READ]![0]!.ToJsonString();
        var falseLabel = label.Replace("\"real\"", "\"false\"", StringComparison.Ordinal);
        string Base(string labels) =>
            "{\"Engine\":\"" + WindowStorageBase.Engine + "\",\"Format\":\"f\",\"Probes\":{},\"Labels\":{\"" + nameof(MemoryWindowProbeTests) +
            "\":{" + labels + "}}}";

        Assert.Single(WindowStorageBase.Parse(Base($"\"{SPAN_READ}\":[{label}]")).Labels[nameof(MemoryWindowProbeTests)]);
        Assert.Throws<JsonException>(() => WindowStorageBase.Parse(Base($"\"{SPAN_READ}\":[{label}],\"{SPAN_READ}\":[{falseLabel}]")));
    }

    /// <summary>A label of <c>span-read</c> without its race does not load: no race is taken by default.</summary>
    [Fact]
    public void A_label_without_its_race_does_not_load()
    {
        var label = SpanReadLabel();

        Assert.True(label.Remove(RACE));
        Assert.Throws<JsonException>(() => WindowStorageBase.Deserialize<StorageLabel>(label.ToJsonString()));
    }

    /// <summary>The races a label may not be written with, as JSON tokens: names joined by a comma, numbers and strings holding
    /// numbers, another word, an empty string, <c>null</c>, another case and spaces around a name.</summary>
    public static TheoryData<string> RacesNotNamedExactly() =>
    [
        "\"real, false\"", "\"false, undecided\"", "\"real,false\"", "0", "17", "\"0\"", "\"17\"", "\"maybe\"", "\"\"", "null",
        "\"Real\"", "\"FALSE\"", "\" real\"", "\"real \"", "true"
    ];

    /// <summary>A label of <c>span-read</c> whose race is written as anything but one of the three names does not load.</summary>
    /// <param name="race">The race as a JSON token.</param>
    [Theory]
    [MemberData(nameof(RacesNotNamedExactly))]
    public void A_race_not_named_exactly_does_not_load(string race)
    {
        var label = SpanReadLabel();
        label[RACE] = JsonNode.Parse(race);

        Assert.Throws<JsonException>(() => WindowStorageBase.Deserialize<StorageLabel>(label.ToJsonString()));
    }

    /// <summary>A label of <c>span-read</c> loads with each of the three names of a race, and writes it back as that name.</summary>
    /// <param name="name">The race's name.</param>
    /// <param name="race">The member of <see cref="StorageRace"/> it names.</param>
    [Theory]
    [InlineData("real", nameof(StorageRace.Real))]
    [InlineData("false", nameof(StorageRace.False))]
    [InlineData("undecided", nameof(StorageRace.Undecided))]
    public void A_race_named_exactly_loads(string name, string race)
    {
        var label = SpanReadLabel();
        label[RACE] = name;

        var loaded = WindowStorageBase.Deserialize<StorageLabel>(label.ToJsonString());
        Assert.Equal(race, loaded.Race.ToString());
        Assert.Equal($"\"{name}\"", JsonSerializer.Serialize(loaded.Race));
    }

    private static JsonObject SpanReadLabel() =>
        JsonNode.Parse(WindowStorageBase.Text)!["Labels"]![nameof(MemoryWindowProbeTests)]![SPAN_READ]![0]!.AsObject();

    /// <summary>On the fixed state of <c>span-read</c> in the base, its one finding passes the check against the pinned answer and the
    /// same finding given twice fails it: the check counts each finding as often as it is given. The input is the base's, not today's
    /// analysis, so the test stays when an engine change moves the probe's answer.</summary>
    [Fact]
    public void An_extra_copy_of_a_finding_fails_the_base()
    {
        var state = BaseState(MEMORY, SPAN_READ);
        var finding = Assert.Single(state.Base);

        WindowStorageBase.AssertAnswersAs(state, [finding]);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WindowStorageBase.AssertAnswersAs(state, [finding, finding]));
    }

    /// <summary>The stored state passes the whole check, and the base's 115 real labels each name their storage.</summary>
    [Fact]
    public void The_stored_state_passes_the_judging()
    {
        Assert.Empty(WindowStorageBase.Check(WindowStorageBase.Record, WindowStorageBase.State, WindowStorageBase.AcceptedLosses));
        Assert.Equal(115, WindowStorageBase.Record.Labels.Values.Sum(probes => probes.Values.Sum(labels => labels.Count(label => label.Storage is not null))));
    }

    /// <summary>The record answers to the checksum the code pins.</summary>
    [Fact]
    public void The_record_answers_to_its_pinned_checksum() =>
        Assert.Equal(WindowStorageBase.BASE_CHECKSUM, WindowStorageBase.Checksum(WindowStorageBase.Record));

    /// <summary>The edits of the record its checksum must see: a finding, the order of a probe's findings, the engine, and a label's
    /// identity, sites, rule, race, storage and names.</summary>
    public static TheoryData<string> RecordEdits() =>
        ["finding", "order", "engine", "identity", "sites", "rule", "race", "storage", "names"];

    /// <summary>Each edit of the record, made on a copy of its text, changes its checksum, so no edit of the data alone can weaken
    /// the base.</summary>
    /// <param name="edit">The edit.</param>
    [Theory]
    [MemberData(nameof(RecordEdits))]
    public void A_change_of_the_record_changes_its_checksum(string edit)
    {
        var text = JsonNode.Parse(WindowStorageBase.Text)!;
        var probes = text["Probes"]![nameof(MemoryWindowProbeTests)]!;
        var label = text["Labels"]![nameof(MemoryWindowProbeTests)]![SPAN_READ]![0]!;
        switch (edit)
        {
            case "finding":
                probes[SPAN_READ]![0] = probes[SPAN_READ]![0]!.GetValue<string>() + " ";
                break;
            case "order":
                var findings = probes[MEMORY_CONSTRUCTOR_WINDOW]!.AsArray();
                var first = findings[0]!.GetValue<string>();
                findings[0] = findings[1]!.GetValue<string>();
                findings[1] = first;
                break;
            case "engine":
                text["Engine"] = new string('0', 40);
                break;
            case "identity":
                label[nameof(StorageLabel.Identity)] = label[nameof(StorageLabel.Identity)]!.GetValue<string>() + "x";
                break;
            case "sites":
                label[nameof(StorageLabel.Sites)] = label[nameof(StorageLabel.Sites)]!.GetValue<string>() + "x";
                break;
            case "rule":
                label[nameof(StorageLabel.Rule)] = "DCA1002";
                break;
            case "race":
                label[RACE] = "false";
                break;
            case "storage":
                label[nameof(StorageLabel.Storage)] = "_cells.[1]";
                break;
            case "names":
                label[nameof(StorageLabel.Names)]!.AsArray().Add("_other.[1]");
                break;
        }

        Assert.NotEqual(WindowStorageBase.BASE_CHECKSUM, WindowStorageBase.Checksum(WindowStorageBase.Parse(text.ToJsonString())));
    }

    /// <summary>A change of the prose of the format or of a label's reason, or of the layout of the text, keeps the checksum.</summary>
    [Fact]
    public void A_change_of_prose_or_layout_keeps_the_checksum()
    {
        var text = JsonNode.Parse(WindowStorageBase.Text)!;
        text["Format"] = "another format";
        text["Labels"]![nameof(MemoryWindowProbeTests)]![SPAN_READ]![0]![nameof(StorageLabel.Why)] = "another reason";

        Assert.Equal(WindowStorageBase.BASE_CHECKSUM, WindowStorageBase.Checksum(WindowStorageBase.Parse(text.ToJsonString())));
        Assert.Equal(WindowStorageBase.BASE_CHECKSUM,
                     WindowStorageBase.Checksum(WindowStorageBase.Parse(WindowStorageBase.Text.ReplaceLineEndings("\n"))));
    }

    /// <summary>A note that says the race of <c>span-read</c> is missed, with the finding gone from its answer, passes the judging of
    /// the probe but not the whole check until the race is named among the accepted losses; a race named there that no note misses
    /// fails it too.</summary>
    [Fact]
    public void A_missed_race_takes_its_race_in_the_code()
    {
        var finding = Assert.Single(WindowStorageBase.Probes[MEMORY][SPAN_READ]);
        var state = Missing(MEMORY, SPAN_READ, finding);
        var accepted = Accepted(MEMORY, SPAN_READ, finding);

        Assert.Empty(WindowStorageBase.Judge(WindowStorageBase.StateOf(WindowStorageBase.Record, state, MEMORY, SPAN_READ)));
        Assert.Equal([WindowStorageBase.LOSS_NOT_ACCEPTED], CheckOf(state));
        Assert.Empty(WindowStorageBase.Check(WindowStorageBase.Record, state, accepted));
        Assert.Equal([WindowStorageBase.ACCEPTED_LOSS_WITHOUT_A_MISS],
                     WindowStorageBase.Checks(WindowStorageBase.Check(WindowStorageBase.Record, BaseAnswers.Value, accepted)));
    }

    /// <summary>A loss accepted for the race of one array of <c>field-of-two-arrays</c> does not cover the race of the other: moving the
    /// miss to the other race by an edit of the data fails the whole check.</summary>
    [Fact]
    public void An_accepted_loss_does_not_move_to_another_race()
    {
        var findings = WindowStorageBase.Probes[FIELD][FIELD_OF_TWO_ARRAYS];
        var cells = Single(findings, "Registry.#ctor#0|");
        var other = Single(findings, "Registry.#ctor#2|");
        var accepted = Accepted(FIELD, FIELD_OF_TWO_ARRAYS, cells);

        Assert.Empty(WindowStorageBase.Check(WindowStorageBase.Record, Missing(FIELD, FIELD_OF_TWO_ARRAYS, cells), accepted));
        Assert.Equal(new[] { WindowStorageBase.LOSS_NOT_ACCEPTED, WindowStorageBase.ACCEPTED_LOSS_WITHOUT_A_MISS }.Order(StringComparer.Ordinal),
                     WindowStorageBase.Checks(WindowStorageBase.Check(WindowStorageBase.Record, Missing(FIELD, FIELD_OF_TWO_ARRAYS, other), accepted))
                                      .Order(StringComparer.Ordinal));
    }

    /// <summary>A miss is written as the issue that tracks it: a declared limit or another form is refused.</summary>
    [Fact]
    public void A_miss_names_its_issue()
    {
        var state = BaseState(MEMORY, SPAN_READ);
        var finding = Assert.Single(state.Base);

        AssertPasses(state with { Answer = [], Notes = [Note(finding, missed: "issue 494")] });
        AssertFailsOnly(state with { Answer = [], Notes = [Note(finding, missed: "TD-034")] }, WindowStorageBase.MISS_WITHOUT_AN_ISSUE);
        AssertFailsOnly(state with { Answer = [], Notes = [Note(finding, missed: "issue 0494")] }, WindowStorageBase.MISS_WITHOUT_AN_ISSUE);
    }

    /// <summary>The four probes whose real pair .NET makes on cell 1 alone, while the base names it by a range or the unknown cell.</summary>
    public static TheoryData<string> CellOneProbes() =>
        ["window-index-moving-with-the-iteration", "span-index-inside-the-window", "windows-at-two-starts-in-one-iteration",
         "array-index-and-window-in-one-iteration"];

    /// <summary>The real pair of each probe that .NET makes on cell 1 may come under the identity of cell 1 with a label of the same
    /// race, and not beside the finding the base gives.</summary>
    /// <param name="probe">The probe of <see cref="MemoryWindowProbeTests"/>.</param>
    [Theory]
    [MemberData(nameof(CellOneProbes))]
    public void An_exact_cell_takes_the_place_of_a_range_in_one_race(string probe)
    {
        var state = BaseState(MEMORY, probe);
        var real = Assert.Single(state.Base, finding => LabelOf(state, finding).Race == StorageRace.Real);
        var parts = real.Split(PART);
        var exact = Renamed(string.Join(PART, parts[0], CELL_ONE, parts[2]), "_cells.[1]");
        var withExact = state with { Labels = [.. state.Labels, Label(exact, StorageRace.Real, "_cells.[1]", "_cells.[1]")] };

        AssertPasses(withExact with { Answer = [.. state.Base.Where(finding => finding != real), exact] });
        AssertFailsOnly(withExact with { Answer = [.. state.Base, exact] }, WindowStorageBase.RACE_GIVEN_TWICE);
    }

    /// <summary>The whole check refuses an answer equal to its probe's base, an answer out of ordinal order, and state of a probe the
    /// base does not record.</summary>
    [Fact]
    public void The_state_holds_only_answers_that_differ_in_order_of_recorded_probes()
    {
        var two = WindowStorageBase.Probes[MEMORY][MEMORY_CONSTRUCTOR_WINDOW];
        string[] repeated = [WindowStorageBase.ANSWER_OUT_OF_ORDER, WindowStorageBase.KEY_TWICE, WindowStorageBase.RACE_GIVEN_TWICE];

        Assert.Equal([WindowStorageBase.ANSWER_AS_THE_BASE], CheckOf(WithProbe(MEMORY, MEMORY_CONSTRUCTOR_WINDOW, answer: two)));
        Assert.Equal(repeated.Order(StringComparer.Ordinal), CheckOf(WithProbe(MEMORY, MEMORY_CONSTRUCTOR_WINDOW, answer: [two[1], two[0], two[1]])));
        Assert.Equal([WindowStorageBase.NO_SUCH_PROBE], CheckOf(WithProbe("NoSuchTests", SPAN_READ, notes: [])));
    }

    /// <summary>Issue 592's first input: in <c>field-of-two-arrays</c> the window field's two writes may be shown under the names of
    /// the arrays they reach, <c>_cells</c> on the first allocation and <c>_other</c> on the second; the same names swapped are
    /// refused, and so are the swapped names as interim names, each being a name another label allows.</summary>
    [Fact]
    public void Swapped_names_of_two_arrays_are_refused()
    {
        var state = BaseState(FIELD, FIELD_OF_TWO_ARRAYS);
        var cells = Single(state.Base, "Registry.#ctor#0|");
        var other = Single(state.Base, "Registry.#ctor#2|");
        var notes = NotesWithout(state, cells, other);

        string[] swapped = [Renamed(cells, "_other.[0]"), Renamed(other, "_cells.[0]")];

        AssertPasses(state with { Answer = [Renamed(cells, "_cells.[0]"), Renamed(other, "_other.[0]")], Notes = notes });
        AssertFailsOnly(state with { Answer = swapped, Notes = notes }, WindowStorageBase.NOT_A_NAME);
        AssertFailsOnly(state with { Answer = swapped, Notes = [Note(cells, interim: new("_other.[0]", "issue 545")),
                                                                Note(other, interim: new("_cells.[0]", "issue 545"))] },
                        WindowStorageBase.INTERIM_IS_A_NAME);
    }

    /// <summary>Issue 592's second input: in <c>object-read-through-a-memory</c> one rendered finding stands on two boxes; the pair
    /// on the box in cell 1, labelled false, may go with its cause, and the pair on the box in cell 0, labelled real, may not.</summary>
    [Fact]
    public void A_false_finding_may_go_and_a_real_one_may_not()
    {
        var state = BaseState(MEMORY, OBJECT_READ_THROUGH_A_MEMORY);
        var cellZero = Single(state.Base, "Registry.#ctor#3|");
        var cellOne = Single(state.Base, "Registry.#ctor#7|");
        Assert.Equal(WindowHeapProbeRecord.RenderedFinding(cellZero), WindowHeapProbeRecord.RenderedFinding(cellOne));

        AssertPasses(state with { Answer = [cellZero], Notes = NotesWithout(state, cellOne) });
        AssertFailsOnly(state with { Answer = [cellOne] }, WindowStorageBase.RACE_NOT_GIVEN);
    }

    /// <summary>Issue 592's third input: <c>memory-in-a-field</c>, empty in the base, may give the real pair under the window field's
    /// name with its own label and an interim name of issue 545, and not without the interim name; a finding without a label is
    /// refused, and so is a finding shown under no name or a blank one, even with that blank as its interim name.</summary>
    [Fact]
    public void A_new_real_pair_may_show_an_interim_name()
    {
        var state = BaseState(MEMORY, MEMORY_IN_A_FIELD);
        var pair = Made("_window.[0]", CELL_ZERO, WINDOW_WRITE, SET_WRITE);
        var label = Label(pair, StorageRace.Real, "_cells.[0]", "_cells.[0]");
        Assert.Empty(state.Base);

        AssertPasses(state with { Answer = [pair], Labels = [label], Notes = [Note(pair, interim: new("_window.[0]", "issue 545"))] });
        AssertFailsOnly(state with { Answer = [pair], Labels = [label] }, WindowStorageBase.NOT_A_NAME);
        AssertFailsOnly(state with { Answer = [pair], Labels = [label with { Names = [] }], Notes = [Note(pair, interim: new("_window.[0]", "issue 545"))] },
                        WindowStorageBase.LABEL_INCOMPLETE);
        foreach (var blank in new[] { string.Empty, " " })
        {
            var nameless = Renamed(pair, blank);
            AssertFailsOnly(state with { Answer = [nameless], Labels = [label], Notes = [Note(nameless, interim: new(blank, "issue 545"))] },
                            WindowStorageBase.NOT_A_NAME);
        }
        AssertFailsOnly(state with { Answer = [pair] }, WindowStorageBase.NO_LABEL);
    }

    /// <summary>Issue 592's fourth input: <c>field-window-tie</c> may show its one pair under either name its label allows, and not
    /// under both at once.</summary>
    [Fact]
    public void A_pair_under_both_of_its_names_is_refused()
    {
        var state = BaseState(FIELD, FIELD_WINDOW_TIE);
        var tie = Assert.Single(state.Base);

        AssertPasses(state with { Answer = [Renamed(tie, "_a.[0]")] });
        AssertFailsOnly(state with { Answer = [Renamed(tie, "_a.[0]"), tie] }, WindowStorageBase.KEY_TWICE, WindowStorageBase.RACE_GIVEN_TWICE);
    }

    /// <summary>Issue 592's fifth input: on <c>memory-in-a-field</c> a real pair of two plain writes is refused as a lost update and
    /// passes as a conflict.</summary>
    [Fact]
    public void A_lost_update_of_two_plain_writes_is_refused()
    {
        var state = BaseState(MEMORY, MEMORY_IN_A_FIELD);
        var conflict = Made("_cells.[0]", CELL_ZERO, WINDOW_WRITE, SET_WRITE);
        var lostUpdate = "DCA1002" + conflict["DCA1001".Length..];

        AssertPasses(state with { Answer = [conflict], Labels = [Label(conflict, StorageRace.Real, "_cells.[0]", "_cells.[0]")] });
        AssertFailsOnly(state with { Answer = [lostUpdate], Labels = [Label(lostUpdate, StorageRace.Real, "_cells.[0]", "_cells.[0]")] },
                        WindowStorageBase.RULE_OF_OTHER_OPERATIONS);
    }

    /// <summary>The rule two operations call for on storage that is no thread-safe collection and that no protection covers: a
    /// conflict needs a write, <c>UnknownEffect</c> counting as one (TD-072); a lost update needs a read-modify-write against a change
    /// (TD-073, SPEC section 7); an operation outside the table calls for none.</summary>
    /// <param name="first">The first side's operation.</param>
    /// <param name="second">The second side's operation.</param>
    /// <param name="rule">The rule, or none.</param>
    [Theory]
    [InlineData("Write", "Write", "DCA1001")]
    [InlineData("Read", "Write", "DCA1001")]
    [InlineData("UnknownEffect", "Read", "DCA1001")]
    [InlineData("UnknownEffect", "UnknownEffect", "DCA1001")]
    [InlineData("Read", "ReadModifyWrite", "DCA1001")]
    [InlineData("ReadModifyWrite", "Write", "DCA1002")]
    [InlineData("Write", "ReadModifyWrite", "DCA1002")]
    [InlineData("ReadModifyWrite", "ReadModifyWrite", "DCA1002")]
    [InlineData("ReadModifyWrite", "UnknownEffect", "DCA1002")]
    [InlineData("Read", "Read", null)]
    [InlineData("AtomicWrite", "Write", null)]
    [InlineData("CompoundOperation", "Write", null)]
    public void The_rule_is_the_one_the_operations_call_for(string first, string second, string? rule) =>
        Assert.Equal(rule, WindowStorageBase.RuleOf($"Registry.Fill() @ Case.cs:1:1-1:2 ({first}) | Registry.Set() @ Case.cs:2:1-2:2 ({second})"));

    /// <summary>The four probes whose only change in unit 3 of the window work is that the unknown effect of a constructor with a
    /// start goes.</summary>
    public static TheoryData<string> ConstructorProbes() =>
        [MEMORY_CONSTRUCTOR_WINDOW, "memory-constructor-window-against-another-cell", "read-only-memory-constructor", "memory-constructors-merged"];

    /// <summary>Forecast (a): the false unknown effects of a constructor may go and nothing come; their causes go with them, and a
    /// cause left behind is refused.</summary>
    /// <param name="probe">The probe of <see cref="MemoryWindowProbeTests"/>.</param>
    [Theory]
    [MemberData(nameof(ConstructorProbes))]
    public void A_constructor_unknown_effect_may_go_alone(string probe)
    {
        var state = BaseState(MEMORY, probe);
        string[] gone = [.. state.Base.Where(finding => finding.Contains("(UnknownEffect)", StringComparison.Ordinal))];
        Assert.NotEmpty(gone);
        Assert.All(gone, finding => Assert.Equal(StorageRace.False, state.Labels.Single(label => WindowStorageBase.Labels(finding, label)).Race));
        string[] answer = [.. state.Base.Except(gone)];

        AssertPasses(state with { Answer = answer, Notes = NotesWithout(state, gone) });
        AssertFailsOnly(state with { Answer = answer }, WindowStorageBase.NOTE_EXCUSES_NOTHING);
    }

    /// <summary>The storages a second label of <c>field-window-tie</c>'s one pair may describe: either alias of the array, or one with
    /// a space.</summary>
    public static TheoryData<string> TieStorages() => ["_a.[0]", "_b.[0]", "_a.[0] "];

    /// <summary>A second finding of <c>field-window-tie</c>'s one pair, under the wildcard's identity with a real label of its own, is
    /// refused beside the base's finding whatever storage that label describes.</summary>
    /// <param name="storage">The storage the second label describes.</param>
    [Theory]
    [MemberData(nameof(TieStorages))]
    public void A_second_finding_of_one_pair_is_refused_whatever_its_storage(string storage)
    {
        var state = BaseState(FIELD, FIELD_WINDOW_TIE);
        var tie = Assert.Single(state.Base);
        var parts = tie.Split(PART);
        var wildcard = Renamed(string.Join(PART, parts[0], WILDCARD, parts[2]), "*");

        AssertFailsOnly(state with { Answer = [tie, wildcard], Labels = [.. state.Labels, Label(wildcard, StorageRace.Real, storage, "*")] },
                        WindowStorageBase.RACE_GIVEN_TWICE);
    }

    /// <summary>Forecast (b): in <c>task-run-memory-ctor-at-1-cell</c> the false unknown effect of the constructor may go while a
    /// pair through the window comes in the same change, with its own label; without the label the pair is refused.</summary>
    [Fact]
    public void A_constructor_unknown_effect_may_give_way_to_a_pair_through_the_window()
    {
        var state = BaseState(HEAP, "task-run-memory-ctor-at-1-cell");
        var constructor = Assert.Single(state.Base);
        var pair = Made("_cells.[1]", CELL_ONE, WINDOW_WRITE, SET_WRITE);

        AssertPasses(state with
        {
            Answer = [pair], Labels = [.. state.Labels, Label(pair, StorageRace.Real, "_cells.[1]", "_cells.[1]")],
            Notes = NotesWithout(state, constructor)
        });
        AssertFailsOnly(state with { Answer = [pair], Notes = NotesWithout(state, constructor) }, WindowStorageBase.NO_LABEL);
    }

    /// <summary>Forecast (c): a finding the base lacks may come labelled false with its cause (issue 590) beside a new real pair, and
    /// go again in a later change; its label then labels no finding and goes too.</summary>
    [Fact]
    public void A_false_finding_that_came_and_went_takes_its_label_away()
    {
        var state = BaseState(HEAP, "stored-memory-ctor-at-1-cell");
        var pair = Made("_cells.[1]", CELL_ONE, WINDOW_WRITE, SET_WRITE);
        var extra = Made("_cells.[0]", CELL_ZERO, WINDOW_WRITE, SET_WRITE);
        var pairLabel = Label(pair, StorageRace.Real, "_cells.[1]", "_cells.[1]");
        var extraLabel = Label(extra, StorageRace.False, null, "_cells.[0]");
        var added = state with { Answer = [extra, pair], Labels = [pairLabel, extraLabel], Notes = [Note(extra, cause: "issue 590")] };
        Assert.Empty(state.Base);

        AssertPasses(added);
        AssertFailsOnly(added with { Answer = [pair], Notes = [] }, WindowStorageBase.LABEL_OF_NO_FINDING);
        AssertFailsOnly(added with { Answer = [pair], Labels = [pairLabel] }, WindowStorageBase.NOTE_OF_NO_LABEL);
        AssertPasses(added with { Answer = [pair], Labels = [pairLabel], Notes = [] });
    }

    /// <summary>Forecast (d): every finding today's answer shows under an interim name may be shown under the first name its label
    /// allows once its note goes; the note left behind is refused, and the interim name without its note is refused.</summary>
    [Fact]
    public void A_finished_name_drops_the_interim_name()
    {
        var renamed = 0;
        foreach (var (family, probes) in WindowStorageBase.Record.Probes)
            foreach (var probe in probes.Keys)
            {
                var state = BaseState(family, probe);
                string[] interim = [.. state.Answer.Where(finding => state.Notes.Any(note => note.Interim is not null && Keys(finding, note)))];
                if (interim.Length == 0)
                    continue;
                string[] finished = [.. state.Answer.Select(finding => interim.Contains(finding) ? Renamed(finding, LabelOf(state, finding).Names[0]) : finding)];
                StorageNote[] withoutInterim = [.. state.Notes.Select(note => note with { Interim = null }).Where(note => note is not { Cause: null, Missed: null })];

                AssertPasses(state with { Answer = finished, Notes = withoutInterim });
                AssertFailsOnly(state with { Answer = finished }, WindowStorageBase.NOTE_EXCUSES_NOTHING);
                AssertFailsOnly(state with { Notes = withoutInterim }, WindowStorageBase.NOT_A_NAME);
                renamed += interim.Length;
            }

        Assert.Equal(35, renamed);
    }

    /// <summary>A miss noted on the label of the cell's identity counts for the same race the base names by the wildcard: the whole
    /// check accepts it with the race among the accepted losses, and the removed wildcard finding is listed as missed.</summary>
    [Fact]
    public void A_miss_counts_for_its_race_under_another_identity()
    {
        const string PROBE = "field-window-past-the-depth-bound";
        var state = BaseState(FIELD, PROBE);
        var wildcard = Assert.Single(state.Base, finding => LabelOf(state, finding).Race == StorageRace.Real);
        var parts = wildcard.Split(PART);
        var cell = Renamed(string.Join(PART, parts[0], CELL_ZERO, parts[2]), "_cells.[0]");
        var answers = WithProbe(FIELD, PROBE, answer: [.. state.Base.Where(finding => finding != wildcard)],
                                labels: [Label(cell, StorageRace.Real, "_cells.[0]", "_cells.[0]")],
                                notes: [.. state.Notes, Note(cell, missed: "issue 588")]);

        Assert.Empty(WindowStorageBase.Check(WindowStorageBase.Record, answers, Accepted(FIELD, PROBE, wildcard)));
        var removed = Assert.Single(WindowStorageBase.Removed(WindowStorageBase.Record, answers));
        Assert.Equal(wildcard, removed.Finding);
        Assert.True(removed.Missed);
        Assert.False(removed.RaceGiven);
    }

    /// <summary>Forecast (e): in <c>field-window-past-the-depth-bound</c> the real pair the base names by the wildcard past the depth
    /// bound may come under the cell's identity with a label of the same race, which is then given; given under both identities,
    /// whatever storage the new label describes, or under neither, it is refused. A note may say the race is missed only while it is
    /// not given.</summary>
    [Fact]
    public void A_race_may_come_under_another_identity()
    {
        var state = BaseState(FIELD, "field-window-past-the-depth-bound");
        var wildcard = Assert.Single(state.Base, finding => LabelOf(state, finding).Race == StorageRace.Real);
        var parts = wildcard.Split(PART);
        var cell = Renamed(string.Join(PART, parts[0], CELL_ZERO, parts[2]), "_cells.[0]");
        var cellLabel = Label(cell, StorageRace.Real, "_cells.[0]", "_cells.[0]");
        string[] others = [.. state.Base.Where(finding => finding != wildcard)];
        var withCell = state with { Labels = [.. state.Labels, cellLabel] };
        var missed = Note(wildcard, missed: "issue 588");

        AssertPasses(withCell with { Answer = [.. others, cell] });
        AssertFailsOnly(withCell with { Answer = [.. state.Base, cell] }, WindowStorageBase.RACE_GIVEN_TWICE);
        AssertFailsOnly(withCell with { Answer = others }, WindowStorageBase.RACE_NOT_GIVEN);
        AssertFailsOnly(state with { Labels = [.. state.Labels, cellLabel with { Storage = "_cells.[1]" }], Answer = [.. state.Base, cell] },
                        WindowStorageBase.RACE_GIVEN_TWICE);
        AssertPasses(state with { Answer = others, Notes = [.. state.Notes, missed] });
        AssertFailsOnly(state with { Notes = [.. state.Notes, missed] }, WindowStorageBase.NOTE_EXCUSES_NOTHING);
    }

    /// <summary>A finding labelled false without its cause is refused, and so is a miss noted on a label that is not real.</summary>
    [Fact]
    public void A_false_finding_needs_its_cause()
    {
        var state = BaseState(MEMORY, OBJECT_READ_THROUGH_A_MEMORY);
        var cellOne = Single(state.Base, "Registry.#ctor#7|");

        AssertFailsOnly(state with { Notes = NotesWithout(state, cellOne) }, WindowStorageBase.FALSE_WITHOUT_CAUSE);
        AssertFailsOnly(state with { Notes = [Note(cellOne, cause: "issue 593", missed: "issue 593")] }, WindowStorageBase.NOTE_EXCUSES_NOTHING);
    }

    /// <summary>The shape of labels and notes: two labels or two notes of one key, a real label without a storage or with one of spaces
    /// and a false one with any storage, empty included, a note of no label, an empty note, an interim name the label allows, and a label without names, with a blank name or without
    /// a reason are each refused.</summary>
    [Fact]
    public void Labels_and_notes_keep_their_shape()
    {
        var state = BaseState(MEMORY, OBJECT_READ_THROUGH_A_MEMORY);
        var cellZero = Single(state.Base, "Registry.#ctor#3|");
        var cellOne = Single(state.Base, "Registry.#ctor#7|");
        var real = LabelOf(state, cellZero);
        var cause = Assert.Single(state.Notes);

        AssertFailsOnly(state with { Labels = [.. state.Labels, real] }, WindowStorageBase.LABEL_TWICE);
        AssertFailsOnly(state with { Labels = [real with { Storage = null }, LabelOf(state, cellOne)] }, WindowStorageBase.STORAGE_OF_ITS_RACE);
        AssertFailsOnly(state with { Labels = [real, LabelOf(state, cellOne) with { Storage = "Value" }] }, WindowStorageBase.STORAGE_OF_ITS_RACE);
        AssertFailsOnly(state with { Labels = [real with { Storage = "   " }, LabelOf(state, cellOne)] }, WindowStorageBase.STORAGE_OF_ITS_RACE);
        AssertFailsOnly(state with { Labels = [real, LabelOf(state, cellOne) with { Storage = string.Empty }] }, WindowStorageBase.STORAGE_OF_ITS_RACE);
        AssertFailsOnly(state with { Notes = [cause, cause] }, WindowStorageBase.NOTE_TWICE);
        AssertFailsOnly(state with { Notes = [cause, cause with { Rule = "DCA1002" }] }, WindowStorageBase.NOTE_OF_NO_LABEL);
        AssertFailsOnly(state with { Notes = [cause, Note(cellZero)] }, WindowStorageBase.NOTE_EXCUSES_NOTHING);
        AssertFailsOnly(state with { Notes = [cause, Note(cellZero, interim: new("Value", "issue 545"))] }, WindowStorageBase.INTERIM_IS_A_NAME);
        AssertFailsOnly(state with { Labels = [real with { Names = [] }, LabelOf(state, cellOne)] },
                        WindowStorageBase.LABEL_INCOMPLETE, WindowStorageBase.NOT_A_NAME);
        AssertFailsOnly(state with { Labels = [real with { Names = [" "] }, LabelOf(state, cellOne)] },
                        WindowStorageBase.LABEL_INCOMPLETE, WindowStorageBase.NOT_A_NAME);
        AssertFailsOnly(state with { Labels = [real with { Why = " " }, LabelOf(state, cellOne)] }, WindowStorageBase.LABEL_INCOMPLETE);
    }

    /// <summary>The causes a note may not be written with: another word or case, a number that is not one, an issue of no number or
    /// of a number starting with 0, a declared limit of other than three digits, and spaces or a line end around it.</summary>
    public static TheoryData<string> CausesNotWrittenExactly() =>
    [
        "Issue 593", "issues 593", "issue  593", "issue 0", "issue 0593", "issue", "#593", "593", "TD-34", "TD-0034", "td-034",
        "issue 593 ", " issue 593", "issue 593\n", "issue 593, issue 594", string.Empty
    ];

    /// <summary>A cause of <c>object-read-through-a-memory</c>'s false finding written in any other form than <c>issue &lt;n&gt;</c> or
    /// <c>TD-&lt;nnn&gt;</c> is refused.</summary>
    /// <param name="cause">The cause.</param>
    [Theory]
    [MemberData(nameof(CausesNotWrittenExactly))]
    public void A_cause_not_written_exactly_is_refused(string cause)
    {
        var state = BaseState(MEMORY, OBJECT_READ_THROUGH_A_MEMORY);

        AssertFailsOnly(state with { Notes = [Assert.Single(state.Notes) with { Cause = cause }] }, WindowStorageBase.CAUSE_NOT_WRITTEN_EXACTLY);
    }

    /// <summary>A cause written as an issue or a declared limit is accepted.</summary>
    /// <param name="cause">The cause.</param>
    [Theory]
    [InlineData("issue 1")]
    [InlineData("issue 593")]
    [InlineData("TD-034")]
    public void A_cause_written_exactly_is_accepted(string cause)
    {
        var state = BaseState(MEMORY, OBJECT_READ_THROUGH_A_MEMORY);

        AssertPasses(state with { Notes = [Assert.Single(state.Notes) with { Cause = cause }] });
    }

    /// <summary>The state does not load with a property no type declares, in a label, a note or the state itself, with an interim name
    /// without its cause, or with a null where its type allows none.</summary>
    [Fact]
    public void A_state_with_an_unknown_or_missing_property_does_not_load()
    {
        var label = JsonNode.Parse(WindowStorageBase.Text)!["Labels"]![nameof(MemoryWindowProbeTests)]![SPAN_READ]![0]!.ToJsonString();
        string State(string notes, string labels = "{}", string extra = "") =>
            "{\"Format\":\"f\",\"Answers\":{}," + extra + "\"Labels\":" + labels + ",\"Notes\":{\"" + MEMORY + "\":{\"" + SPAN_READ + "\":[" + notes + "]}}}";
        var note = "{\"Identity\":\"i\",\"Sites\":\"s\",\"Rule\":\"r\",\"Cause\":\"issue 1\"}";

        Assert.Single(WindowStorageBase.ParseAnswers(State(note)).Notes[MEMORY][SPAN_READ]);
        Assert.Throws<JsonException>(() => WindowStorageBase.ParseAnswers(State(note.Replace("\"Cause\"", "\"Cuase\"", StringComparison.Ordinal))));
        Assert.Throws<JsonException>(() => WindowStorageBase.ParseAnswers(State(note, extra: "\"Answer\":{},")));
        Assert.Throws<JsonException>(() => WindowStorageBase.ParseAnswers(
            State(note, "{\"" + MEMORY + "\":{\"" + SPAN_READ + "\":[" + label.Replace("\"Storage\"", "\"Storag\"", StringComparison.Ordinal) + "]}}")));
        Assert.Throws<JsonException>(() => WindowStorageBase.ParseAnswers(State(note.Replace("\"Cause\":\"issue 1\"", "\"Interim\":{\"Name\":\"n\"}", StringComparison.Ordinal))));
        Assert.Throws<JsonException>(() => WindowStorageBase.ParseAnswers(State(note.Replace("\"Identity\":\"i\"", "\"Identity\":null", StringComparison.Ordinal))));
    }

    /// <summary>The findings of the base the stored answers do not give, printed for the record of an engine change, none of them a
    /// real finding whose race is neither given under another identity nor noted as missed. On a state in memory, a false finding that
    /// goes is listed with its label, and so is a real one whose race goes with it.</summary>
    [Fact]
    public void Removed_findings_are_listed()
    {
        var removed = WindowStorageBase.Removed(WindowStorageBase.Record, WindowStorageBase.State);
        foreach (var finding in removed)
            output.WriteLine($"{finding.Family}/{finding.Probe}: {finding.Label.Race}, race given {finding.RaceGiven}, missed {finding.Missed}: {finding.Finding}");

        Assert.All(removed, finding => Assert.True(finding.Label.Race != StorageRace.Real || finding.RaceGiven || finding.Missed, finding.Finding));
        Assert.Empty(WindowStorageBase.Removed(WindowStorageBase.Record, BaseAnswers.Value));
        var cellOne = Single(WindowStorageBase.Probes[MEMORY][OBJECT_READ_THROUGH_A_MEMORY], "Registry.#ctor#7|");
        var cellZero = Single(WindowStorageBase.Probes[MEMORY][OBJECT_READ_THROUGH_A_MEMORY], "Registry.#ctor#3|");
        var falseGone = Assert.Single(WindowStorageBase.Removed(WindowStorageBase.Record,
                                                                WithProbe(MEMORY, OBJECT_READ_THROUGH_A_MEMORY, answer: [cellZero], notes: [])));
        var realGone = Assert.Single(WindowStorageBase.Removed(WindowStorageBase.Record,
                                                               WithProbe(MEMORY, OBJECT_READ_THROUGH_A_MEMORY, answer: [cellOne])));

        Assert.Equal(cellOne, falseGone.Finding);
        Assert.Equal(StorageRace.False, falseGone.Label.Race);
        Assert.Equal(cellZero, realGone.Finding);
        Assert.Equal(StorageRace.Real, realGone.Label.Race);
        Assert.False(realGone.RaceGiven || realGone.Missed);
    }

    private const string FIELD = nameof(WindowFieldProbeTests);
    private const string HEAP = nameof(WindowHeapProbeTests);
    private const string MEMORY = nameof(MemoryWindowProbeTests);
    private const string FIELD_OF_TWO_ARRAYS = "field-of-two-arrays";
    private const string FIELD_WINDOW_TIE = "field-window-tie";
    private const string MEMORY_CONSTRUCTOR_WINDOW = "memory-constructor-window";
    private const string MEMORY_IN_A_FIELD = "memory-in-a-field";
    private const string OBJECT_READ_THROUGH_A_MEMORY = "object-read-through-a-memory";
    private const string PART = " || ";
    private const string TEST_CAUSE = "issue 592";
    private const string CELL_OF_THE_FIRST_ARRAY =
        "solution|alloc|body:Fixture:M:Registry.#ctor#0|System.Private.CoreLib:int[]|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|";
    private const string CELL_ZERO = CELL_OF_THE_FIRST_ARRAY + "[0]";
    private const string CELL_ONE = CELL_OF_THE_FIRST_ARRAY + "[1]";
    private const string WILDCARD = "solution|Fixture|di|Fixture:Registry|Fixture:Registry@Singleton|singleton|*.*:Field";

    /// <summary>A write through a window, at a position no fixture has: the judging reads keys and names, never the fixture.</summary>
    private const string WINDOW_WRITE = "Registry.Fill() @ Case.cs:90:1-90:20 (Write)";

    /// <summary>The write of <c>Set</c>, at a position no fixture has.</summary>
    private const string SET_WRITE = "Registry.Set() @ Case.cs:91:1-91:20 (Write)";

    /// <summary>A state that pins no answer and holds the notes the base's answers need: a cause for each finding labelled false or
    /// undecided and an interim name for each name its label does not allow, each citing <see cref="TEST_CAUSE"/>. The tests build on
    /// it rather than on the stored state, so that they stay as they are when an engine change moves that state.</summary>
    private static readonly Lazy<WindowStorageBase.StoredAnswers> BaseAnswers = new(() =>
    {
        var notes = new Dictionary<string, Dictionary<string, StorageNote[]>>(StringComparer.Ordinal);
        foreach (var (family, probes) in WindowStorageBase.Record.Probes)
            foreach (var (probe, findings) in probes)
            {
                var labels = WindowStorageBase.Record.Labels.GetValueOrDefault(family)?.GetValueOrDefault(probe) ?? [];
                StorageNote[] probeNotes = [.. findings.Select(finding => BaseNote(finding, labels.Single(label => WindowStorageBase.Labels(finding, label))))
                                                       .OfType<StorageNote>()];
                if (probeNotes.Length > 0)
                    (notes.TryGetValue(family, out var known) ? known : notes[family] = new(StringComparer.Ordinal))[probe] = probeNotes;
            }

        return new(TEST_CAUSE, new(StringComparer.Ordinal), new(StringComparer.Ordinal), notes);
    });

    /// <summary>The state of a probe as the base gives it, with the notes <see cref="BaseAnswers"/> gives it.</summary>
    /// <param name="family">The class that owns the probe.</param>
    /// <param name="probe">The probe's name.</param>
    private static ProbeState BaseState(string family, string probe) =>
        WindowStorageBase.StateOf(WindowStorageBase.Record, BaseAnswers.Value, family, probe);

    /// <summary>The note a finding of the base needs, or none.</summary>
    /// <param name="finding">The finding.</param>
    /// <param name="label">Its label.</param>
    private static StorageNote? BaseNote(string finding, StorageLabel label)
    {
        var shown = WindowStorageBase.ShownName(finding);
        var cause = label.Race == StorageRace.Real ? null : TEST_CAUSE;
        var interim = label.Names.Contains(shown, StringComparer.Ordinal) ? null : new InterimName(shown, TEST_CAUSE);
        return cause is null && interim is null ? null : Note(finding, cause, interim);
    }

    /// <summary><see cref="BaseAnswers"/> with one finding of a probe gone from its answer and its race noted as missed.</summary>
    /// <param name="family">The class that owns the probe.</param>
    /// <param name="probe">The probe's name.</param>
    /// <param name="lost">The finding that goes.</param>
    private static WindowStorageBase.StoredAnswers Missing(string family, string probe, string lost)
    {
        var state = BaseState(family, probe);
        return WithProbe(family, probe, answer: [.. state.Base.Where(finding => finding != lost)],
                         notes: [.. NotesWithout(state, lost), Note(lost, missed: "issue 545")]);
    }

    /// <summary>The accepted losses that name the race of one finding of the base.</summary>
    /// <param name="family">The class that owns the probe.</param>
    /// <param name="probe">The probe's name.</param>
    /// <param name="finding">The finding.</param>
    private static HashSet<AcceptedLoss> Accepted(string family, string probe, string finding)
    {
        var label = LabelOf(BaseState(family, probe), finding);
        return [new(family, probe, label.Sites, label.Rule)];
    }

    /// <summary><see cref="BaseAnswers"/> with one probe's answer, labels or notes replaced.</summary>
    /// <param name="family">The class that owns the probe.</param>
    /// <param name="probe">The probe's name.</param>
    /// <param name="answer">The probe's answer, or none to keep it.</param>
    /// <param name="labels">The labels of findings of the probe the base does not label, or none to keep them.</param>
    /// <param name="notes">The probe's notes, or none to keep them.</param>
    private static WindowStorageBase.StoredAnswers WithProbe(string family, string probe, string[]? answer = null,
                                                             StorageLabel[]? labels = null, StorageNote[]? notes = null)
    {
        static Dictionary<string, Dictionary<string, T>> Put<T>(Dictionary<string, Dictionary<string, T>> data, string family,
                                                                string probe, T? value) where T : class
        {
            var copy = data.ToDictionary(entry => entry.Key, entry => new Dictionary<string, T>(entry.Value, StringComparer.Ordinal),
                                         StringComparer.Ordinal);
            if (value is not null)
                (copy.TryGetValue(family, out var probes) ? probes : copy[family] = new(StringComparer.Ordinal))[probe] = value;
            return copy;
        }

        var state = BaseAnswers.Value;
        return state with
        {
            Answers = Put(state.Answers, family, probe, answer), Labels = Put(state.Labels, family, probe, labels),
            Notes = Put(state.Notes, family, probe, notes)
        };
    }

    /// <summary>The checks the whole check fails on a state with no accepted loss, without its probe.</summary>
    /// <param name="state">The state.</param>
    private static string[] CheckOf(WindowStorageBase.StoredAnswers state) =>
        [.. WindowStorageBase.Checks(WindowStorageBase.Check(WindowStorageBase.Record, state, new HashSet<AcceptedLoss>()))
                             .Distinct().Order(StringComparer.Ordinal)];

    /// <summary>Asserts that the judging of a state fails nothing.</summary>
    /// <param name="state">The state.</param>
    private static void AssertPasses(ProbeState state) => Assert.Empty(WindowStorageBase.Judge(state));

    /// <summary>Asserts that the judging of a state fails exactly the named checks.</summary>
    /// <param name="state">The state.</param>
    /// <param name="checks">The checks.</param>
    private static void AssertFailsOnly(ProbeState state, params string[] checks) =>
        Assert.Equal(checks.Distinct().Order(StringComparer.Ordinal),
                     WindowStorageBase.Checks(WindowStorageBase.Judge(state)).Distinct().Order(StringComparer.Ordinal));

    /// <summary>The one finding that contains a text.</summary>
    /// <param name="findings">The findings.</param>
    /// <param name="text">The text.</param>
    private static string Single(string[] findings, string text) =>
        Assert.Single(findings, finding => finding.Contains(text, StringComparison.Ordinal));

    /// <summary>A finding shown under another name.</summary>
    /// <param name="finding">The finding.</param>
    /// <param name="name">The name.</param>
    private static string Renamed(string finding, string name) =>
        finding.Replace($"unprotected {WindowStorageBase.ShownName(finding)}:", $"unprotected {name}:", StringComparison.Ordinal);

    /// <summary>A conflict between two writes of <c>Fill</c> and <c>Set</c>, as the analysis would write it.</summary>
    /// <param name="name">The name it is shown under.</param>
    /// <param name="identity">The resource identity.</param>
    /// <param name="fill">The site of <c>Fill</c>.</param>
    /// <param name="set">The site of <c>Set</c>.</param>
    private static string Made(string name, string identity, string fill, string set) =>
        $"DCA1001 unprotected {name}: Write Registry.Fill | Write Registry.Set{PART}{identity}{PART}{fill} | {set}";

    /// <summary>A label of a finding.</summary>
    /// <param name="finding">The finding.</param>
    /// <param name="race">The race.</param>
    /// <param name="storage">The storage, for a real label.</param>
    /// <param name="name">The one name the label allows.</param>
    private static StorageLabel Label(string finding, StorageRace race, string? storage, string name)
    {
        var parts = finding.Split(PART);
        return new(parts[1], parts[2], parts[0].Split(' ', 2)[0], race, [name], "made by the test", storage);
    }

    /// <summary>A note of a finding.</summary>
    /// <param name="finding">The finding.</param>
    /// <param name="cause">The cause of a false finding.</param>
    /// <param name="interim">The interim name.</param>
    /// <param name="missed">The cause of a missed race.</param>
    private static StorageNote Note(string finding, string? cause = null, InterimName? interim = null, string? missed = null)
    {
        var parts = finding.Split(PART);
        return new(parts[1], parts[2], parts[0].Split(' ', 2)[0], cause, interim, missed);
    }

    /// <summary>Whether a note is keyed like a finding.</summary>
    /// <param name="finding">The finding.</param>
    /// <param name="note">The note.</param>
    private static bool Keys(string finding, StorageNote note) => Note(finding) with { Cause = note.Cause, Interim = note.Interim, Missed = note.Missed } == note;

    /// <summary>The label of a finding in a state.</summary>
    /// <param name="state">The state.</param>
    /// <param name="finding">The finding.</param>
    private static StorageLabel LabelOf(ProbeState state, string finding) =>
        state.Labels.Single(label => WindowStorageBase.Labels(finding, label));

    /// <summary>A state's notes but those keyed like the findings.</summary>
    /// <param name="state">The state.</param>
    /// <param name="findings">The findings.</param>
    private static StorageNote[] NotesWithout(ProbeState state, params string[] findings) =>
        [.. state.Notes.Where(note => !findings.Any(finding => Keys(finding, note)))];
}

/// <summary>The base the window storage work compares with and the state that work keeps against it. <c>WindowStorageBase.json</c> is
/// a record: the site-qualified findings of every probe of <see cref="WindowFieldProbeTests"/>, <see cref="WindowHeapProbeTests"/> and
/// <see cref="MemoryWindowProbeTests"/> on one engine, each as often as the analysis gives it, with a label for each finding by its
/// identity, sites and rule: whether the sites race on that storage on .NET, the storage of a real race, the names the storage may be
/// shown under and why; <see cref="BASE_CHECKSUM"/> pins it. <c>WindowStorageAnswers.json</c> is the state an engine change edits:
/// the answers that differ from the base, the labels of findings the base lacks and the notes that excuse what today's answers show.
/// A probe answers as its pinned answer exactly, and that answer is judged by the labels (<see cref="Judge"/>).</summary>
internal static partial class WindowStorageBase
{
    /// <summary>A race a real label names is given by no finding of the answer, and no note says it is missed.</summary>
    internal const string RACE_NOT_GIVEN = "a race a real label names is not given";

    /// <summary>A race a real label names is given by more than one finding of the answer.</summary>
    internal const string RACE_GIVEN_TWICE = "a race is given by more than one finding";

    /// <summary>A finding of the base or of the answer has no label of its key.</summary>
    internal const string NO_LABEL = "a finding has no label";

    /// <summary>Two labels of a probe share a key.</summary>
    internal const string LABEL_TWICE = "two labels share a key";

    /// <summary>A label has no reason, no name, or a blank name.</summary>
    internal const string LABEL_INCOMPLETE = "a label has no reason, no name or a blank name";

    /// <summary>A label that is not real labels no finding of the base or of the answer.</summary>
    internal const string LABEL_OF_NO_FINDING = "a label that is not real labels no finding";

    /// <summary>The answer gives a finding labelled false or undecided, and no note gives its cause.</summary>
    internal const string FALSE_WITHOUT_CAUSE = "a finding labelled false or undecided is given without a cause";

    /// <summary>The answer gives one key more than once.</summary>
    internal const string KEY_TWICE = "the answer gives one key more than once";

    /// <summary>The answer shows a finding under no name, or under a name its label neither allows nor excuses.</summary>
    internal const string NOT_A_NAME = "a finding is shown under a name its label neither allows nor excuses";

    /// <summary>A label's rule is not the one the operations of its sites call for.</summary>
    internal const string RULE_OF_OTHER_OPERATIONS = "a rule is not the one the operations of its sites call for";

    /// <summary>A real label describes no storage or only spaces, or a label that is not real gives a storage at all.</summary>
    internal const string STORAGE_OF_ITS_RACE = "a real label names no storage, or a label that is not real names one";

    /// <summary>A note's key is the key of no label of its probe.</summary>
    internal const string NOTE_OF_NO_LABEL = "a note has no label";

    /// <summary>Two notes of a probe share a key.</summary>
    internal const string NOTE_TWICE = "two notes share a key";

    /// <summary>A note excuses nothing today's answer shows.</summary>
    internal const string NOTE_EXCUSES_NOTHING = "a note excuses nothing the answer shows";

    /// <summary>A note's interim name is one a label of its probe allows: its own label's, or another storage's.</summary>
    internal const string INTERIM_IS_A_NAME = "an interim name is one a label of the probe allows";

    /// <summary>A cause is not written exactly as <c>issue &lt;n&gt;</c> or <c>TD-&lt;nnn&gt;</c>.</summary>
    internal const string CAUSE_NOT_WRITTEN_EXACTLY = "a cause is not written as 'issue <n>' or 'TD-<nnn>'";

    /// <summary>A miss is not written exactly as <c>issue &lt;n&gt;</c>: a real race is missed only with an issue that tracks it.</summary>
    internal const string MISS_WITHOUT_AN_ISSUE = "a miss is not written as 'issue <n>'";

    /// <summary>An answer of the state equals the base of its probe.</summary>
    internal const string ANSWER_AS_THE_BASE = "an answer equals the base";

    /// <summary>An answer of the state is not in ordinal order.</summary>
    internal const string ANSWER_OUT_OF_ORDER = "an answer is not in ordinal order";

    /// <summary>The state names a probe the base does not record.</summary>
    internal const string NO_SUCH_PROBE = "the state names a probe the base does not record";

    /// <summary>A note says a race is missed, and the race is not named in <see cref="AcceptedLosses"/>.</summary>
    internal const string LOSS_NOT_ACCEPTED = "a race is missed and not named among the accepted losses";

    /// <summary>A race named in <see cref="AcceptedLosses"/> is missed by no note.</summary>
    internal const string ACCEPTED_LOSS_WITHOUT_A_MISS = "an accepted loss names a race no note misses";

    /// <summary>The checksum of <c>WindowStorageBase.json</c> by <see cref="Checksum"/>.</summary>
    internal const string BASE_CHECKSUM = "cabab7bfb67af3985607559f3859e333d360b7cd38adbf59ae8ab2b9be541291";

    private const string FINDING_PART_SEPARATOR = " || ";
    private const string SIDE_SEPARATOR = " | ";
    private const string FAILURE_SEPARATOR = " :: ";
    private const string NAME_SEPARATOR = ": ";
    private const string CONFLICT_RULE = "DCA1001";
    private const string LOST_UPDATE_RULE = "DCA1002";
    private const string READ_MODIFY_WRITE = "ReadModifyWrite";

    /// <summary>The races the state may miss, each by its probe, sites and rule: a loss the owner accepted, named here so that it
    /// takes a change of code and cannot move to another race by an edit of the data. None today.</summary>
    internal static readonly IReadOnlySet<AcceptedLoss> AcceptedLosses = new HashSet<AcceptedLoss>();

    /// <summary>The operations the rule table knows on storage that is no thread-safe collection, each with whether it changes the
    /// storage: <c>UnknownEffect</c> conflicts as a non-atomic write (TD-072). An operation outside it is refused until the table is
    /// extended from SPEC.</summary>
    private static readonly Dictionary<string, bool> ChangesStorage = new(StringComparer.Ordinal)
    {
        ["Read"] = false,
        ["Write"] = true,
        [READ_MODIFY_WRITE] = true,
        ["UnknownEffect"] = true
    };

    private static readonly JsonSerializerOptions Options = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static readonly Lazy<string> StoredText = new(() => ReadEngineFile("WindowStorageBase.json"));

    private static readonly Lazy<string> StateText = new(() => ReadEngineFile("WindowStorageAnswers.json"));

    private static readonly Lazy<StoredBase> Stored = new(() => Parse(StoredText.Value));

    private static readonly Lazy<StoredAnswers> StoredState = new(() => ParseAnswers(StateText.Value));

    /// <summary>The text of <c>WindowStorageBase.json</c>.</summary>
    internal static string Text => StoredText.Value;

    /// <summary>The text of <c>WindowStorageAnswers.json</c>.</summary>
    internal static string AnswersText => StateText.Value;

    /// <summary>The stored base.</summary>
    internal static StoredBase Record => Stored.Value;

    /// <summary>The stored state.</summary>
    internal static StoredAnswers State => StoredState.Value;

    /// <summary>The commit whose engine the base was recorded on.</summary>
    internal static string Engine => Stored.Value.Engine;

    /// <summary>The probes the base records, by class and name.</summary>
    internal static IReadOnlyDictionary<string, Dictionary<string, string[]>> Probes => Stored.Value.Probes;

    /// <summary>Reads JSON as the base is read: every required constructor parameter must be present, nothing declared non-null is
    /// null, no object names a property twice, and no object names a property its type does not declare.</summary>
    /// <typeparam name="T">The type to read.</typeparam>
    /// <param name="json">The JSON text.</param>
    internal static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;

    /// <summary>Reads a base from its text.</summary>
    /// <param name="json">The text of a base.</param>
    internal static StoredBase Parse(string json) => Deserialize<StoredBase>(json);

    /// <summary>Reads a state from its text.</summary>
    /// <param name="json">The text of a state.</param>
    internal static StoredAnswers ParseAnswers(string json) => Deserialize<StoredAnswers>(json);

    /// <summary>Asserts that a base's labels are whole: in every probe each finding has exactly one label of its identity, sites and
    /// rule, each label is the label of at least one finding of that probe, no two labels share a key, and each label has a reason
    /// and a name; a family or probe that holds labels is one the base records.</summary>
    /// <param name="stored">The base.</param>
    internal static void AssertWhole(StoredBase stored)
    {
        foreach (var (family, probes) in stored.Labels)
        {
            Assert.True(stored.Probes.ContainsKey(family), family);
            foreach (var name in probes.Keys)
                Assert.True(stored.Probes[family].ContainsKey(name), $"{family}/{name}");
        }

        foreach (var (family, probes) in stored.Probes)
            foreach (var (name, findings) in probes)
            {
                var labels = stored.Labels.GetValueOrDefault(family)?.GetValueOrDefault(name) ?? [];
                Assert.Equal(labels.Length, labels.DistinctBy(FindingKey.Of).Count());
                Assert.All(labels, label => Assert.False(string.IsNullOrWhiteSpace(label.Why), label.Sites));
                Assert.All(labels, label => Assert.NotEmpty(label.Names));
                foreach (var finding in findings)
                    Assert.Single(labels, label => Labels(finding, label));
                foreach (var label in labels)
                    Assert.True(findings.Any(finding => Labels(finding, label)), $"{family}/{name}: a label of no finding, {label.Sites}");
            }
    }

    /// <summary>Whether a label is the label of a site-qualified finding: the same identity, sites and rule.</summary>
    /// <param name="finding">The finding in the base's format.</param>
    /// <param name="label">The label.</param>
    internal static bool Labels(string finding, StorageLabel label) => FindingKey.Of(finding) == FindingKey.Of(label);

    /// <summary>Asserts that a probe's site-qualified findings, each as often as the analysis gives it, are exactly its pinned answer,
    /// and that the labels allow that answer (<see cref="Judge"/>).</summary>
    /// <param name="section">The class that owns the probe.</param>
    /// <param name="name">The probe's name in that class.</param>
    /// <param name="probe">The probe, for its markers.</param>
    /// <param name="result">The probe's analysis.</param>
    internal static void AssertAnswersAsPinned(string section, string name, HostedServiceProbe probe, AnalysisResult result) =>
        AssertAnswersAs(StateOf(Record, State, section, name), WindowHeapProbeRecord.SiteFindingList(result, WindowHeapProbeRecord.Markers(probe)));

    /// <summary>Asserts that site-qualified findings, each as often as they are given, are exactly a probe's pinned answer, and that
    /// the labels allow that answer (<see cref="Judge"/>).</summary>
    /// <param name="state">The probe's state.</param>
    /// <param name="findings">The findings, in ordinal order.</param>
    internal static void AssertAnswersAs(ProbeState state, string[] findings)
    {
        Assert.Equal(state.Answer, findings);
        Assert.Empty(Judge(state));
    }

    /// <summary>What the judging of a probe reads from a base and a state: the base's findings, the state's answer or else the
    /// base's, the labels of both and the state's notes.</summary>
    /// <param name="stored">The base.</param>
    /// <param name="state">The state.</param>
    /// <param name="family">The class that owns the probe.</param>
    /// <param name="probe">The probe's name.</param>
    internal static ProbeState StateOf(StoredBase stored, StoredAnswers state, string family, string probe)
    {
        var findings = stored.Probes[family][probe];
        return new(findings, state.Answers.GetValueOrDefault(family)?.GetValueOrDefault(probe) ?? findings,
                   [.. stored.Labels.GetValueOrDefault(family)?.GetValueOrDefault(probe) ?? [],
                    .. state.Labels.GetValueOrDefault(family)?.GetValueOrDefault(probe) ?? []],
                   state.Notes.GetValueOrDefault(family)?.GetValueOrDefault(probe) ?? []);
    }

    /// <summary>Judges the state of one probe by its labels and notes, and returns each failure as <c>&lt;check&gt; :: &lt;what&gt;</c>,
    /// the check being one of this class's constants. A real label's race (its sites and rule, whatever its identity) is given by
    /// exactly one finding of the answer with a real label, or by none where a note says it is missed; every finding of the base and of
    /// the answer has one label, and a label that is not real labels one of them; a finding labelled false or undecided is given only
    /// with a cause; the answer gives each key once; a finding is shown under a name its label allows or a note excuses; a label's rule
    /// is the one its operations call for (<see cref="RuleOf"/>); every label has a reason and names, a real label describes its
    /// storage and no other does; and each note excuses something the answer shows, with every cause written exactly.</summary>
    /// <param name="state">The probe's state.</param>
    internal static List<string> Judge(ProbeState state)
    {
        var failures = new List<string>();
        void Fail(string check, string what) => failures.Add(check + FAILURE_SEPARATOR + what);

        var labels = new Dictionary<FindingKey, StorageLabel>();
        foreach (var label in state.Labels)
        {
            if (!labels.TryAdd(FindingKey.Of(label), label))
                Fail(LABEL_TWICE, label.Sites);
            if (label.Race == StorageRace.Real ? string.IsNullOrWhiteSpace(label.Storage) : label.Storage is not null)
                Fail(STORAGE_OF_ITS_RACE, label.Sites);
            if (string.IsNullOrWhiteSpace(label.Why) || label.Names.Length == 0 || label.Names.Any(string.IsNullOrWhiteSpace))
                Fail(LABEL_INCOMPLETE, label.Sites);
            if (RuleOf(label.Sites) != label.Rule)
                Fail(RULE_OF_OTHER_OPERATIONS, $"{label.Rule} at {label.Sites}");
        }

        var notes = new Dictionary<FindingKey, StorageNote>();
        foreach (var note in state.Notes)
        {
            var key = FindingKey.Of(note);
            if (!notes.TryAdd(key, note))
                Fail(NOTE_TWICE, note.Sites);
            if (!labels.ContainsKey(key))
                Fail(NOTE_OF_NO_LABEL, note.Sites);
            if (note is { Cause: null, Interim: null, Missed: null })
                Fail(NOTE_EXCUSES_NOTHING, $"an empty note at {note.Sites}");
            foreach (var cause in new[] { note.Cause, note.Interim?.Cause }.OfType<string>())
                if (!CausePattern().IsMatch(cause))
                    Fail(CAUSE_NOT_WRITTEN_EXACTLY, $"'{cause}' at {note.Sites}");
            if (note.Missed is { } miss && !MissPattern().IsMatch(miss))
                Fail(MISS_WITHOUT_AN_ISSUE, $"'{miss}' at {note.Sites}");
        }

        var answerKeys = state.Answer.Select(FindingKey.Of).ToList();
        foreach (var repeated in answerKeys.GroupBy(key => key).Where(group => group.Count() > 1))
            Fail(KEY_TWICE, repeated.Key.Sites);
        var findingKeys = state.Base.Select(FindingKey.Of).Concat(answerKeys).ToHashSet();
        foreach (var key in findingKeys.Where(key => !labels.ContainsKey(key)))
            Fail(NO_LABEL, $"{key.Rule} on {key.Identity} at {key.Sites}");
        foreach (var entry in labels.Where(entry => entry.Value.Race != StorageRace.Real && !findingKeys.Contains(entry.Key)))
            Fail(LABEL_OF_NO_FINDING, entry.Value.Sites);

        foreach (var finding in state.Answer.Distinct(StringComparer.Ordinal))
        {
            var key = FindingKey.Of(finding);
            if (!labels.TryGetValue(key, out var label))
                continue;
            var note = notes.GetValueOrDefault(key);
            if (label.Race != StorageRace.Real && note?.Cause is null)
                Fail(FALSE_WITHOUT_CAUSE, finding);
            var shown = ShownName(finding);
            if (string.IsNullOrWhiteSpace(shown) || !label.Names.Contains(shown, StringComparer.Ordinal) && note?.Interim?.Name != shown)
                Fail(NOT_A_NAME, finding);
        }

        var given = answerKeys.ToHashSet();
        foreach (var (key, note) in notes)
        {
            if (!labels.TryGetValue(key, out var label))
                continue;
            if (note.Cause is not null && (label.Race == StorageRace.Real || !given.Contains(key)))
                Fail(NOTE_EXCUSES_NOTHING, $"the cause at {note.Sites}");
            if (note.Interim is { } interim && labels.Values.Any(other => other.Names.Contains(interim.Name, StringComparer.Ordinal)))
                Fail(INTERIM_IS_A_NAME, $"{interim.Name} at {note.Sites}");
            else if (note.Interim is { } shown &&
                     !state.Answer.Any(finding => FindingKey.Of(finding) == key && ShownName(finding) == shown.Name))
                Fail(NOTE_EXCUSES_NOTHING, $"the interim name {shown.Name} at {note.Sites}");
            if (note.Missed is not null && label.Race != StorageRace.Real)
                Fail(NOTE_EXCUSES_NOTHING, $"a miss of no race at {note.Sites}");
        }

        foreach (var race in labels.Values.Where(label => label.Race == StorageRace.Real).GroupBy(RaceKey.Of))
        {
            var keys = race.Select(FindingKey.Of).ToHashSet();
            var findings = answerKeys.Count(keys.Contains);
            var missed = keys.Any(key => notes.GetValueOrDefault(key)?.Missed is not null);
            if (findings == 0 && !missed)
                Fail(RACE_NOT_GIVEN, $"{race.Key.Rule} at {race.Key.Sites}");
            if (findings > 1)
                Fail(RACE_GIVEN_TWICE, $"{race.Key.Rule} at {race.Key.Sites}");
            if (findings > 0 && missed)
                Fail(NOTE_EXCUSES_NOTHING, $"a miss of a given race, {race.Key.Rule} at {race.Key.Sites}");
        }

        return failures;
    }

    /// <summary>Checks a base and a state as a whole and returns each failure as <see cref="Judge"/> does, prefixed with its probe:
    /// the state names only probes the base records, an answer it holds differs from the base and is in ordinal order, the races
    /// a note says are missed are exactly <paramref name="acceptedLosses"/>, and every probe passes <see cref="Judge"/>.</summary>
    /// <param name="stored">The base.</param>
    /// <param name="state">The state.</param>
    /// <param name="acceptedLosses">The races that may be missed.</param>
    internal static List<string> Check(StoredBase stored, StoredAnswers state, IReadOnlySet<AcceptedLoss> acceptedLosses)
    {
        var failures = new List<string>();
        void Unknown<T>(string part, Dictionary<string, Dictionary<string, T>> data)
        {
            foreach (var (family, probes) in data)
                foreach (var probe in probes.Keys.Where(probe => stored.Probes.GetValueOrDefault(family)?.ContainsKey(probe) != true))
                    failures.Add($"{NO_SUCH_PROBE}{FAILURE_SEPARATOR}{part} {family}/{probe}");
        }

        Unknown(nameof(StoredAnswers.Answers), state.Answers);
        Unknown(nameof(StoredAnswers.Labels), state.Labels);
        Unknown(nameof(StoredAnswers.Notes), state.Notes);
        foreach (var (family, probes) in state.Answers)
            foreach (var (probe, answer) in probes.Where(entry => stored.Probes.GetValueOrDefault(family)?.ContainsKey(entry.Key) == true))
            {
                if (answer.SequenceEqual(stored.Probes[family][probe], StringComparer.Ordinal))
                    failures.Add($"{ANSWER_AS_THE_BASE}{FAILURE_SEPARATOR}{family}/{probe}");
                if (!answer.SequenceEqual(answer.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                    failures.Add($"{ANSWER_OUT_OF_ORDER}{FAILURE_SEPARATOR}{family}/{probe}");
            }

        var losses = new HashSet<AcceptedLoss>();
        foreach (var (family, probes) in stored.Probes)
            foreach (var probe in probes.Keys)
            {
                var probeState = StateOf(stored, state, family, probe);
                failures.AddRange(Judge(probeState).Select(failure => $"{family}/{probe}: {failure}"));
                foreach (var note in probeState.Notes.Where(note => note.Missed is not null))
                    foreach (var label in probeState.Labels.Where(label => label.Race == StorageRace.Real && FindingKey.Of(label) == FindingKey.Of(note)))
                        losses.Add(new(family, probe, label.Sites, label.Rule));
            }

        failures.AddRange(losses.Where(loss => !acceptedLosses.Contains(loss)).Select(loss => LOSS_NOT_ACCEPTED + FAILURE_SEPARATOR + loss));
        failures.AddRange(acceptedLosses.Where(loss => !losses.Contains(loss))
                                        .Select(loss => ACCEPTED_LOSS_WITHOUT_A_MISS + FAILURE_SEPARATOR + loss));
        return failures;
    }

    /// <summary>The check of each failure <see cref="Judge"/> or <see cref="Check"/> returns, in order.</summary>
    /// <param name="failures">The failures.</param>
    internal static string[] Checks(IEnumerable<string> failures) =>
        [.. failures.Select(failure => failure.Split(FAILURE_SEPARATOR, 2)[0].Split(": ").Last())];

    /// <summary>The findings of the base each probe's pinned answer does not give, each as often as the base gives it more than the
    /// answer, with its label, whether the answer gives its race under another key and whether a note says it is missed.</summary>
    /// <param name="stored">The base.</param>
    /// <param name="state">The state.</param>
    internal static List<RemovedFinding> Removed(StoredBase stored, StoredAnswers state)
    {
        var removed = new List<RemovedFinding>();
        foreach (var (family, probes) in stored.Probes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            foreach (var probe in probes.Keys.Order(StringComparer.Ordinal))
            {
                var probeState = StateOf(stored, state, family, probe);
                var left = probeState.Answer.ToList();
                foreach (var finding in probeState.Base)
                {
                    if (left.Remove(finding))
                        continue;
                    var label = probeState.Labels.Single(label => Labels(finding, label));
                    List<StorageLabel> race = label.Race == StorageRace.Real
                        ? [.. probeState.Labels.Where(other => other.Race == StorageRace.Real && RaceKey.Of(other) == RaceKey.Of(label))]
                        : [];
                    var raceGiven = race.Any(other => probeState.Answer.Any(answer => Labels(answer, other)));
                    var missed = race.Any(other => probeState.Notes.Any(note => note.Missed is not null &&
                                                                                FindingKey.Of(note) == FindingKey.Of(other)));
                    removed.Add(new(family, probe, finding, label, raceGiven, missed));
                }
            }

        return removed;
    }

    /// <summary>The checksum of the record a base holds: its engine, the findings of each probe in the order the base gives them, and
    /// each label's key, race, storage and names in the base's order, the classes and probes in ordinal order. The prose of the format
    /// and of each label's reason is left out, and so is the layout of the text.</summary>
    /// <param name="stored">The base.</param>
    internal static string Checksum(StoredBase stored)
    {
        var text = new StringBuilder(stored.Engine).Append('\n');
        foreach (var (family, probes) in stored.Probes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            foreach (var (probe, findings) in probes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                text.Append("P\t").Append(family).Append('\t').Append(probe).Append('\n');
                foreach (var finding in findings)
                    text.Append("F\t").Append(finding).Append('\n');
            }

        foreach (var (family, probes) in stored.Labels.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            foreach (var (probe, labels) in probes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                text.Append("Q\t").Append(family).Append('\t').Append(probe).Append('\n');
                foreach (var label in labels)
                    text.Append("L\t").Append(label.Identity).Append('\t').Append(label.Sites).Append('\t').Append(label.Rule).Append('\t')
                        .Append(label.Race).Append('\t').Append(label.Storage).Append('\t').AppendJoin('\u001f', label.Names).Append('\n');
            }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>The rule SPEC calls for between two sites on storage that is no thread-safe collection, with no protection common to
    /// them: none where neither changes the storage (a conflict needs a write, TD-072, <c>UnknownEffect</c> counting as one); DCA1002
    /// where one side reads, modifies and writes and the other changes the storage (a lost update, TD-073 and section 7); DCA1001
    /// otherwise; none where an operation is outside <see cref="ChangesStorage"/>.</summary>
    /// <param name="sites">The sites, as the third part of a site-qualified finding writes them.</param>
    internal static string? RuleOf(string sites)
    {
        var operations = sites.Split(SIDE_SEPARATOR, StringSplitOptions.None).Select(Operation).ToArray();
        if (operations.Length != 2 || !operations.All(ChangesStorage.ContainsKey))
            return null;
        var (first, second) = (operations[0], operations[1]);
        if (!ChangesStorage[first] && !ChangesStorage[second])
            return null;
        return first == READ_MODIFY_WRITE && ChangesStorage[second] || second == READ_MODIFY_WRITE && ChangesStorage[first]
            ? LOST_UPDATE_RULE
            : CONFLICT_RULE;
    }

    /// <summary>The name a site-qualified finding shows its resource under.</summary>
    /// <param name="finding">The finding in the base's format.</param>
    internal static string ShownName(string finding) =>
        finding.Split(FINDING_PART_SEPARATOR, 2, StringSplitOptions.None)[0].Split(' ', 3)[2].Split(NAME_SEPARATOR, 2)[0];

    /// <summary>The operation a side ends with in parentheses, or nothing.</summary>
    /// <param name="side">A side of a finding's sites.</param>
    private static string Operation(string side) =>
        side.EndsWith(')') && side.LastIndexOf('(') is var open and >= 0 ? side[(open + 1)..^1] : string.Empty;

    /// <summary>Reads a file of the test project's <c>Engine</c> folder from the repository.</summary>
    /// <param name="name">The file's name.</param>
    private static string ReadEngineFile(string name) =>
        File.ReadAllText(RepositoryFiles.FindRepositoryFile("plugins", "concurrency-hunter", "src", "ConcurrencyHunter.Core.Tests", "Engine", name));

    /// <summary>A cause written exactly: <c>issue</c>, one space and a number that does not start with 0, or <c>TD-</c> and three
    /// digits, with nothing before or after, not even a line end.</summary>
    [GeneratedRegex(@"\A(issue [1-9][0-9]*|TD-[0-9]{3})\z")]
    private static partial Regex CausePattern();

    /// <summary>A miss written exactly: <c>issue</c>, one space and a number that does not start with 0, with nothing before or
    /// after.</summary>
    [GeneratedRegex(@"\Aissue [1-9][0-9]*\z")]
    private static partial Regex MissPattern();

    /// <summary>The key of a label: the identity, sites and rule of the findings it labels.</summary>
    /// <param name="Identity">The resource identity.</param>
    /// <param name="Sites">The sites.</param>
    /// <param name="Rule">The rule.</param>
    private sealed record FindingKey(string Identity, string Sites, string Rule)
    {
        /// <summary>The key of a site-qualified finding.</summary>
        /// <param name="finding">The finding in the base's format.</param>
        internal static FindingKey Of(string finding)
        {
            var parts = finding.Split(FINDING_PART_SEPARATOR, StringSplitOptions.None);
            return new(parts[1], parts[2], parts[0].Split(' ', 2)[0]);
        }

        /// <summary>The key of a label.</summary>
        /// <param name="label">The label.</param>
        internal static FindingKey Of(StorageLabel label) => new(label.Identity, label.Sites, label.Rule);

        /// <summary>The key of a note.</summary>
        /// <param name="note">The note.</param>
        internal static FindingKey Of(StorageNote note) => new(note.Identity, note.Sites, note.Rule);
    }

    /// <summary>A race of a probe: its two sites and its rule, under whatever identity it is shown.</summary>
    /// <param name="Sites">The sites.</param>
    /// <param name="Rule">The rule.</param>
    private sealed record RaceKey(string Sites, string Rule)
    {
        /// <summary>The race a real label names.</summary>
        /// <param name="label">The label.</param>
        internal static RaceKey Of(StorageLabel label) => new(label.Sites, label.Rule);
    }

    /// <summary>A stored base: the engine's commit, the format of a finding, the findings of each probe by class and the labels of
    /// each probe by class, under the keys <c>Engine</c>, <c>Format</c>, <c>Probes</c> and <c>Labels</c>.</summary>
    /// <param name="Engine">The commit whose engine the findings were recorded on.</param>
    /// <param name="Format">How a finding and a label are written.</param>
    /// <param name="Probes">The findings of each probe in ordinal order, each as often as the analysis gives it, by class and
    /// name.</param>
    /// <param name="Labels">The labels of each probe, by class and name.</param>
    internal sealed record StoredBase(string Engine, string Format, Dictionary<string, Dictionary<string, string[]>> Probes,
                                      Dictionary<string, Dictionary<string, StorageLabel[]>> Labels);

    /// <summary>A stored state, under the keys <c>Format</c>, <c>Answers</c>, <c>Labels</c> and <c>Notes</c>.</summary>
    /// <param name="Format">How the state is written.</param>
    /// <param name="Answers">The findings of each probe whose answer differs from the base, by class and name.</param>
    /// <param name="Labels">The labels of findings of <paramref name="Answers"/> the base does not label, by class and name.</param>
    /// <param name="Notes">The notes of each probe, by class and name.</param>
    internal sealed record StoredAnswers(string Format, Dictionary<string, Dictionary<string, string[]>> Answers,
                                         Dictionary<string, Dictionary<string, StorageLabel[]>> Labels,
                                         Dictionary<string, Dictionary<string, StorageNote[]>> Notes);
}
