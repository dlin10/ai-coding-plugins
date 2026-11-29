<#
.SYNOPSIS
The gate checks of run 5g E1 "windows as heap values" (#554, #563, #552, #545), slice 1.

.DESCRIPTION
-Step probe checks the probe of issue 563 (task 1); -Step scope its scope alone (the stop path); -Step grid the grid of
forms of the iteration shortcut on the base engine (task 2); -Step final the whole slice (task 3, G1). Each step checks
the trx inventory, the rows added to build/test-baseline.txt and the scope of the change over the whole worktree.
Exits 0 when every check passes, otherwise prints the failing check and exits 1.

.PARAMETER Step
probe, scope, grid or final.

.PARAMETER Trx
The trx of the step's test run; required for every step but scope.
#>
param(
    [Parameter(Mandatory)][ValidateSet('probe', 'scope', 'grid', 'final')][string] $Step,
    [string] $Trx
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$PROBE_CLASS = 'ConcurrencyHunter.Core.Tests.Engine.IterationIndexBindingTests.'
$BOUND_FORMS = @('static-callee-method-group', 'static-callee-lambda', 'instance-callee-field-array', 'two-level-callee',
                 'async-callee-before-its-await', 'async-callee-before-await-method-group')
$TAIL_FORMS = @('async-callee-after-its-await-lambda', 'async-callee-after-its-await-method-group')
$PROBE_NAMES = @($BOUND_FORMS | ForEach-Object { "${PROBE_CLASS}Callee_write_binds_the_iteration_value(form: `"$_`")" }) +
               @($TAIL_FORMS | ForEach-Object { "${PROBE_CLASS}Write_after_the_callees_await_stands_in_its_tail(form: `"$_`")" })

$MATRIX_CLASS = 'ConcurrencyHunter.Core.Tests.Engine.IterationShortcutMatrixTests.'
$BASE_FORMS = @('direct', 'window-at-0', 'window-at-1', 'memory-at-1', 'cut-at-i', 'cut-at-i-cell-1', 'widened', 'narrowed',
                'moving', 'constant', 'start-field')
$ROUTES = @('callee', 'callee-field', 'callee-2', 'async-prefix', 'async-tail')
$TERM_FORMS = @('constant-left', 'nested-sums', 'twice', 'scaled', 'through-call')
$CELLS = @($BASE_FORMS | ForEach-Object { "$_@body" }) +
         @($ROUTES | ForEach-Object { $route = $_; $BASE_FORMS | Where-Object { $_ -ne 'start-field' } | ForEach-Object { "$_@$route" } }) +
         @($TERM_FORMS | ForEach-Object { "$_@body"; "$_@callee" }) +
         @('/method-group', '/foreach-indexed' | ForEach-Object { $suffix = $_; 'direct@body', 'window-at-1@body', 'direct@callee', 'window-at-1@callee' | ForEach-Object { "$_$suffix" } }) +
         @('direct@async-prefix/method-group', 'negative-offset@body', 'user-conversion@body',
           'caller-window-at-1', 'caller-window-at-i', 'caller-window-at-start',
           'callee-deep-marked', 'callee-deep-unmarked', 'sums-deep-marked', 'sums-deep-unmarked',
           'long-counter-narrowed', 'half-collision', 'float-collision', 'local-finally-direct', 'local-finally-callee',
           'foreach-local-direct', 'foreach-local-callee', 'for-local-body-direct', 'foreach-indexed-local-body',
           'foreach-partitioner-indexed', 'body-reused-by-a-call', 'body-recursing-into-itself', 'body-recursing-callee',
           'extension-group-for', 'extension-group-foreach', 'nested-loops-direct', 'nested-loops-callee',
           'recursive-loop-direct', 'sequential-loops-direct',
           'pair-direct-window-at-1', 'pair-windows-at-0-and-1', 'pair-memories-at-0-and-1', 'pair-direct-in-body-and-callee',
           'pair-window-at-1-in-body-and-callee', 'pair-direct-and-callee-window-at-1', 'pair-direct-cut-at-i',
           'pair-memory-and-span-at-1', 'pair-direct-constant', 'pair-callee-at-i-and-i-plus-1', 'pair-callee-and-async-prefix',
           'pair-read-direct-write-window-at-1', 'pair-read-and-write-direct', 'pair-direct-negative-offset',
           'pair-caller-window-and-direct', 'pair-converted-constant', 'body-of-two-targets', 'supplied-delegates', 'two-runs')
$MATRIX_NAMES = @($CELLS | ForEach-Object { "${MATRIX_CLASS}Cell_answers_its_base_and_its_truth(cell: `"$_`")" }) +
                @($CELLS | ForEach-Object { "${MATRIX_CLASS}Marked_access_has_its_base_mark(cell: `"$_`")" }) +
                @('Two_visits_of_one_site_on_the_base', 'Two_runs_on_the_base', 'Body_reused_by_a_call_on_the_base',
                  'Every_listed_cell_exists_and_every_axis_value_occurs' | ForEach-Object { "${MATRIX_CLASS}$_" })

function Fail([string] $message) {
    Write-Host "FAIL: $message"
    exit 1
}

function Invoke-Git([string[]] $arguments) {
    $output = @(& git @arguments)
    if ($LASTEXITCODE -ne 0) { Fail "git $($arguments -join ' ') exited $LASTEXITCODE" }
    return , $output
}

function Test-Run([string] $path, [string[]] $required) {
    if (-not $path -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { Fail "run: the trx '$path' does not exist" }
    $text = Get-Content -LiteralPath $path -Raw
    if ([string]::IsNullOrWhiteSpace($text)) { Fail "run: the trx '$path' is empty" }
    try { $xml = [xml] $text } catch { Fail "run: the trx '$path' is not well-formed XML: $($_.Exception.Message)" }

    $summary = $xml.TestRun.ResultSummary
    if ($summary.outcome -ne 'Completed') { Fail "run: ResultSummary outcome is '$($summary.outcome)', not 'Completed'" }
    if ($summary.Counters.failed -ne '0') { Fail "run: Counters show failed=`"$($summary.Counters.failed)`"" }

    $results = @($xml.TestRun.Results.UnitTestResult)
    $names = @($results | ForEach-Object { $_.testName })
    if (@($names | Sort-Object -Unique -CaseSensitive).Count -ne $names.Count) { Fail 'run: a testName repeats' }
    $difference = @(Compare-Object -ReferenceObject $required -DifferenceObject $names -CaseSensitive)
    if ($difference.Count -ne 0) {
        Fail "run: the testName set differs from the $($required.Count) required names: $(($difference | Select-Object -First 20 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join '; ')"
    }
    $notPassed = @($results | Where-Object { $_.outcome -ne 'Passed' })
    if ($notPassed.Count -ne 0) {
        Fail "run: not Passed: $(($notPassed | ForEach-Object { "$($_.testName) = $($_.outcome)" }) -join '; ')"
    }
}

function Test-Baseline([string[]] $names) {
    $head = Invoke-Git @('show', 'HEAD:./build/test-baseline.txt')
    $work = @(Get-Content -LiteralPath 'build/test-baseline.txt')

    $headRows = [System.Collections.Generic.HashSet[string]]::new([string[]] $head, [StringComparer]::Ordinal)
    $workRows = [System.Collections.Generic.HashSet[string]]::new([string[]] $work, [StringComparer]::Ordinal)
    if ($headRows.Count -ne $head.Count) { Fail 'baseline: the file at HEAD repeats a row' }
    if ($workRows.Count -ne $work.Count) { Fail 'baseline: the working file repeats a row' }

    $lost = @($head | Where-Object { -not $workRows.Contains($_) })
    if ($lost.Count -ne 0) { Fail "baseline: rows of HEAD removed or changed: $($lost -join '; ')" }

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

function Test-Scope([string[]] $required, [string[]] $optional) {
    $prefix = (Invoke-Git @('rev-parse', '--show-prefix'))[0].Trim()
    if ($prefix -ne 'plugins/concurrency-hunter/') { Fail "scope: run from the plugin directory (git prefix '$prefix')" }

    $lines = Invoke-Git @('status', '--porcelain=v1', '--untracked-files=all')
    $requiredLines = @($required | ForEach-Object { $_.Replace('<prefix>', $prefix) })
    $optionalLines = @($optional | ForEach-Object { $_.Replace('<prefix>', $prefix) })

    foreach ($line in $requiredLines) {
        if ($lines -cnotcontains $line) { Fail "scope: missing '$line'" }
    }
    $other = @($lines | Where-Object { $requiredLines -cnotcontains $_ -and $optionalLines -cnotcontains $_ })
    if ($other.Count -ne 0) { Fail "scope: changes outside the allowed set: $($other -join '; ')" }
}

$BASE_RECORD = 'src/ConcurrencyHunter.Core.Tests/Engine/IterationShortcutMatrixBase.json'
$BASE_RECORD_SHA256 = 'D74C371E6F9F29D10AB8ECD1DD5589AF20C0FD2B87DBABA6A2AFDBA3E3B0A80C'
$MATRIX_SOURCE = 'src/ConcurrencyHunter.Core.Tests/Engine/IterationShortcutMatrixTests.cs'
$RECORD = 'docs/runs/5g-E1.md'
$COMMIT_DRAFT = 'scratch/e1/commit-message-slice1.txt'

function Test-BaseRecord {
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $BASE_RECORD).Hash
    if ($hash -ne $BASE_RECORD_SHA256) { Fail "base: $BASE_RECORD changed since task 2 (SHA-256 $hash)" }
}

function Test-Docs {
    & pwsh -NoProfile -File build/check-docs.ps1 *> $null
    if ($LASTEXITCODE -ne 0) { Fail "docs: build/check-docs.ps1 exited $LASTEXITCODE" }
}

# The text of a C# string expression made of literals and constants joined by +, with the class's constants resolved.
function Resolve-Reason([string] $expression, [hashtable] $constants, [int] $depth = 0) {
    if ($depth -gt 8) { Fail "record: the reason '$expression' nests too deep to resolve" }
    $parts = [regex]::Matches($expression, '"((?:[^"\\]|\\.)*)"|([A-Z][A-Z0-9_]*)')
    return (@($parts | ForEach-Object {
        if ($_.Groups[1].Success) { $_.Groups[1].Value }
        elseif ($constants.ContainsKey($_.Groups[2].Value)) { Resolve-Reason $constants[$_.Groups[2].Value] $constants ($depth + 1) }
        else { Fail "record: the reason names an unknown constant '$($_.Groups[2].Value)'" }
    }) -join '')
}

# The entries of one list of the matrix class: cell, pair or marker, and the resolved reason.
function Get-ListEntries([string] $source, [string] $list, [hashtable] $constants) {
    $match = [regex]::Match($source, "\[\]\s+$list\s*=\s*\[(?<body>.*?)\n\s*\];", 'Singleline')
    if (-not $match.Success) { Fail "record: the list $list is not found in $MATRIX_SOURCE" }
    $body = $match.Groups['body'].Value
    $entries = @([regex]::Matches($body, 'new\("(?<cell>[^"]+)",\s*"(?<what>[^"]+)",\s*(?<reason>[^\r\n]*?)(?:,\s*"(?<visits>[^"]*)")?\),?\s*$', 'Multiline') |
        ForEach-Object { [pscustomobject]@{ List = $list; Cell = $_.Groups['cell'].Value; What = $_.Groups['what'].Value
                                            Visits = if ($_.Groups['visits'].Success) { $_.Groups['visits'].Value } else { $null }
                                            Reason = Resolve-Reason $_.Groups['reason'].Value $constants } })
    $written = [regex]::Matches($body, 'new\(').Count
    if ($entries.Count -ne $written) { Fail "record: the list $list holds $written entries, of which $($entries.Count) could be read" }
    return $entries
}

# The cells of a markdown table row, split on the bars that are not escaped.
function Get-RowCells([string] $line) {
    $cells = @([regex]::Split($line.Trim(), '(?<!\\)\|') | ForEach-Object { $_.Trim() })
    return , @($cells[1..($cells.Count - 2)])
}

# The texts a markdown cell holds in backticks, with escaped bars unescaped.
function Get-CodeSpans([string] $cell) {
    return @([regex]::Matches($cell, '`([^`]+)`') | ForEach-Object { $_.Groups[1].Value.Replace('\|', '|') })
}

# The rows of the tables among the lines, header and separator rows left out.
function Get-TableRows([string[]] $lines) {
    return @($lines | Where-Object { $_.TrimStart().StartsWith('|') -and $_ -notmatch '^\s*\|[\s:|-]+\|\s*$' } | ForEach-Object { , (Get-RowCells $_) })
}

# The issues the slice filed, with the cells each owns and the list each cell stands on.
$SETTLED = @(
    @{ Cell = 'local-finally-direct'; List = 'Missed'; Issue = '574' }, @{ Cell = 'foreach-local-direct'; List = 'Missed'; Issue = '574' },
    @{ Cell = 'body-recursing-into-itself'; List = 'Missed'; Issue = '574' }, @{ Cell = 'nested-loops-direct'; List = 'Missed'; Issue = '574' },
    @{ Cell = 'recursive-loop-direct'; List = 'Missed'; Issue = '574' }, @{ Cell = 'extension-group-for'; List = 'NotCollected'; Issue = '575' },
    @{ Cell = 'extension-group-foreach'; List = 'NotCollected'; Issue = '575' }, @{ Cell = 'body-of-two-targets'; List = 'Wider'; Issue = '576' }
)

# The subsections of the record's slice-1 section, by heading.
function Get-Subsections {
    $lines = @(Get-Content -LiteralPath $RECORD)
    $start = [Array]::FindIndex($lines, [Predicate[string]] { param($line) $line.StartsWith('## #554, #563') })
    if ($start -lt 0) { Fail "record: no section heading starting '## #554, #563' in $RECORD" }
    $end = $lines.Count
    for ($i = $start + 1; $i -lt $lines.Count; $i++) { if ($lines[$i].StartsWith('## ')) { $end = $i; break } }
    $sections = @{}
    $current = $null
    for ($i = $start + 1; $i -lt $end; $i++) {
        if ($lines[$i].StartsWith('### ')) { $current = $lines[$i].Substring(4).Trim(); $sections[$current] = [System.Collections.Generic.List[string]]::new(); continue }
        if ($current) { $sections[$current].Add($lines[$i]) }
    }
    return $sections
}

function Test-Record {
    $source = Get-Content -LiteralPath $MATRIX_SOURCE -Raw
    if ($source -match 'issue to be filed') { Fail "record: a reason in $MATRIX_SOURCE still reads 'issue to be filed'" }
    $constants = @{}
    foreach ($constant in [regex]::Matches($source, 'private const string (?<name>[A-Z][A-Z0-9_]*)\s*=\s*(?<value>(?:"(?:[^"\\]|\\.)*"|[^;"])*);')) {
        $constants[$constant.Groups['name'].Value] = $constant.Groups['value'].Value
    }
    $listed = @(Get-ListEntries $source 'Wider' $constants) + @(Get-ListEntries $source 'Missed' $constants) +
              @(Get-ListEntries $source 'NotCollected' $constants)

    $sections = Get-Subsections
    $names = @('Причина', 'Почему без правки движка', 'Сетка форм', 'Пропуски и issue', 'Прогоны')
    foreach ($name in $names) {
        if (-not $sections.ContainsKey($name)) { Fail "record: subsection '### $name' is missing" }
        if (-not (($sections[$name] -join "`n").Trim())) { Fail "record: subsection '### $name' is empty" }
    }
    $cause = $sections['Причина'] -join "`n"
    foreach ($word in 'IterationIndexBindingTests', 'Callee_write_binds_the_iteration_value', 'Write_after_the_callees_await_stands_in_its_tail') {
        if (-not $cause.Contains($word)) { Fail "record: the cause subsection does not name $word" }
    }
    if (-not ($sections['Почему без правки движка'] -join "`n").Contains('D-0018')) { Fail 'record: the deferral subsection does not cite D-0018' }

    # The group table: every group with its counts, summing to 127 cells and the agreeing ones.
    $rows = @(Get-TableRows @($sections['Сетка форм']))
    $header = [Array]::FindIndex($rows, [Predicate[object]] { param($row) $row[0] -eq 'Группа' })
    if ($header -lt 0) { Fail "record: the grid subsection has no table with the header 'Группа'" }
    $total = [Array]::FindIndex($rows, [Predicate[object]] { param($row) $row[0] -eq '**Всего**' })
    if ($total -le $header + 1) { Fail "record: the group table has no group rows before its '**Всего**' row" }
    $agreeing = 127 - @($listed | ForEach-Object Cell | Sort-Object -Unique).Count
    $cellSum = 0
    $agreeingSum = 0
    for ($i = $header + 1; $i -lt $total; $i++) {
        $row = $rows[$i]
        if ($row.Count -lt 3 -or -not $row[0] -or $row[1] -notmatch '^[0-9]+$' -or $row[2] -notmatch '^[0-9]+$') { Fail "record: the group row '$($row -join ' | ')' lacks a group, a cell count or an agreeing count" }
        $cellSum += [int] $row[1]
        $agreeingSum += [int] $row[2]
    }
    if ($cellSum -ne 127) { Fail "record: the group rows count $cellSum cells, not 127" }
    if ($agreeingSum -ne $agreeing) { Fail "record: the group rows count $agreeingSum agreeing cells, not the $agreeing the class's lists leave" }
    if ($rows[$total][1] -ne '**127**' -or $rows[$total][2] -ne "**$agreeing**") { Fail "record: the '**Всего**' row does not state **127** and **$agreeing**" }

    # Every discrepancy of the class in the table of its own list, and that table holding nothing else: the exact cell, the
    # pair or marker together with its visits, a reason, the issues the class's reason cites.
    $gridLines = @($sections['Сетка форм'])
    $headers = @{ Wider = 'Лишняя пара'; Missed = 'Пропущенная пара'; NotCollected = 'Маркер' }
    $labels = @('aa', 'ab', 'bb', 'a', 'b')
    foreach ($list in 'Wider', 'Missed', 'NotCollected') {
        $tableRows = @(Get-TableUnder $gridLines $headers[$list])
        if ($tableRows.Count -eq 0) { Fail "record: the grid subsection has no $list table (header column '$($headers[$list])')" }
        $entries = @($listed | Where-Object { $_.List -eq $list })
        foreach ($entry in $entries) {
            $match = @($tableRows | Where-Object {
                $spans = Get-CodeSpans $_[1]
                $_.Count -ge 3 -and (Get-CodeSpans $_[0]) -ccontains $entry.Cell -and $_[2] -and $spans -ccontains $entry.What -and
                ((-not $entry.Visits -and -not ($spans | Where-Object { $labels -cnotcontains $_ })) -or ($entry.Visits -and $spans -ccontains $entry.Visits))
            })
            if ($match.Count -eq 0) { Fail "record: the $list table has no row with ``$($entry.Cell)`` and ``$($entry.What)``$(if ($entry.Visits) { " (``$($entry.Visits)``)" }) and a reason" }
            foreach ($cited in [regex]::Matches($entry.Reason, 'issue (?<number>[0-9]+)')) {
                $number = $cited.Groups['number'].Value
                if (-not ($match | Where-Object { $_[2] -match "#$number(?![0-9])" })) { Fail "record: the $list row of ``$($entry.Cell)`` ``$($entry.What)`` does not cite #$number, which its reason cites" }
            }
        }
        foreach ($row in $tableRows) {
            $spans = Get-CodeSpans $row[1]
            $whats = @($spans | Where-Object { $labels -ccontains $_ })
            $visits = @($spans | Where-Object { $labels -cnotcontains $_ })
            foreach ($cell in Get-CodeSpans $row[0]) {
                foreach ($what in $whats) {
                    $known = $entries | Where-Object { $_.Cell -ceq $cell -and $_.What -ceq $what -and
                        (($visits.Count -eq 0 -and -not $_.Visits) -or ($_.Visits -and $visits -ccontains $_.Visits)) }
                    if (-not $known) { Fail "record: the $list table names ``$cell`` ``$what``$(if ($visits.Count) { " ($($visits -join ', '))" }), which the class's $list list does not hold" }
                }
            }
        }
    }

    # The settled issues: in the class, on the right list with the right number; in the issues subsection, by exact cell.
    $issueLines = @($sections['Пропуски и issue'])
    foreach ($settled in $SETTLED) {
        $entry = @($listed | Where-Object { $_.Cell -ceq $settled.Cell -and $_.List -eq $settled.List })
        if ($entry.Count -eq 0) { Fail "record: $($settled.Cell) is not on the class's $($settled.List) list" }
        if (-not ($entry | Where-Object { $_.Reason -match "issue $($settled.Issue)(?![0-9])" })) { Fail "record: the reason of $($settled.Cell) does not cite issue $($settled.Issue)" }
        if (-not ($issueLines | Where-Object { (Get-CodeSpans $_) -ccontains $settled.Cell -and $_ -match "#$($settled.Issue)(?![0-9])" })) {
            Fail "record: the issues subsection has no line naming ``$($settled.Cell)`` with #$($settled.Issue)"
        }
    }
    if (-not ($issueLines -join "`n").Contains('#577')) { Fail 'record: the issues subsection does not name #577' }
    foreach ($entry in $listed) {
        foreach ($cited in [regex]::Matches($entry.Reason, 'issue (?<number>554|563)(?![0-9])')) {
            $number = $cited.Groups['number'].Value
            if (-not ($issueLines | Where-Object { (Get-CodeSpans $_) -ccontains $entry.Cell -and $_ -match "#$number(?![0-9])" })) {
                Fail "record: the issues subsection has no line naming ``$($entry.Cell)`` with #$number"
            }
        }
    }

    # The runs: the row of the run this step checks (the trx it was given), with each class's count and its three files.
    $runDirectory = [IO.Path]::GetRelativePath((Get-Location).Path, (Split-Path -Parent $trxPath)).Replace('\', '/')
    $runFiles = @("$runDirectory/build.log", "$runDirectory/test.log", "$runDirectory/$(Split-Path -Leaf $trxPath)")
    $runRows = @(Get-TableRows @($sections['Прогоны']) | Where-Object { ($_ -join ' ').Contains("$runDirectory/") })
    if ($runRows.Count -eq 0) { Fail "record: the runs subsection has no row for the run under $runDirectory/" }
    $runText = @($runRows | ForEach-Object { $_ -join ' ' }) -join ' '
    foreach ($pattern in '(?<![0-9])266(?![0-9])', '(?<![0-9])8\s+`IterationIndexBindingTests`', '(?<![0-9])258\s+`IterationShortcutMatrixTests`') {
        if ($runText -notmatch $pattern) { Fail "record: the row of $runDirectory does not state '$pattern'" }
    }
    foreach ($file in $runFiles) {
        if (-not $runText.Contains($file)) { Fail "record: the row of $runDirectory does not name $file" }
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { Fail "record: $file does not exist" }
    }
}

# The rows of the table among the lines whose header's second cell is the given text.
function Get-TableUnder([string[]] $lines, [string] $header) {
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if (-not $lines[$i].TrimStart().StartsWith('|')) { continue }
        $cells = Get-RowCells $lines[$i]
        if ($cells.Count -lt 2 -or $cells[1] -ne $header) { continue }
        for ($j = $i + 1; $j -lt $lines.Count -and $lines[$j].TrimStart().StartsWith('|'); $j++) {
            if ($lines[$j] -notmatch '^\s*\|[\s:|-]+\|\s*$') { , (Get-RowCells $lines[$j]) }
        }
        return
    }
}

function Test-CommitDraft {
    if (-not (Test-Path -LiteralPath $COMMIT_DRAFT)) { Fail "commit: $COMMIT_DRAFT does not exist" }
    $raw = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $COMMIT_DRAFT))
    $line = if ($raw.EndsWith("`r`n")) { $raw.Substring(0, $raw.Length - 2) } elseif ($raw.EndsWith("`n")) { $raw.Substring(0, $raw.Length - 1) } else { $raw }
    if (-not $line -or $line.Contains("`n") -or $line.Contains("`r")) { Fail "commit: $COMMIT_DRAFT is not exactly one non-empty line" }
    if (-not $line.EndsWith('(#554, #563, run 5g E1)')) { Fail 'commit: the line does not end exactly with (#554, #563, run 5g E1)' }
    foreach ($word in 'Co-Authored-By', 'gate', 'suite', 'гейт', 'сюит') {
        if ($line.IndexOf($word, [StringComparison]::OrdinalIgnoreCase) -ge 0) { Fail "commit: the draft contains '$word'" }
    }
}

$PROBE_SCOPE = @('?? <prefix>src/ConcurrencyHunter.Core.Tests/Engine/IterationIndexBindingTests.cs',
                 '?? <prefix>build/check-phase5g-runE1-windows.ps1')
$BASELINE_LINE = ' M <prefix>build/test-baseline.txt'
$GRID_SCOPE = $PROBE_SCOPE + @($BASELINE_LINE,
                               '?? <prefix>src/ConcurrencyHunter.Core.Tests/Engine/IterationShortcutMatrixTests.cs',
                               '?? <prefix>src/ConcurrencyHunter.Core.Tests/Engine/IterationShortcutMatrixBase.json')

$trxPath = if ($Trx) { [IO.Path]::GetFullPath($Trx, (Get-Location).Path) } else { $null }
Set-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)

switch ($Step) {
    'probe' {
        Test-Run $trxPath $PROBE_NAMES
        Test-Baseline $PROBE_NAMES
        Test-Scope ($PROBE_SCOPE + $BASELINE_LINE) @()
    }
    'scope' {
        Test-Scope $PROBE_SCOPE @($BASELINE_LINE)
    }
    'grid' {
        if ($CELLS.Count -ne 127 -or $MATRIX_NAMES.Count -ne 258) { Fail "grid: the script's inventory holds $($CELLS.Count) cells and $($MATRIX_NAMES.Count) names" }
        Test-Run $trxPath $MATRIX_NAMES
        Test-Baseline ($PROBE_NAMES + $MATRIX_NAMES)
        Test-Scope $GRID_SCOPE @()
    }
    'final' {
        if ($CELLS.Count -ne 127 -or $MATRIX_NAMES.Count -ne 258) { Fail "final: the script's inventory holds $($CELLS.Count) cells and $($MATRIX_NAMES.Count) names" }
        Test-Run $trxPath ($PROBE_NAMES + $MATRIX_NAMES)
        Test-Baseline ($PROBE_NAMES + $MATRIX_NAMES)
        Test-Scope ($GRID_SCOPE + ' M <prefix>docs/runs/5g-E1.md') @()
        Test-BaseRecord
        Test-Docs
        Test-Record
        Test-CommitDraft
    }
}

Write-Host "PASS: -Step $Step"
exit 0
