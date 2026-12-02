using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using Xunit;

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
internal sealed record StorageLabel(string Identity, string Sites, string Rule, StorageRace Race, string[] Names, string Why);

/// <summary>The window storage base covers the three families of window probes exactly, its labels are whole, and the checks over
/// it refuse what they must.</summary>
public sealed class WindowStorageBaseTests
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

    /// <summary>The answer of <c>span-read</c> passes the check against the base, and the same answer with its finding given twice
    /// fails it: the check counts each finding as often as the analysis gives it.</summary>
    [Fact]
    public async Task An_extra_copy_of_a_finding_fails_the_base()
    {
        var probe = MemoryWindowProbeTests.Probe(SPAN_READ);
        var result = await WindowHeapProbeRecord.AnalyzeAsync(probe);
        var twice = result with { Findings = [.. result.Findings, Assert.Single(result.Findings)] };

        WindowStorageBase.AssertAnswersAsTheBase(nameof(MemoryWindowProbeTests), SPAN_READ, probe, result);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            WindowStorageBase.AssertAnswersAsTheBase(nameof(MemoryWindowProbeTests), SPAN_READ, probe, twice));
    }
}

/// <summary>The base the window storage work compares with: the site-qualified findings of every probe of
/// <see cref="WindowFieldProbeTests"/>, <see cref="WindowHeapProbeTests"/> and <see cref="MemoryWindowProbeTests"/> on one engine,
/// each as often as the analysis gives it, recorded in <c>WindowStorageBase.json</c> with the commit of that engine, the format of a
/// finding and a label for each finding by its identity, sites and rule: whether the sites race on that storage on .NET, the names
/// the storage may be shown under and why. A probe's answer equals the base exactly.</summary>
internal static class WindowStorageBase
{
    private const string FINDING_PART_SEPARATOR = " || ";

    private static readonly JsonSerializerOptions Options = new()
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    private static readonly Lazy<string> StoredText = new(() => File.ReadAllText(RepositoryFiles.FindRepositoryFile(
        "plugins", "concurrency-hunter", "src", "ConcurrencyHunter.Core.Tests", "Engine", "WindowStorageBase.json")));

    private static readonly Lazy<StoredBase> Stored = new(() => Parse(StoredText.Value));

    /// <summary>The text of <c>WindowStorageBase.json</c>.</summary>
    internal static string Text => StoredText.Value;

    /// <summary>The commit whose engine the base was recorded on.</summary>
    internal static string Engine => Stored.Value.Engine;

    /// <summary>The probes the base records, by class and name.</summary>
    internal static IReadOnlyDictionary<string, Dictionary<string, string[]>> Probes => Stored.Value.Probes;

    /// <summary>Reads JSON as the base is read: every constructor parameter must be present, and no object names a property
    /// twice.</summary>
    /// <typeparam name="T">The type to read.</typeparam>
    /// <param name="json">The JSON text.</param>
    internal static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;

    /// <summary>Reads a base from its text.</summary>
    /// <param name="json">The text of a base.</param>
    internal static StoredBase Parse(string json) => Deserialize<StoredBase>(json);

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
                Assert.Equal(labels.Length, labels.DistinctBy(label => (label.Identity, label.Sites, label.Rule)).Count());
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
    internal static bool Labels(string finding, StorageLabel label)
    {
        var parts = finding.Split(FINDING_PART_SEPARATOR, StringSplitOptions.None);
        return label.Identity == parts[1] && label.Sites == parts[2] && label.Rule == parts[0].Split(' ', 2)[0];
    }

    /// <summary>Asserts that a probe's site-qualified findings, each as often as the analysis gives it, are exactly its findings in
    /// the base.</summary>
    /// <param name="section">The class that owns the probe.</param>
    /// <param name="name">The probe's name in that class.</param>
    /// <param name="probe">The probe, for its markers.</param>
    /// <param name="result">The probe's analysis.</param>
    internal static void AssertAnswersAsTheBase(string section, string name, HostedServiceProbe probe, AnalysisResult result) =>
        Assert.Equal(Probes[section][name], WindowHeapProbeRecord.SiteFindingList(result, WindowHeapProbeRecord.Markers(probe)));

    /// <summary>A stored base: the engine's commit, the format of a finding, the findings of each probe by class and the labels of
    /// each probe by class, under the keys <c>Engine</c>, <c>Format</c>, <c>Probes</c> and <c>Labels</c>.</summary>
    /// <param name="Engine">The commit whose engine the findings were recorded on.</param>
    /// <param name="Format">How a finding and a label are written.</param>
    /// <param name="Probes">The findings of each probe in ordinal order, each as often as the analysis gives it, by class and
    /// name.</param>
    /// <param name="Labels">The labels of each probe, by class and name.</param>
    internal sealed record StoredBase(string Engine, string Format, Dictionary<string, Dictionary<string, string[]>> Probes,
                                      Dictionary<string, Dictionary<string, StorageLabel[]>> Labels);
}
