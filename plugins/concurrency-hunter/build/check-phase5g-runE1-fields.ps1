<#
.SYNOPSIS
The gate checks of run 5g E1 "windows as heap values" (#554, #563, #552, #545), slice 3: the grid of window fields, landed as probe
fixtures with slice 2's answers (D-0048).

.DESCRIPTION
-Step field-truth checks task 9 (the grid's fixtures and truths, run by nothing); -Step field-base task 10 (the answers of slice 2);
-Step field-probes task 13 and slice 3's complete acceptance (G3): the grid with its F-0256 controls and the review's facts, pinned
at HEAD's answers, the engine left as HEAD has it. Each step holds the test inventory its own task had (F-0260). Every step reads
HEAD as the commit of slice 2 and checks the scope of the change over the whole worktree against it. Exits 0 when every check
passes, otherwise prints the failing check and exits 1.

.PARAMETER Step
field-truth, field-base or field-probes.

.PARAMETER TrxDirectory
The directory of the step's test run; required for every step but field-truth, which runs no test.
#>
param(
    [Parameter(Mandatory)][ValidateSet('field-truth', 'field-base', 'field-probes')][string] $Step,
    [string] $TrxDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# git's output is UTF-8 and the record is Russian; a host without a console may refuse the setting, and then keeps its own.
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

# The commit of slice 2, which every step reads as HEAD.
$SLICE2_COMMIT = 'e2f56b310b3bcb2604e430dc3685d8336372d634'

$SCRIPT = 'build/check-phase5g-runE1-fields.ps1'
$FIELD_FIXTURES = 'src/ConcurrencyHunter.Core.Tests/Engine/WindowFieldProbeFixtures.cs'
$FIELD_TESTS = 'src/ConcurrencyHunter.Core.Tests/Engine/WindowFieldProbeTests.cs'
$FIELD_ANSWERS = 'src/ConcurrencyHunter.Core.Tests/Engine/WindowFieldSlice2Answers.json'
$MEMORY_TESTS = 'src/ConcurrencyHunter.Core.Tests/Engine/MemoryWindowProbeTests.cs'
$HEAP_TESTS = 'src/ConcurrencyHunter.Core.Tests/Engine/WindowHeapProbeTests.cs'
$HEAP_FIXTURES = 'src/ConcurrencyHunter.Core.Tests/Engine/WindowHeapProbeFixtures.cs'
$BASELINE = 'build/test-baseline.txt'
$RECORD = 'docs/runs/5g-E1.md'
$COMMIT_DRAFT = 'scratch/e1/commit-message-slice3.txt'
$COMMENT_URL_FILE = 'scratch/e1/issue-545-comment-2.txt'
$FIELD_BASE_COPY = 'scratch/e1/field-base/WindowFieldProbeTests.cs'
# Task 9's fixtures and task 10's answers record as they were pinned, kept beside the copy of the class (F-0263, F-0264).
$FIXTURES_COPY = 'scratch/e1/field-base/WindowFieldProbeFixtures.cs'
$ANSWERS_COPY = 'scratch/e1/field-base/WindowFieldSlice2Answers.json'
# The only lines of task 9's fixtures task 13 may change: the deep types split into a shared chain and two last structs, and the
# fixture record gaining the controls' parameter (D-0048).
$FIXTURE_LINES_TASK13_CHANGES = @('^\s*private const string DEEP_TYPES = """$', '^\s*public struct D8 \{ public int\[\] Cells; public Memory<int> Window; \}$',
                                  '^\s*bool NeedsTie = false, string\[\]\? AlternateTruth = null, string\? MatchSetAtSite = null\);$')
$ATTEMPT = 'scratch/e1/slice3-attempt'
$FIELD_CLASS = 'ConcurrencyHunter.Core.Tests.Engine.WindowFieldProbeTests.'
$NEIGHBOUR_FACT = 'Answers_differ_from_slice_2_only_as_named'
$DIFFERENCES_DECLARATION = 'Dictionary<string, FieldDifference> Differences'

# R23's 44 probes, in the plan's order: tasks 9 and 10.
$GRID_PROBES = @(
    'field-conversion', 'field-as-memory', 'field-memory-ctor', 'field-read-only-read', 'field-other-cell', 'field-local-slice',
    'field-handed-to-a-callee', 'field-of-a-per-call-object', 'field-of-another-object', 'field-of-a-nested-holder', 'field-static',
    'field-over-its-own-array', 'field-of-two-arrays', 'field-with-a-start', 'callee-of-another-object', 'callee-of-two-arrays',
    'field-first-holder-wider', 'field-window-tie', 'field-read-feeds-a-write', 'field-read-other-cell', 'callee-read-feeds-a-write',
    'mixed-read-feeds-a-write', 'callee-first-holder-wider', 'field-struct-cell-member', 'field-struct-member-window-first',
    'callee-struct-cell-member', 'callee-of-a-per-call-object', 'callee-array-of-a-per-call-object', 'field-effect-keeps-its-place',
    'field-array-past-the-depth-bound', 'field-window-past-the-depth-bound', 'callee-array-past-the-depth-bound',
    'callee-window-past-the-depth-bound', 'field-array-at-the-depth-bound', 'field-window-at-the-depth-bound', 'field-ref-local',
    'field-ref-cell-argument', 'field-ref-return', 'field-ref-iteration', 'field-conditional-ref', 'field-ref-readonly-local',
    'field-in-cell-argument', 'field-ref-readonly-return', 'field-ref-readonly-iteration')
# The four controls of F-0256's inputs task 13 adds (D-0048).
$CONTROL_PROBES = @('field-alias-beside-a-deep-write', 'callee-alias-beside-a-deep-write', 'field-holder-beside-a-deep-field',
                    'callee-holder-beside-a-deep-field')
$ALL_PROBES = $GRID_PROBES + $CONTROL_PROBES

$FIELD_THEORIES = @('Probe_answers_as_run_time_calls_for_or_as_its_named_difference', 'Window_site_names_its_holder',
                    'Probe_differs_from_slice_2_only_as_named')
# Task 9's two facts, and the three the first code review added (F-0248, F-0253), which task 13 keeps.
$GRID_FACTS = @('Every_difference_names_a_probe_and_differs_from_its_truth',
                'Source_window_fields_in_a_framework_named_assembly_keep_their_names')
$REVIEW_FACTS = @('Window_cell_through_a_per_call_alias_keeps_its_pair', 'Window_handed_on_through_a_per_call_alias_keeps_its_pair',
                  'Unknown_effect_through_a_window_declared_first_keeps_its_place')

# Each probe's route (the part of the withdrawn R25 (a) or (b) that would change its answer) and its tie flag (R26, task 11).
$ROUTES = @{
    'field-conversion' = 'Direct'; 'field-as-memory' = 'Direct'; 'field-memory-ctor' = 'Direct'; 'field-read-only-read' = 'Direct'
    'field-other-cell' = 'Direct'; 'field-local-slice' = 'Direct'; 'field-static' = 'Direct'; 'field-of-two-arrays' = 'Direct'
    'field-first-holder-wider' = 'Direct'; 'field-read-feeds-a-write' = 'Direct'; 'field-read-other-cell' = 'Direct'
    'mixed-read-feeds-a-write' = 'Direct'; 'field-window-at-the-depth-bound' = 'Direct'; 'field-of-a-per-call-object' = 'Direct'
    'field-of-another-object' = 'Direct'; 'field-of-a-nested-holder' = 'Direct'; 'field-array-at-the-depth-bound' = 'Direct'
    'field-handed-to-a-callee' = 'Callee'; 'callee-of-two-arrays' = 'Callee'; 'callee-read-feeds-a-write' = 'Callee'
    'callee-first-holder-wider' = 'Callee'; 'callee-of-another-object' = 'Callee'; 'callee-of-a-per-call-object' = 'Callee'
    'field-ref-local' = 'Either'; 'field-ref-cell-argument' = 'Either'; 'field-ref-return' = 'Either'; 'field-ref-iteration' = 'Either'
    'field-conditional-ref' = 'Either'; 'field-ref-readonly-local' = 'Either'; 'field-in-cell-argument' = 'Either'
    'field-ref-readonly-return' = 'Either'; 'field-ref-readonly-iteration' = 'Either'
    'field-over-its-own-array' = 'None'; 'field-with-a-start' = 'None'; 'field-window-tie' = 'None'; 'field-effect-keeps-its-place' = 'None'
    'field-struct-cell-member' = 'None'; 'field-struct-member-window-first' = 'None'; 'callee-struct-cell-member' = 'None'
    'field-array-past-the-depth-bound' = 'None'; 'field-window-past-the-depth-bound' = 'None'
    'callee-array-past-the-depth-bound' = 'None'; 'callee-window-past-the-depth-bound' = 'None'
    'callee-array-of-a-per-call-object' = 'None'
    'field-alias-beside-a-deep-write' = 'None'; 'callee-alias-beside-a-deep-write' = 'None'
    'field-holder-beside-a-deep-field' = 'None'; 'callee-holder-beside-a-deep-field' = 'None'
}
$TIED = @('field-of-a-per-call-object', 'field-of-another-object', 'field-of-a-nested-holder', 'field-array-at-the-depth-bound',
          'callee-of-another-object', 'callee-of-a-per-call-object')

# The SHA-256 the orchestrator wrote after each task: the fixtures file after task 9, the answers record and the copy of the class
# after task 10.
$FIXTURES_SHA256 = '1176DF25BAB0EFF43E1094DF1172C41AE479843150E233AB81E2C88A7FB66A95'
$ANSWERS_SHA256 = 'A25DDC1DBF6EBB9FABDB6B5FF24E3ADBF60D8188FDC095181A14311C5108BFE0'
# The copy of task 10's class carries the reasons as the coordinator's review reworded them, issue numbers and TD limits without
# the run's decision and finding identifiers; its answers and observations are task 10's.
$FIELD_BASE_COPY_SHA256 = '15D25ACFEE82786BE537A59CB4B9F536623997E689330BD0D1363D006D61B0FA'

$RECORD_HEADING = '## #545'
$RECORD_SUBSECTIONS = @('### Причина', '### Что пробовали', '### Сетка форм', '### Прогоны')
# The one sentence D-0043 adds to the end of the first paragraph of `## #552`'s `### Стоимость` (F-0221), and the text it follows.
$D0043_ANCHOR = 'Ниже три прогона на сторону из `scratch/e1/cost/base.tsv` и `scratch/e1/cost/stack.tsv`.'
$D0043_SENTENCE = 'Столбец Accesses и избыток `x` ниже сняты с `result.Accesses`, то есть после свёртки: `PhaseOneAnalyzer` строит результат из `collection.Folded`, а accesses до свёртки в этом срезе не снимались.'

# The test names a step's task adds: the class's three theories over its probes and its facts, and one fact in each neighbour.
function Get-StepNames([string[]] $probes, [string[]] $facts) {
    return , @(@($FIELD_THEORIES | ForEach-Object { $theory = $_; $probes | ForEach-Object { "$FIELD_CLASS$theory(name: `"$_`")" } }) +
               @($facts | ForEach-Object { "$FIELD_CLASS$_" }) +
               @("ConcurrencyHunter.Core.Tests.Engine.MemoryWindowProbeTests.$NEIGHBOUR_FACT",
                 "ConcurrencyHunter.Core.Tests.Engine.WindowHeapProbeTests.$NEIGHBOUR_FACT"))
}

function Fail([string] $message) {
    Write-Host "FAIL: $message"
    exit 1
}

function Invoke-Git([string[]] $arguments) {
    $output = @(& git @arguments)
    if ($LASTEXITCODE -ne 0) { Fail "git $($arguments -join ' ') exited $LASTEXITCODE" }
    return , $output
}

# HEAD is the commit of slice 2, and the run is made from the plugin directory.
function Test-Head {
    $prefix = (Invoke-Git @('rev-parse', '--show-prefix'))[0].Trim()
    if ($prefix -ne 'plugins/concurrency-hunter/') { Fail "head: run from the plugin directory (git prefix '$prefix')" }
    $head = (Invoke-Git @('rev-parse', 'HEAD'))[0].Trim()
    if ($head -ne $SLICE2_COMMIT) { Fail "head: HEAD is $head, not slice 2's commit $SLICE2_COMMIT" }
}

# Every change against HEAD is one the step allows, with a status it allows, and every required path shows. The index is HEAD's:
# slice 3 stages nothing.
function Test-Scope([hashtable] $allowed, [string[]] $required) {
    $prefix = 'plugins/concurrency-hunter/'
    $lines = Invoke-Git @('status', '--porcelain=v1', '--untracked-files=all')
    $entries = @(foreach ($line in $lines) {
        $path = $line.Substring(3)
        if (-not $path.StartsWith($prefix, [StringComparison]::Ordinal)) { Fail "scope: a change outside the plugin: $line" }
        [pscustomobject]@{ Status = $line.Substring(0, 2); Path = $path.Substring($prefix.Length); Line = $line }
    })
    $all = @{ $SCRIPT = @('??') } + $allowed
    foreach ($entry in $entries) {
        if (-not $all.ContainsKey($entry.Path)) { Fail "scope: a change outside the allowed set: $($entry.Line)" }
        if ($all[$entry.Path] -cnotcontains $entry.Status) { Fail "scope: $($entry.Path) shows '$($entry.Status)', not $($all[$entry.Path] -join ' or ')" }
    }
    foreach ($path in @($SCRIPT) + @($required)) {
        if (-not ($entries | Where-Object { $_.Path -ceq $path })) { Fail "scope: $path does not show" }
    }
}

# The engine is HEAD's, byte for byte (D-0048).
function Test-NoEngineChange {
    & git diff --quiet HEAD -- src/ConcurrencyHunter.Analysis src/ConcurrencyHunter.Core
    if ($LASTEXITCODE -ne 0) { Fail 'engine: an engine file differs from HEAD' }
}

function Test-BaselineUnchanged {
    & git diff --quiet HEAD -- $BASELINE
    if ($LASTEXITCODE -ne 0) { Fail "baseline: $BASELINE differs from HEAD" }
}

function Get-FileSha([string] $path) { return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash }

# A file's SHA-256 is the one the orchestrator wrote after the task named.
function Test-Pinned([string] $path, [string] $hash, [string] $task) {
    if (-not $hash) { Fail "pin: the orchestrator has not written the SHA-256 of $path after $task" }
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Fail "pin: $path does not exist" }
    $actual = Get-FileSha $path
    if ($actual -ne $hash) { Fail "pin: $path changed since $task (SHA-256 $actual)" }
}

# The probe names of the fixtures file's Probes dictionary are exactly the step's, none repeated, none longer than 50 characters.
function Test-FixtureProbes([string[]] $probes) {
    if (-not (Test-Path -LiteralPath $FIELD_FIXTURES -PathType Leaf)) { Fail "fields: $FIELD_FIXTURES does not exist" }
    $names = Get-ProbeKeys (Get-Content -LiteralPath $FIELD_FIXTURES -Raw)
    if (@($names | Sort-Object -Unique -CaseSensitive).Count -ne $names.Count) { Fail 'fields: a probe name repeats in the fixtures file' }
    $difference = @(Compare-Object -ReferenceObject $probes -DifferenceObject $names -CaseSensitive)
    if ($difference.Count -ne 0) {
        Fail "fields: the fixtures' probes differ from the step's $($probes.Count): $(($difference | Select-Object -First 10 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join '; ')"
    }
    foreach ($name in $probes) { if ($name.Length -gt 50) { Fail "fields: the probe name '$name' is longer than 50 characters" } }
}

# The new class declares the three theories and the step's facts.
function Test-ClassMembers([string[]] $facts) {
    if (-not (Test-Path -LiteralPath $FIELD_TESTS -PathType Leaf)) { Fail "fields: $FIELD_TESTS does not exist" }
    $source = Get-Content -LiteralPath $FIELD_TESTS -Raw
    foreach ($member in $FIELD_THEORIES + $facts) {
        if (-not [regex]::IsMatch($source, "\b(public\s+)?(async\s+)?(void|Task)\s+$member\s*\(")) { Fail "fields: $FIELD_TESTS declares no $member" }
    }
}

# The probe names of a fixtures dictionary.
function Get-ProbeKeys([string] $source) {
    return , @([regex]::Matches($source, '(?m)^\s*\["(?<name>[a-z0-9-]+)"\]\s*=') | ForEach-Object { $_.Groups['name'].Value })
}

# The entries of a C# dictionary initializer `<declaration> = new(...) { ... };` at four spaces of indentation, by key: each entry's
# text from its `["key"] =` line up to the next entry or the end of the block.
function Get-DictionaryEntries([string] $source, [string] $declaration, [string] $what) {
    $match = [regex]::Match($source.Replace("`r`n", "`n"), "$declaration\s*=\s*new\([^)]*\)\s*(\{(?<body>.*?)\n    \})?;", 'Singleline')
    if (-not $match.Success) { Fail "dictionary: $what has no dictionary the script can read" }
    $entries = [ordered]@{}
    if (-not $match.Groups['body'].Success) { return $entries }
    $body = $match.Groups['body'].Value
    $starts = @([regex]::Matches($body, '(?m)^\s*\["(?<name>[a-z0-9-]+)"\]\s*='))
    for ($i = 0; $i -lt $starts.Count; $i++) {
        $end = if ($i + 1 -lt $starts.Count) { $starts[$i + 1].Index } else { $body.Length }
        $name = $starts[$i].Groups['name'].Value
        if ($entries.Contains($name)) { Fail "dictionary: $what repeats the key '$name'" }
        $entries[$name] = $body.Substring($starts[$i].Index, $end - $starts[$i].Index).Trim()
    }
    return $entries
}

# The fixtures' route and tie flag of every probe the step names are the script's (R26, task 11).
function Test-FixtureRoutes([string[]] $probes) {
    $entries = Get-DictionaryEntries (Get-Content -LiteralPath $FIELD_FIXTURES -Raw) 'Dictionary<string, FieldProbe> Probes' $FIELD_FIXTURES
    foreach ($name in $probes) {
        $text = $entries[$name]
        # PowerShell's variable names ignore case: these locals must not be $routes or $tied.
        $declared = @([regex]::Matches($text, '\bRoute\.(?<route>None|Direct|Callee|Either)\b') | ForEach-Object { $_.Groups['route'].Value })
        if ($declared.Count -ne 1) { Fail "routes: $name declares $($declared.Count) routes" }
        if ($declared[0] -cne $ROUTES[$name]) { Fail "routes: $name is routed $($declared[0]), not $($ROUTES[$name])" }
        $hasTie = [regex]::IsMatch($text, '\bNeedsTie:\s*true\b')
        if ($hasTie -ne ($TIED -ccontains $name)) { Fail "routes: $name's tie flag is $hasTie, not $($TIED -ccontains $name)" }
    }
}

# Every trx of a run's directory, one per test project: Completed with no failure; every required name exactly once, Passed; for
# every class named, every row of HEAD's baseline for it that is Passed there passed here, and at least one case of it ran.
function Test-RunDirectory([string] $directory, [string[]] $required, [string[]] $classes, [int] $projects) {
    if (-not $directory -or -not (Test-Path -LiteralPath $directory -PathType Container)) { Fail "run: the directory '$directory' does not exist" }
    $files = @(Get-ChildItem -LiteralPath $directory -Filter *.trx -File)
    if ($files.Count -ne $projects) { Fail "run: $directory holds $($files.Count) trx, not $projects" }
    $outcomes = @{}
    foreach ($file in $files) {
        $text = Get-Content -LiteralPath $file.FullName -Raw
        if ([string]::IsNullOrWhiteSpace($text)) { Fail "run: $($file.Name) is empty" }
        try { $xml = [xml] $text } catch { Fail "run: $($file.Name) is not well-formed XML" }
        if ($xml.TestRun.ResultSummary.outcome -ne 'Completed') { Fail "run: $($file.Name) outcome is '$($xml.TestRun.ResultSummary.outcome)'" }
        if ($xml.TestRun.ResultSummary.Counters.failed -ne '0') { Fail "run: $($file.Name) shows failed=`"$($xml.TestRun.ResultSummary.Counters.failed)`"" }
        foreach ($result in @($xml.TestRun.Results.UnitTestResult)) {
            if (-not $outcomes.ContainsKey($result.testName)) { $outcomes[$result.testName] = [System.Collections.Generic.List[string]]::new() }
            $outcomes[$result.testName].Add($result.outcome)
        }
    }
    foreach ($name in $required) {
        if (-not $outcomes.ContainsKey($name)) { Fail "run: $name did not run" }
        if ($outcomes[$name].Count -ne 1 -or $outcomes[$name][0] -ne 'Passed') { Fail "run: $name ran as $($outcomes[$name] -join ', ')" }
    }
    $head = Invoke-Git @('show', "HEAD:./$BASELINE")
    foreach ($class in $classes) {
        if (-not ($outcomes.Keys | Where-Object { $_.Contains(".$class.") })) { Fail "run: no case of $class ran" }
        foreach ($row in @($head | Where-Object { $_.EndsWith("`tPassed") -and $_.Contains(".$class.") })) {
            $name = ($row -split "`t", 2)[0]
            if (-not $outcomes.ContainsKey($name) -or $outcomes[$name] -notcontains 'Passed') { Fail "run: $name, Passed in HEAD's baseline, did not pass" }
        }
    }
}

# The baseline against HEAD: no row removed or changed; the added rows exactly the names given, each `<name>` TAB `Passed`; the
# file in the recorder's order (PowerShell's case-sensitive Sort-Object on the full name).
function Test-Baseline([string[]] $names) {
    $head = Invoke-Git @('show', "HEAD:./$BASELINE")
    $work = @(Get-Content -LiteralPath $BASELINE)
    $headRows = [System.Collections.Generic.HashSet[string]]::new([string[]] $head, [StringComparer]::Ordinal)
    $workRows = [System.Collections.Generic.HashSet[string]]::new([string[]] $work, [StringComparer]::Ordinal)
    if ($headRows.Count -ne $head.Count) { Fail 'baseline: the file at HEAD repeats a row' }
    if ($workRows.Count -ne $work.Count) { Fail 'baseline: the working file repeats a row' }
    $lost = @($head | Where-Object { -not $workRows.Contains($_) })
    if ($lost.Count -ne 0) { Fail "baseline: rows of HEAD removed or changed: $(($lost | Select-Object -First 10) -join '; ')" }
    $added = @($work | Where-Object { -not $headRows.Contains($_) })
    $wanted = @($names | ForEach-Object { "$_`tPassed" })
    $difference = @(Compare-Object -ReferenceObject $wanted -DifferenceObject $added -CaseSensitive)
    if ($difference.Count -ne 0 -or $added.Count -ne $wanted.Count) {
        Fail "baseline: the added rows differ from the $($wanted.Count) expected Passed rows: $(($difference | Select-Object -First 20 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join '; ')"
    }
    $rowNames = @($work | ForEach-Object { ($_ -split "`t", 2)[0] })
    $sorted = @($rowNames | Sort-Object -CaseSensitive)
    for ($i = 0; $i -lt $rowNames.Count; $i++) {
        if ($rowNames[$i] -cne $sorted[$i]) { Fail "baseline: row $($i + 1) '$($rowNames[$i])' is out of the recorder's order (expected '$($sorted[$i])')" }
    }
}

# The answers record holds, for each of the three classes, exactly its probes, and the new class's window-side accesses under a
# section of their own, in the shape the class reads (task 10, D-0045).
function Test-AnswersRecord([string[]] $probes) {
    if (-not (Test-Path -LiteralPath $FIELD_ANSWERS -PathType Leaf)) { Fail "answers: $FIELD_ANSWERS does not exist" }
    try { $record = Get-Content -LiteralPath $FIELD_ANSWERS -Raw | ConvertFrom-Json -AsHashtable } catch { Fail "answers: $FIELD_ANSWERS is not JSON" }
    $headMemory = (Invoke-Git @('show', "HEAD:./$MEMORY_TESTS")) -join "`n"
    $memoryProbes = @((Get-DictionaryEntries $headMemory 'Dictionary<string, \(HostedServiceProbe Probe, string\[\] Truth\)> Probes' "HEAD's $MEMORY_TESTS").Keys)
    $heapProbes = Get-ProbeKeys ((Invoke-Git @('show', "HEAD:./$HEAP_FIXTURES")) -join "`n")
    $sections = @{ WindowFieldProbeTests = $probes; 'WindowFieldProbeTests.Accesses' = $probes
                   MemoryWindowProbeTests = $memoryProbes; WindowHeapProbeTests = $heapProbes }
    $extra = @($record.Keys | Where-Object { -not $sections.ContainsKey($_) })
    if ($extra.Count -ne 0) { Fail "answers: the record has sections no class reads: $($extra -join ', ')" }
    foreach ($section in $sections.Keys) {
        if (-not $record.ContainsKey($section)) { Fail "answers: the record has no section $section" }
        $difference = @(Compare-Object -ReferenceObject @($sections[$section]) -DifferenceObject @($record[$section].Keys) -CaseSensitive)
        if ($difference.Count -ne 0) {
            Fail "answers: $section's probes differ from its class's: $(($difference | Select-Object -First 10 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join '; ')"
        }
    }
}

# The first and last line (0-based) of a method's declaration and body, found by its name and its braces.
function Get-MethodRange([string[]] $lines, [string] $name) {
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -notmatch "^\s*(?:(?:private|internal|public|protected|static|readonly|unsafe|override|virtual|sealed|async|new|partial|extern)\s+)+[^=;]*?\b$name\s*(?:<[^>]*>)?\s*\(") { continue }
        # An expression body (`=>` before any `{`) ends at the first `;` outside braces; a block body at its closing brace.
        $rest = ($lines[$i..($lines.Count - 1)] -join "`n")
        $arrow = $rest.IndexOf('=>'); $brace = $rest.IndexOf('{')
        $expression = $arrow -ge 0 -and ($brace -lt 0 -or $arrow -lt $brace)
        $depth = 0; $opened = $false
        for ($j = $i; $j -lt $lines.Count; $j++) {
            foreach ($character in $lines[$j].ToCharArray()) {
                if ($character -eq '{') { $depth++; $opened = $true } elseif ($character -eq '}') { $depth-- }
            }
            if ($expression) { if ($depth -eq 0 -and $lines[$j].TrimEnd().EndsWith(';')) { return @($i, $j) } }
            elseif ($opened -and $depth -eq 0) { return @($i, $j) }
        }
    }
    Fail "method: no declaration of $name"
}

# A neighbouring class against HEAD (R24, F-0237, F-0259): no line of HEAD removed or changed, and every added line but a blank one
# in the new fact, its attributes and its XML comment, so its fixtures, differences, marked sites and slice 2 deltas are HEAD's.
function Test-NeighbourOnlyGainsTheFact([string] $path) {
    [string[]] $work = @(Get-Content -LiteralPath $path)
    $fact = Get-MethodRange $work $NEIGHBOUR_FACT
    while ($fact[0] -gt 0 -and $work[$fact[0] - 1] -match '^\s*(\[|///)') { $fact[0]-- }
    $diff = Invoke-Git @('diff', '-U0', '--no-color', 'HEAD', '--', $path)
    $new = 0
    foreach ($line in $diff) {
        if ($line -match '^@@ -[0-9]+(,[0-9]+)? \+(?<n>[0-9]+)(,[0-9]+)? @@') { $new = [int] $Matches['n'] - 1; continue }
        if ($line.StartsWith('---') -or $line.StartsWith('+++') -or $line.StartsWith('\')) { continue }
        if ($line.StartsWith('-')) { Fail "neighbour: $path removes or changes a line of HEAD: $($line.Trim())" }
        if (-not $line.StartsWith('+')) { continue }
        $index = $new; $new++
        if ([string]::IsNullOrWhiteSpace($line.Substring(1))) { continue }
        if ($index -lt $fact[0] -or $index -gt $fact[1]) { Fail "neighbour: $path adds line $($index + 1) outside $NEIGHBOUR_FACT : $($line.Trim())" }
    }
}

# The new class's Differences name only probes, or framework-field-control.
function Test-FieldDifferences([string[]] $probes) {
    $entries = Get-DictionaryEntries (Get-Content -LiteralPath $FIELD_TESTS -Raw) $DIFFERENCES_DECLARATION $FIELD_TESTS
    foreach ($name in $entries.Keys) {
        if ($probes -cnotcontains $name -and $name -cne 'framework-field-control') { Fail "differences: '$name' names no probe" }
    }
    return $entries
}

# With the engine HEAD's, the class pins HEAD's answers (D-0048): every Differences entry of task 10's copy stands as the copy has
# it, an added entry only for a control of F-0256, and the slice 3 deltas are empty.
function Test-PinnedDifferences {
    Test-Pinned $FIELD_BASE_COPY $FIELD_BASE_COPY_SHA256 'task 10'
    $now = Test-FieldDifferences $ALL_PROBES
    $before = Get-DictionaryEntries (Get-Content -LiteralPath $FIELD_BASE_COPY -Raw) $DIFFERENCES_DECLARATION $FIELD_BASE_COPY
    foreach ($name in $before.Keys) {
        if (-not $now.Contains($name)) { Fail "differences: task 10's entry of $name is gone" }
        if ($now[$name] -cne $before[$name]) { Fail "differences: the entry of $name differs from task 10's" }
    }
    foreach ($name in $now.Keys) {
        if (-not $before.Contains($name) -and $CONTROL_PROBES -cnotcontains $name) { Fail "differences: $name has an entry task 10 did not give it" }
    }
    $source = Get-Content -LiteralPath $FIELD_TESTS -Raw
    foreach ($delta in 'Removed', 'Added') {
        $entries = Get-DictionaryEntries $source "Dictionary<string, FindingDelta\[\]> $delta" $FIELD_TESTS
        if ($entries.Count -ne 0) { Fail "differences: $delta holds $($entries.Count) entries; with HEAD's engine the slice 3 deltas are empty" }
    }
}

# Task 9's 44 fixtures and truths stand as they were fixed before the base was measured (F-0263): each of their Probes entries is
# task 9's character for character, and of task 9's other lines only those task 13 names change.
function Test-FixturesKeepTask9 {
    Test-Pinned $FIXTURES_COPY $FIXTURES_SHA256 'task 9'
    $now = Get-DictionaryEntries (Get-Content -LiteralPath $FIELD_FIXTURES -Raw) 'Dictionary<string, FieldProbe> Probes' $FIELD_FIXTURES
    $before = Get-DictionaryEntries (Get-Content -LiteralPath $FIXTURES_COPY -Raw) 'Dictionary<string, FieldProbe> Probes' $FIXTURES_COPY
    foreach ($name in $GRID_PROBES) {
        if ($now[$name] -cne $before[$name]) { Fail "fixtures: the entry of $name differs from task 9's" }
    }
    # git diff --no-index exits 1 when the files differ, so its exit code is no failure here.
    $diff = @(& git diff --no-index -U0 --no-color -- $FIXTURES_COPY $FIELD_FIXTURES)
    if ($LASTEXITCODE -gt 1) { Fail "fixtures: git diff --no-index exited $LASTEXITCODE" }
    foreach ($line in $diff) {
        if (-not $line.StartsWith('-') -or $line.StartsWith('---')) { continue }
        $text = $line.Substring(1).TrimEnd("`r")
        if ([string]::IsNullOrWhiteSpace($text)) { continue }
        if (-not ($FIXTURE_LINES_TASK13_CHANGES | Where-Object { $text -match $_ })) { Fail "fixtures: a line of task 9's fixtures changed: $($text.Trim())" }
    }
}

# Task 10's answers stand as recorded (F-0264): every value of its record is the current one, and the only additions are the four
# controls, in the two sections of the new class.
function Test-AnswersKeepTask10 {
    Test-Pinned $ANSWERS_COPY $ANSWERS_SHA256 'task 10'
    $now = Get-Content -LiteralPath $FIELD_ANSWERS -Raw | ConvertFrom-Json -AsHashtable
    $before = Get-Content -LiteralPath $ANSWERS_COPY -Raw | ConvertFrom-Json -AsHashtable
    foreach ($section in $before.Keys) {
        foreach ($name in $before[$section].Keys) {
            if (-not $now[$section].ContainsKey($name)) { Fail "answers: task 10's $section entry of $name is gone" }
            if (($now[$section][$name] | ConvertTo-Json -Compress -Depth 5) -cne ($before[$section][$name] | ConvertTo-Json -Compress -Depth 5)) {
                Fail "answers: task 10's $section entry of $name changed"
            }
        }
        foreach ($name in $now[$section].Keys) {
            if ($before[$section].ContainsKey($name)) { continue }
            if ($section -notlike 'WindowFieldProbeTests*' -or $CONTROL_PROBES -cnotcontains $name) { Fail "answers: $section gains $name, which is no control of F-0256" }
        }
    }
}

# The `private const string` declarations of a C# source, by name, each with its whole text up to its `;`.
function Get-StringConstants([string] $path) {
    [string[]] $lines = @(Get-Content -LiteralPath $path)
    $constants = @{}
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -notmatch '^\s*private const string (?<name>[A-Z_0-9]+)\s*=') { continue }
        $name = $Matches['name']
        $end = $i
        while ($end -lt $lines.Count -and -not $lines[$end].TrimEnd().EndsWith(';')) { $end++ }
        $constants[$name] = ($lines[$i..$end] -join "`n").Trim()
    }
    return $constants
}

# The reasons task 10's Differences name through the class's constants stand as task 10 wrote them (F-0265).
function Test-ReasonConstants {
    $now = Get-StringConstants $FIELD_TESTS
    $before = Get-StringConstants $FIELD_BASE_COPY
    foreach ($name in $before.Keys) {
        if (-not $now.ContainsKey($name)) { Fail "differences: the constant $name of task 10's class is gone" }
        if ($now[$name] -cne $before[$name]) { Fail "differences: the constant $name differs from task 10's" }
    }
}

function Test-Docs {
    & pwsh -NoProfile -File build/check-docs.ps1 *> $null
    if ($LASTEXITCODE -ne 0) { Fail "docs: build/check-docs.ps1 exited $LASTEXITCODE" }
}

# The record before `## #545` is HEAD's but for D-0043's sentence (F-0211, F-0221); its `## #545` section has task 13's four
# subsections, none empty, naming every probe and every Differences entry, the base's commit, the place of the patch and the issue 545
# comment's URL.
function Test-ProbeRecord {
    [string[]] $head = Invoke-Git @('show', "HEAD:./$RECORD")
    [string[]] $work = @(Get-Content -LiteralPath $RECORD)
    # The heading says what lands after the issue's number, as the record's other sections do.
    $start = [Array]::FindIndex($work, [Predicate[string]] { param($line) $line -ceq $RECORD_HEADING -or $line.StartsWith("$RECORD_HEADING ", [StringComparison]::Ordinal) })
    if ($start -lt 0) { Fail "record: $RECORD has no '$RECORD_HEADING' heading" }
    if (@($work | Where-Object { $_ -ceq $RECORD_HEADING -or $_.StartsWith("$RECORD_HEADING ", [StringComparison]::Ordinal) }).Count -ne 1) { Fail "record: '$RECORD_HEADING' stands more than once" }
    $before = @($work[0..($start - 1)])
    while ($before.Count -gt 0 -and -not $before[-1].Trim()) { $before = @($before[0..($before.Count - 2)]) }
    $original = @($head)
    while ($original.Count -gt 0 -and -not $original[-1].Trim()) { $original = @($original[0..($original.Count - 2)]) }
    if ($before.Count -ne $original.Count) { Fail "record: the text before '$RECORD_HEADING' has $($before.Count) lines, HEAD's $($original.Count)" }
    $added = 0
    for ($i = 0; $i -lt $original.Count; $i++) {
        if ($before[$i] -ceq $original[$i]) { continue }
        if ($original[$i].EndsWith($D0043_ANCHOR) -and $before[$i] -ceq "$($original[$i]) $D0043_SENTENCE") { $added++; continue }
        Fail "record: line $($i + 1) before '$RECORD_HEADING' differs from HEAD's other than by D-0043's sentence"
    }
    if ($added -ne 1) { Fail "record: D-0043's sentence stands $added times before '$RECORD_HEADING', not once" }

    $section = @($work[$start..($work.Count - 1)])
    $text = $section -join "`n"
    foreach ($heading in $RECORD_SUBSECTIONS) {
        $index = [Array]::IndexOf($section, $heading)
        if ($index -lt 0) { Fail "record: '$RECORD_HEADING' has no '$heading'" }
        $end = $index + 1
        while ($end -lt $section.Count -and -not $section[$end].StartsWith('#')) { $end++ }
        if (-not (@($section[($index + 1)..($end - 1)] | Where-Object { $_.Trim() }))) { Fail "record: '$heading' is empty" }
    }
    foreach ($probe in $ALL_PROBES) { if (-not $text.Contains("``$probe``")) { Fail "record: '$RECORD_HEADING' does not name the probe $probe" } }
    $differences = Get-DictionaryEntries (Get-Content -LiteralPath $FIELD_TESTS -Raw) $DIFFERENCES_DECLARATION $FIELD_TESTS
    foreach ($name in $differences.Keys) { if (-not $text.Contains("``$name``")) { Fail "record: '$RECORD_HEADING' does not name the difference $name" } }
    # The section says the engine stays the base's and where the withdrawn attempt lies.
    foreach ($token in $SLICE2_COMMIT.Substring(0, 8), $ATTEMPT) { if (-not $text.Contains($token)) { Fail "record: '$RECORD_HEADING' does not name $token" } }
    if (-not (Test-Path -LiteralPath $COMMENT_URL_FILE -PathType Leaf)) { Fail "record: $COMMENT_URL_FILE does not exist" }
    $url = (Get-Content -LiteralPath $COMMENT_URL_FILE -Raw).Trim()
    if ($url -notmatch '^https://github\.com/dlin10/ai-coding-plugins/issues/545#issuecomment-[0-9]+$') { Fail "record: $COMMENT_URL_FILE holds '$url', not the URL of a comment on issue 545" }
    if (-not $text.Contains($url)) { Fail "record: '$RECORD_HEADING' does not cite the issue 545 comment $url" }
}

# The commit draft: one English line ending `(#545, run 5g E1)`, with no trailer and no word of the gate or the suite.
function Test-CommitDraft {
    if (-not (Test-Path -LiteralPath $COMMIT_DRAFT -PathType Leaf)) { Fail "commit: $COMMIT_DRAFT does not exist" }
    $lines = @(Get-Content -LiteralPath $COMMIT_DRAFT | Where-Object { $_.Trim() })
    if ($lines.Count -ne 1) { Fail "commit: $COMMIT_DRAFT holds $($lines.Count) lines, not one" }
    if (-not $lines[0].TrimEnd().EndsWith('(#545, run 5g E1)')) { Fail "commit: the draft does not end '(#545, run 5g E1)'" }
    if ($lines[0] -match '(?i)Co-Authored-By|\bgate\b|\bsuite\b|гейт|сюит') { Fail 'commit: the draft names a trailer, the gate or the suite' }
}

if ($GRID_PROBES.Count -ne 44 -or $ALL_PROBES.Count -ne 48) { Fail "inventory: the script holds $($GRID_PROBES.Count) and $($ALL_PROBES.Count) probes, not 44 and 48" }
if ($ROUTES.Count -ne 48 -or @($ALL_PROBES | Where-Object { -not $ROUTES.ContainsKey($_) }).Count -ne 0) { Fail 'inventory: the route table does not cover the 48 probes' }
Test-Head
switch ($Step) {
    'field-truth' {
        Test-Scope @{ $FIELD_FIXTURES = @('??'); $FIELD_TESTS = @('??') } @($FIELD_FIXTURES, $FIELD_TESTS)
        Test-NoEngineChange
        Test-BaselineUnchanged
        if (Test-Path -LiteralPath $FIELD_ANSWERS) { Fail "field-truth: $FIELD_ANSWERS exists before task 10" }
        Test-FixtureProbes $GRID_PROBES
        Test-ClassMembers $GRID_FACTS
    }
    'field-base' {
        $names = Get-StepNames $GRID_PROBES $GRID_FACTS
        if ($names.Count -ne 136) { Fail "inventory: task 10's names are $($names.Count), not 136" }
        Test-Scope @{ $FIELD_FIXTURES = @('??'); $FIELD_TESTS = @('??'); $FIELD_ANSWERS = @('??'); $MEMORY_TESTS = @(' M')
                      $HEAP_TESTS = @(' M'); $BASELINE = @(' M') } @($FIELD_FIXTURES, $FIELD_TESTS, $FIELD_ANSWERS, $MEMORY_TESTS, $HEAP_TESTS, $BASELINE)
        Test-NoEngineChange
        Test-Pinned $FIELD_FIXTURES $FIXTURES_SHA256 'task 9'
        Test-FixtureProbes $GRID_PROBES
        Test-ClassMembers $GRID_FACTS
        Test-FixtureRoutes $GRID_PROBES
        Test-RunDirectory $TrxDirectory $names @('WindowFieldProbeTests', 'MemoryWindowProbeTests', 'WindowHeapProbeTests') 1
        Test-Baseline $names
        Test-AnswersRecord $GRID_PROBES
        Test-NeighbourOnlyGainsTheFact $MEMORY_TESTS
        Test-NeighbourOnlyGainsTheFact $HEAP_TESTS
        $differences = Test-FieldDifferences $GRID_PROBES
        if (-not $differences.Contains('framework-field-control')) { Fail 'differences: task 10 records no framework-field-control entry (F-0214)' }
    }
    'field-probes' {
        $names = Get-StepNames $ALL_PROBES ($GRID_FACTS + $REVIEW_FACTS)
        if ($names.Count -ne 151) { Fail "inventory: task 13's names are $($names.Count), not 151" }
        Test-Scope @{ $FIELD_FIXTURES = @('??'); $FIELD_TESTS = @('??'); $FIELD_ANSWERS = @('??'); $MEMORY_TESTS = @(' M')
                      $HEAP_TESTS = @(' M'); $BASELINE = @(' M'); $RECORD = @(' M') } `
                   @($FIELD_FIXTURES, $FIELD_TESTS, $FIELD_ANSWERS, $MEMORY_TESTS, $HEAP_TESTS, $BASELINE, $RECORD)
        Test-NoEngineChange
        Test-FixtureProbes $ALL_PROBES
        Test-ClassMembers ($GRID_FACTS + $REVIEW_FACTS)
        Test-FixtureRoutes $ALL_PROBES
        Test-RunDirectory $TrxDirectory $names @('WindowFieldProbeTests', 'MemoryWindowProbeTests', 'WindowHeapProbeTests', 'CancellationCoverageTests') 1
        Test-Baseline $names
        Test-AnswersRecord $ALL_PROBES
        Test-FixturesKeepTask9
        Test-AnswersKeepTask10
        Test-NeighbourOnlyGainsTheFact $MEMORY_TESTS
        Test-NeighbourOnlyGainsTheFact $HEAP_TESTS
        Test-PinnedDifferences
        Test-ReasonConstants
        Test-Docs
        Test-ProbeRecord
        Test-CommitDraft
    }
}

Write-Host "PASS: $Step"
exit 0
