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
The trx of the step's test run; required for the steps of slice 1 but scope.

.PARAMETER TrxDirectory
The directory of the step's test run, one trx per test project; required for the steps of slice 2 but heap-truth, which
runs no test (heap-truth: task 4, the fixtures and truths; heap-grid: task 5, the base record).
#>
param(
    [Parameter(Mandatory)][ValidateSet('probe', 'scope', 'grid', 'final', 'heap-truth', 'heap-grid', 'heap-engine', 'heap-docs', 'heap-final')][string] $Step,
    [string] $Trx,
    [string] $TrxDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# git's output is UTF-8 and the record is Russian; a host without a console may refuse the setting, and then keeps its own.
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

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
            foreach ($cited in [regex]::Matches($entry.Reason, 'TD-[0-9]+[a-z]?')) {
                if (-not ($match | Where-Object { $_[2] -match "$($cited.Value)(?![0-9a-z])" })) { Fail "record: the $list row of ``$($entry.Cell)`` ``$($entry.What)`` does not cite $($cited.Value), which its reason cites" }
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
    # D-0026: every reason cites an issue or a TD, and the issues subsection names each cell with each.
    foreach ($entry in $listed) {
        $issues = @([regex]::Matches($entry.Reason, 'issue (?<number>[0-9]+)(?![0-9])') | ForEach-Object { "#$($_.Groups['number'].Value)" })
        $limits = @([regex]::Matches($entry.Reason, 'TD-[0-9]+[a-z]?(?![0-9a-z])') | ForEach-Object { $_.Value })
        if ($issues.Count + $limits.Count -eq 0) { Fail "record: the reason of the $($entry.List) entry ``$($entry.Cell)`` ``$($entry.What)`` cites neither an issue nor a TD" }
        foreach ($citation in @($issues + $limits)) {
            if (-not ($issueLines | Where-Object { (Get-CodeSpans $_) -ccontains $entry.Cell -and $_ -match "$([regex]::Escape($citation))(?![0-9a-z])" })) {
                Fail "record: the issues subsection has no line naming ``$($entry.Cell)`` with $citation"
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

# ---- Slice 2 (#552): windows in the heap ----

# Slice 1 as the coordinator took it into this worktree's index.
$SLICE1_TREE = '53cd2008f0729063739e0495fdb127dceb29c1c3'
$SLICE1_FROZEN = @('src/ConcurrencyHunter.Core.Tests/Engine/IterationIndexBindingTests.cs',
                   'src/ConcurrencyHunter.Core.Tests/Engine/IterationShortcutMatrixTests.cs',
                   'src/ConcurrencyHunter.Core.Tests/Engine/IterationShortcutMatrixBase.json')
$SLICE1_SHARED = @('build/test-baseline.txt', 'docs/runs/5g-E1.md', 'build/check-phase5g-runE1-windows.ps1')

$HEAP_FIXTURES = 'src/ConcurrencyHunter.Core.Tests/Engine/WindowHeapProbeFixtures.cs'
$HEAP_TESTS = 'src/ConcurrencyHunter.Core.Tests/Engine/WindowHeapProbeTests.cs'
$HEAP_BASE = 'src/ConcurrencyHunter.Core.Tests/Engine/WindowHeapProbeBase.json'
$MEMORY_TESTS = 'src/ConcurrencyHunter.Core.Tests/Engine/MemoryWindowProbeTests.cs'
$ENGINE_FILES = @('src/ConcurrencyHunter.Analysis/Heap/MethodSummaryBuilder.cs', 'src/ConcurrencyHunter.Core/Frontend/IrLowering.cs',
                  'src/ConcurrencyHunter.Analysis/Heap/TypeSafety.cs')
$COST_PROBE = 'scratch/e1/cost/CostProbe.cs.txt'
$COST_BASE = 'scratch/e1/cost/base.tsv'

# Written by the orchestrator after a task's gate: task 4's fixtures file; task 5's base record, base costs and harness.
$HEAP_FIXTURES_SHA256 = '004BD37832D6ECEB496D9DADC5B344EFB92BA7350FC49346E27BBB3E33DEBA56'
$HEAP_BASE_SHA256 = 'D45EE4876ED9CFFE4F4AE62EADDC25AC268091587E699D20E36A5B4D5A3720E7'
$COST_BASE_SHA256 = '7BE6CE5FDCC8E48D59891B6740AC2B5524D1E287CA0C9406032B8A92E899B29B'
$COST_PROBE_SHA256 = '6DBD3DD9068C5E22D9DDF15DF119B0D4DAAB95F5110682E0BC5F2CF3E01917A1'

# The grid of task 4: 94 probes, 28 of them with a marked site; and task 6's 34 points forms.
$PRODUCERS = @('span', 'span-at-1', 'memory', 'memory-at-1', 'span-ctor', 'memory-ctor', 'memory-ctor-at-1', 'slice-at-1')
$HEAP_PROBES = @(@($PRODUCERS | ForEach-Object { $p = $_; 'cell', 'other', 'outside' | ForEach-Object { "merged-$p-$_" } }) +
                 @('merged-shifts-cell', 'merged-shifts-other', 'merged-shifts-outside', 'merged-conversion-cell') +
                 @($PRODUCERS | ForEach-Object { "returned-$_-cell" }) +
                 @('returned-span-outside', 'returned-memory-ctor-at-1-outside', 'returned-span-at-1-before', 'returned-memory-ctor-at-1-before') +
                 @('span', 'memory', 'memory-ctor' | ForEach-Object { $p = $_; 'cell', 'other' | ForEach-Object { "returned-merged-$p-$_" } }) +
                 @('span', 'memory', 'memory-ctor' | ForEach-Object { $p = $_; 'cell', 'other' | ForEach-Object { "callee-merged-$p-$_" } }) +
                 @($PRODUCERS | ForEach-Object { "fill-$_-cell" }) + @('fill-span-outside', 'fill-span-at-1-outside') +
                 @('span', 'span-at-1', 'memory-ctor', 'memory-ctor-at-1' | ForEach-Object { "copy-into-$_-cell" }) +
                 @('span', 'span-at-1', 'memory', 'memory-at-1', 'memory-ctor', 'memory-ctor-at-1' | ForEach-Object { "copy-from-$_-cell" }) +
                 @('copy-from-span-read', 'copy-from-memory-read') +
                 @('memory', 'memory-at-1', 'memory-ctor', 'memory-ctor-at-1' | ForEach-Object { "task-run-$_-cell" }) +
                 @('task-run-memory-at-1-before', 'task-run-memory-ctor-at-1-before') +
                 @('memory', 'memory-ctor', 'memory-ctor-at-1' | ForEach-Object { "stored-$_-cell" }) +
                 @('span', 'memory' | ForEach-Object { $p = $_; 'cell', 'read' | ForEach-Object { "opaque-read-$p-$_" } }) +
                 @('returned-read-only-span-cell', 'task-run-read-only-memory-cell', 'ref-span-cell', 'ref-slot-cell', 'cast-as-span-cell',
                   'cast-memory-ctor-cell', 'string-window-read'))
$HEAP_SITES = @(@($PRODUCERS | ForEach-Object { "merged-$_-cell" }) + @('merged-shifts-cell', 'merged-conversion-cell') +
                @('span', 'memory', 'memory-ctor' | ForEach-Object { "returned-merged-$_-cell" }) +
                @('span', 'memory', 'memory-ctor' | ForEach-Object { "callee-merged-$_-cell" }) +
                @('memory', 'memory-at-1', 'memory-ctor', 'memory-ctor-at-1' | ForEach-Object { "task-run-$_-cell" }) +
                @('memory', 'memory-ctor', 'memory-ctor-at-1' | ForEach-Object { "stored-$_-cell" }) +
                @('ref-slot-cell', 'cast-as-span-cell', 'cast-memory-ctor-cell', 'opaque-read-span-cell', 'opaque-read-memory-cell'))
$POINTS_FORMS = @('as-span', 'as-memory', 'memory-span', 'read-only-memory-span',
                  'span-ctor', 'read-only-span-ctor', 'memory-ctor', 'read-only-memory-ctor',
                  'as-span-at-1', 'as-span-start-param', 'span-slice-0', 'span-slice-1', 'memory-slice-0', 'read-only-span-slice-0',
                  'read-only-memory-slice-0', 'string-as-span', 'string-as-memory', 'segment-as-span', 'segment-as-memory', 'marshal-as-span',
                  'ref-span-slice', 'foreign-as-span', 'source-memory-extensions',
                  'memory-ctor-at-1-span', 'read-only-memory-ctor-at-1-span', 'as-memory-at-1-span',
                  'memory-ctor-at-1', 'span-ctor-at-1', 'memory-ctor-zero-start', 'memory-ctor-named', 'memory-ctor-start-param', 'span-ctor-ref',
                  'read-only-span-ctor-in', 'span-ctor-ref-array-slot', 'foreign-ctor')

$HEAP_CLASS = 'ConcurrencyHunter.Core.Tests.Engine.WindowHeapProbeTests.'
$MEMORY_CLASS = 'ConcurrencyHunter.Core.Tests.Engine.MemoryWindowProbeTests.'
$HEAP_GRID_NAMES = @($HEAP_PROBES | ForEach-Object { "${HEAP_CLASS}Probe_answers_as_run_time_calls_for_or_as_its_named_difference(name: `"$_`")" }) +
                   @($HEAP_PROBES | ForEach-Object { "${HEAP_CLASS}Probe_differs_from_its_base_only_as_named(name: `"$_`")" }) +
                   @($HEAP_SITES | ForEach-Object { "${HEAP_CLASS}Marked_site_collected_what_the_record_names(name: `"$_`")" }) +
                   @('Every_difference_names_a_probe_and_differs_from_its_truth', 'Every_axis_value_occurs' | ForEach-Object { "${HEAP_CLASS}$_" })
$HEAP_ENGINE_NAMES = $HEAP_GRID_NAMES +
                     @('Memory_constructors_leave_no_gap', 'Issue_552_forms_answer_their_truth', 'Window_without_its_method_id_points_as_today',
                       'Source_windows_in_a_framework_named_assembly_point_as_today' |
                       ForEach-Object { "${HEAP_CLASS}$_" }) +
                     @($POINTS_FORMS | ForEach-Object { "${HEAP_CLASS}Window_value_points_as_its_form_calls_for(form: `"$_`")" })
$TYPE_SAFETY_FACT = 'ConcurrencyHunter.Core.Tests.Engine.TypeSafetyTests.A_member_of_a_memory_keeps_an_array_the_memory_is_made_from'

# Where slice 2's files may show, with the statuses each may show.
$SLICE2_FILES = @{
    $HEAP_FIXTURES = @('??'); $HEAP_TESTS = @('??'); $HEAP_BASE = @('??'); $MEMORY_TESTS = @(' M')
    'src/ConcurrencyHunter.Core.Tests/Engine/TypeSafetyTests.cs' = @(' M')
    'src/ConcurrencyHunter.Analysis/Heap/MethodSummaryBuilder.cs' = @(' M'); 'src/ConcurrencyHunter.Core/Frontend/IrLowering.cs' = @(' M')
    'src/ConcurrencyHunter.Analysis/Heap/TypeSafety.cs' = @(' M'); 'docs/SPEC.md' = @(' M'); 'CONTEXT.md' = @(' M')
    'src/ConcurrencyHunter.Cli.Tests/Snapshots/demo.json' = @(' M')
}

# The block of a C# dictionary initializer `<declaration> = new(...) { ... };` at four spaces of indentation, by a pattern on its
# declaration.
function Get-DictionaryBlock([string] $source, [string] $declaration, [string] $what) {
    $match = [regex]::Match($source.Replace("`r`n", "`n"), "$declaration\s*=\s*new\([^)]*\)\s*\{(?<body>.*?)\n    \};", 'Singleline')
    if (-not $match.Success) { Fail "heap: $what has no dictionary the script can read" }
    return $match.Groups['body'].Value
}

# The probe names of HEAD's MemoryWindowProbeTests.Probes.
function Get-HeadMemoryProbes {
    $source = (Invoke-Git @('show', "HEAD:./$MEMORY_TESTS")) -join "`n"
    $body = Get-DictionaryBlock $source 'Dictionary<string, \(HostedServiceProbe Probe, string\[\] Truth\)> Probes' "HEAD's $MEMORY_TESTS"
    $names = @([regex]::Matches($body, '(?m)^\s*\["(?<name>[a-z0-9-]+)"\]\s*=') | ForEach-Object { $_.Groups['name'].Value })
    if ($names.Count -ne 55) { Fail "heap: HEAD's MemoryWindowProbeTests.Probes holds $($names.Count) names, not 55" }
    return , $names
}

function Get-MemoryNames {
    $probes = Get-HeadMemoryProbes
    return , @($probes | ForEach-Object { "${MEMORY_CLASS}Probe_differs_from_its_base_only_as_named(name: `"$_`")" })
}

# Every test name slice 2 may add to the baseline.
function Get-Slice2Names { return , @($HEAP_ENGINE_NAMES + (Get-MemoryNames) + $TYPE_SAFETY_FACT) }

# The baseline against HEAD: no row removed or changed; the added rows hold every required name and only optional ones beside them,
# each as `<name>` TAB `Passed`; the file in the recorder's order.
function Test-AddedRows([string[]] $required, [string[]] $optional) {
    $head = Invoke-Git @('show', 'HEAD:./build/test-baseline.txt')
    $work = @(Get-Content -LiteralPath 'build/test-baseline.txt')
    $headRows = [System.Collections.Generic.HashSet[string]]::new([string[]] $head, [StringComparer]::Ordinal)
    $workRows = [System.Collections.Generic.HashSet[string]]::new([string[]] $work, [StringComparer]::Ordinal)
    if ($workRows.Count -ne $work.Count) { Fail 'baseline: the working file repeats a row' }
    $lost = @($head | Where-Object { -not $workRows.Contains($_) })
    if ($lost.Count -ne 0) { Fail "baseline: rows of HEAD removed or changed: $(($lost | Select-Object -First 10) -join '; ')" }
    $added = [System.Collections.Generic.HashSet[string]]::new([string[]] @($work | Where-Object { -not $headRows.Contains($_) }), [StringComparer]::Ordinal)
    foreach ($name in $required) {
        if (-not $added.Remove("$name`tPassed")) { Fail "baseline: no added row '$name' TAB Passed" }
    }
    $allowed = [System.Collections.Generic.HashSet[string]]::new([string[]] @($optional | ForEach-Object { "$_`tPassed" }), [StringComparer]::Ordinal)
    $other = @($added | Where-Object { -not $allowed.Contains($_) })
    if ($other.Count -ne 0) { Fail "baseline: added rows outside the expected ones: $(($other | Select-Object -First 10) -join '; ')" }
    $rowNames = @($work | ForEach-Object { ($_ -split "`t", 2)[0] })
    $sorted = @($rowNames | Sort-Object -CaseSensitive)
    for ($i = 0; $i -lt $rowNames.Count; $i++) {
        if ($rowNames[$i] -cne $sorted[$i]) { Fail "baseline: row $($i + 1) '$($rowNames[$i])' is out of the recorder's order (expected '$($sorted[$i])')" }
    }
}

# The index blob of a file of slice 1 is the one the coordinator's snapshot holds.
function Test-SnapshotBlob([string] $path) {
    $index = (Invoke-Git @('rev-parse', ":./$path"))[0].Trim()
    $tree = (Invoke-Git @('rev-parse', "${SLICE1_TREE}:plugins/concurrency-hunter/$path"))[0].Trim()
    if ($index -ne $tree) { Fail "scope: the index holds $path other than the coordinator's snapshot $SLICE1_TREE" }
}

# D-0026: the matrix class's working text differs from its index blob only in the reasons of the cited constants and of the three
# supplied-delegates entries, and in the indentation of the Mark record.
$CITED_CONSTANTS = @('NARROWED', 'SYMBOLIC_OFFSET', 'ASYNC_TAIL', 'TWICE_INDEX', 'SCALED_INDEX', 'THROUGH_CALL', 'SUMS_INSIDE_DEPTH', 'SUMS_OUTSIDE_DEPTH')
function Test-MatrixCitations {
    $blob = Invoke-Git @('show', ":./$MATRIX_SOURCE")
    $index = @(foreach ($line in $blob) { $line.TrimEnd("`r") })
    $work = @(Get-Content -LiteralPath $MATRIX_SOURCE)
    if ($index.Count -ne $work.Count) { Fail "scope: $MATRIX_SOURCE has $($work.Count) lines against its index blob's $($index.Count)" }
    $constant = "^\s*private const string (?<name>$($CITED_CONSTANTS -join '|')) = `""
    for ($i = 0; $i -lt $index.Count; $i++) {
        if ($index[$i] -ceq $work[$i]) { continue }
        $old = [regex]::Match($index[$i], $constant); $new = [regex]::Match($work[$i], $constant)
        if ($old.Success -and $new.Success -and $old.Groups['name'].Value -ceq $new.Groups['name'].Value) { continue }
        $old = [regex]::Match($index[$i], '^\s*new\("supplied-delegates", "(?<pair>aa|ab|bb)", "'); $new = [regex]::Match($work[$i], '^\s*new\("supplied-delegates", "(?<pair>aa|ab|bb)", "')
        if ($old.Success -and $new.Success -and $old.Groups['pair'].Value -ceq $new.Groups['pair'].Value) { continue }
        if ($index[$i].Contains('private sealed record Mark(') -and $index[$i].Trim() -ceq $work[$i].Trim()) { continue }
        Fail "scope: line $($i + 1) of $MATRIX_SOURCE differs from its index blob outside the lines D-0026 allows"
    }
}

# The worktree's status, by path: slice 1's frozen files untracked or staged as the snapshot holds them with no worktree change, its
# shared files staged as the snapshot holds them with any worktree change, slice 2's files as `$allowed` says, the `$required` ones
# present, and nothing else.
function Test-SnapshotScope([hashtable] $allowed, [string[]] $required) {
    $prefix = (Invoke-Git @('rev-parse', '--show-prefix'))[0].Trim()
    if ($prefix -ne 'plugins/concurrency-hunter/') { Fail "scope: run from the plugin directory (git prefix '$prefix')" }
    $lines = Invoke-Git @('status', '--porcelain=v1', '--untracked-files=all')
    $entries = @(foreach ($line in $lines) {
        $path = $line.Substring(3)
        if (-not $path.StartsWith($prefix, [StringComparison]::Ordinal)) { Fail "scope: a change outside the plugin: $line" }
        [pscustomobject]@{ Status = $line.Substring(0, 2); Path = $path.Substring($prefix.Length); Line = $line }
    })
    foreach ($entry in $entries) {
        if ($SLICE1_FROZEN -ccontains $entry.Path) {
            if ($entry.Status -ceq '??') { continue }
            if ($entry.Path -ceq $MATRIX_SOURCE -and $entry.Status -ceq 'AM') { Test-SnapshotBlob $entry.Path; Test-MatrixCitations; continue }
            if ($entry.Status -cne 'A ') { Fail "scope: slice 1's $($entry.Path) shows '$($entry.Status)', not staged and unchanged ('A ')" }
            Test-SnapshotBlob $entry.Path
            continue
        }
        if ($SLICE1_SHARED -ccontains $entry.Path) {
            if ($entry.Status -ceq '??' -or $entry.Status -ceq ' M') { continue }
            if (@('A ', 'AM', 'M ', 'MM') -cnotcontains $entry.Status) { Fail "scope: shared $($entry.Path) shows '$($entry.Status)'" }
            Test-SnapshotBlob $entry.Path
            continue
        }
        if ($allowed.ContainsKey($entry.Path)) {
            if ($allowed[$entry.Path] -cnotcontains $entry.Status) { Fail "scope: $($entry.Path) shows '$($entry.Status)', not $($allowed[$entry.Path] -join ' or ')" }
            continue
        }
        Fail "scope: a change outside the allowed set: $($entry.Line)"
    }
    foreach ($path in @($SLICE1_FROZEN) + @($required)) {
        if (-not ($entries | Where-Object { $_.Path -ceq $path })) { Fail "scope: $path does not show" }
    }
}

# Every trx of a run's directory, one per test project: Completed with no failure; every required name exactly once, Passed; for
# every class named, every row of HEAD's baseline for it that is Passed there passed here, and at least one case of it ran; every
# single test named passed.
function Test-RunDirectory([string] $directory, [string[]] $required, [string[]] $classes, [string[]] $singles, [int] $projects) {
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
    $head = Invoke-Git @('show', 'HEAD:./build/test-baseline.txt')
    foreach ($class in $classes) {
        if (-not ($outcomes.Keys | Where-Object { $_.Contains(".$class.") })) { Fail "run: no case of $class ran" }
        foreach ($row in @($head | Where-Object { $_.EndsWith("`tPassed") -and $_.Contains(".$class.") })) {
            $name = ($row -split "`t", 2)[0]
            if (-not $outcomes.ContainsKey($name) -or $outcomes[$name] -notcontains 'Passed') { Fail "run: $name, Passed in HEAD's baseline, did not pass" }
        }
    }
    foreach ($single in $singles) {
        if (-not ($outcomes.Keys | Where-Object { $_.EndsWith(".$single") -and $outcomes[$_] -contains 'Passed' })) { Fail "run: $single did not pass" }
    }
}

function Test-NoEngineChange {
    & git diff --quiet HEAD -- src/ConcurrencyHunter.Analysis src/ConcurrencyHunter.Core
    if ($LASTEXITCODE -ne 0) { Fail 'engine: an engine file differs from HEAD' }
}

# A file's SHA-256 is the one the orchestrator wrote after the task named.
function Test-Pinned([string] $path, [string] $hash, [string] $task) {
    if (-not $hash) { Fail "pin: the orchestrator has not written the SHA-256 of $path after $task" }
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Fail "pin: $path does not exist" }
    $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash
    if ($actual -ne $hash) { Fail "pin: $path changed since $task (SHA-256 $actual)" }
}

# The probe names of the fixtures file's Probes dictionary are exactly the plan's 94.
function Test-FixtureProbes {
    if (-not (Test-Path -LiteralPath $HEAP_FIXTURES -PathType Leaf)) { Fail "heap: $HEAP_FIXTURES does not exist" }
    $names = @([regex]::Matches((Get-Content -LiteralPath $HEAP_FIXTURES -Raw), '(?m)^\s*\["(?<name>[a-z0-9-]+)"\]\s*=') | ForEach-Object { $_.Groups['name'].Value })
    if (@($names | Sort-Object -Unique -CaseSensitive).Count -ne $names.Count) { Fail 'heap: a probe name repeats in the fixtures file' }
    $difference = @(Compare-Object -ReferenceObject $HEAP_PROBES -DifferenceObject $names -CaseSensitive)
    if ($difference.Count -ne 0) { Fail "heap: the fixtures' probes differ from the plan's 94: $(($difference | Select-Object -First 10 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join '; ')" }
}

# MemoryWindowProbeTests' dictionaries named are HEAD's, character for character.
function Test-MemoryDictionaries([string[]] $which) {
    $head = (Invoke-Git @('show', "HEAD:./$MEMORY_TESTS")) -join "`n"
    $work = Get-Content -LiteralPath $MEMORY_TESTS -Raw
    $declarations = @{ Probes = 'Dictionary<string, \(HostedServiceProbe Probe, string\[\] Truth\)> Probes'; Differences = 'Dictionary<string, ProbeDifference> Differences' }
    foreach ($name in $which) {
        if ((Get-DictionaryBlock $work $declarations[$name] $MEMORY_TESTS) -cne (Get-DictionaryBlock $head $declarations[$name] "HEAD's $MEMORY_TESTS")) {
            Fail "heap: MemoryWindowProbeTests.$name differs from HEAD's"
        }
    }
}

# The base record: two sections named by the classes, keyed by exactly their probe names, each an array of findings.
function Test-HeapBaseRecord {
    if (-not (Test-Path -LiteralPath $HEAP_BASE -PathType Leaf)) { Fail "heap: $HEAP_BASE does not exist" }
    try { $record = Get-Content -LiteralPath $HEAP_BASE -Raw | ConvertFrom-Json -AsHashtable } catch { Fail "heap: $HEAP_BASE is not JSON" }
    $sections = @{ WindowHeapProbeTests = $HEAP_PROBES; MemoryWindowProbeTests = (Get-HeadMemoryProbes) }
    $keys = @($record.Keys | Sort-Object -CaseSensitive)
    if (($keys -join ',') -cne 'MemoryWindowProbeTests,WindowHeapProbeTests') { Fail "heap: the base record's sections are $($keys -join ', ')" }
    foreach ($section in $sections.Keys) {
        $difference = @(Compare-Object -ReferenceObject @($sections[$section]) -DifferenceObject @($record[$section].Keys) -CaseSensitive)
        if ($difference.Count -ne 0) { Fail "heap: the base record's $section keys differ from its probes: $(($difference | Select-Object -First 10 | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join '; ')" }
        foreach ($probe in $record[$section].Keys) {
            if ($record[$section][$probe] -isnot [System.Collections.IList]) { Fail "heap: the base record's $section.$probe is not an array of findings" }
        }
    }
}

# Both classes' Removed and Added dictionaries hold no entry.
function Test-EmptyDeltas {
    foreach ($path in $HEAP_TESTS, $MEMORY_TESTS) {
        $source = Get-Content -LiteralPath $path -Raw
        foreach ($name in 'Removed', 'Added') {
            $body = Get-DictionaryBlock $source "\b$name" "$path's $name"
            if ($body.Contains('["')) { Fail "heap: $path's $name holds entries before the engine change" }
        }
    }
}

# A cost file: a first line of SHA-256 values holding every hash given, then three runs of each input and N, with numbers.
function Test-CostFile([string] $path, [string[]] $hashes) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Fail "cost: $path does not exist" }
    $lines = @(Get-Content -LiteralPath $path | Where-Object { $_.Trim() })
    foreach ($hash in $hashes) {
        if (-not $lines[0].ToUpperInvariant().Contains($hash.ToUpperInvariant())) { Fail "cost: the first line of $path lacks the SHA-256 $hash" }
    }
    $rows = @($lines | Select-Object -Skip 1 | ForEach-Object { , ($_ -split "`t") } | Where-Object { $_[2] -match '^[0-9]+$' })
    foreach ($row in $rows) {
        if ($row.Count -lt 7) { Fail "cost: a row of $path has $($row.Count) columns, not 7: $($row -join ' ')" }
        foreach ($column in 3..6) { if ($row[$column] -notmatch '^[0-9]+(\.[0-9]+)?$') { Fail "cost: '$($row[$column])' in $path is no number" } }
    }
    $workloads = @($rows | ForEach-Object { $_[0] } | Sort-Object -Unique)
    if ($workloads.Count -ne 2) { Fail "cost: $path measures $($workloads.Count) inputs, not 2" }
    $sizes = @($workloads | ForEach-Object {
        $workload = $_
        (@($rows | Where-Object { $_[0] -eq $workload } | ForEach-Object { [int] $_[1] } | Sort-Object -Unique) -join ',')
    } | Sort-Object)
    if (($sizes -join ' ') -ne '10,100,1000 8,64,512') { Fail "cost: $path's sizes are $($sizes -join ' / '), not 8, 64, 512 and 10, 100, 1,000" }
    foreach ($workload in $workloads) {
        foreach ($size in @($rows | Where-Object { $_[0] -eq $workload } | ForEach-Object { $_[1] } | Sort-Object -Unique)) {
            $runs = @($rows | Where-Object { $_[0] -eq $workload -and $_[1] -eq $size } | ForEach-Object { $_[2] } | Sort-Object)
            if (($runs -join ',') -ne '1,2,3') { Fail "cost: $path holds runs $($runs -join ',') of $workload N=$size, not 1, 2 and 3" }
        }
    }
}

# The engine files the change touches: MethodSummaryBuilder.cs and IrLowering.cs always, TypeSafety.cs where R14 was made.
function Get-ChangedEngineFiles {
    $changed = Invoke-Git @('diff', '--name-only', 'HEAD', '--relative', '--', 'src/ConcurrencyHunter.Analysis', 'src/ConcurrencyHunter.Core')
    foreach ($path in $changed) { if ($ENGINE_FILES -cnotcontains $path) { Fail "engine: $path differs from HEAD, outside the change's files" } }
    foreach ($path in $ENGINE_FILES[0..1]) { if ($changed -cnotcontains $path) { Fail "engine: $path does not differ from HEAD" } }
    return , $changed
}

function Get-FileSha([string] $path) { return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash }

# The `path<separator>SHA-256` entries of a hash file, by path.
function Read-HashFile([string] $path) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Fail "revert: $path does not exist" }
    $entries = @{}
    foreach ($match in [regex]::Matches((Get-Content -LiteralPath $path -Raw), '(?<path>[A-Za-z0-9_./\\-]+\.(cs|txt))\s*[=:\t ]\s*(?<hash>[0-9A-Fa-f]{64})')) {
        $entries[$match.Groups['path'].Value.Replace('\', '/')] = $match.Groups['hash'].Value.ToUpperInvariant()
    }
    return $entries
}

# The lines a unified diff changes in its old file, and the new file's text it gives applied to that old file's lines.
function Resolve-Diff([string] $diffPath, [string[]] $old) {
    $diff = @(Get-Content -LiteralPath $diffPath)
    if ($diff.Count -eq 0) { Fail "revert: $diffPath is empty" }
    $result = [System.Collections.Generic.List[string]]::new()
    $changed = [System.Collections.Generic.List[int]]::new()
    $next = 0
    for ($i = 0; $i -lt $diff.Count; $i++) {
        if ($diff[$i] -notmatch '^@@ -(?<start>[0-9]+)(,(?<count>[0-9]+))? \+') { continue }
        $start = [int] $Matches['start'] - 1
        if ($Matches['count'] -eq '0') { $start++ }
        if ($start -gt $old.Count) { Fail "revert: $diffPath starts a hunk past the end of the handed-over file" }
        while ($next -lt $start) { $result.Add($old[$next]); $next++ }
        for ($j = $i + 1; $j -lt $diff.Count -and -not $diff[$j].StartsWith('@@'); $j++) {
            $line = $diff[$j]
            if ($line.StartsWith('\')) { continue }
            if (-not $line.StartsWith('+') -and $next -ge $old.Count) { Fail "revert: $diffPath reaches past the end of the handed-over file" }
            if ($line.StartsWith('+')) { $result.Add($line.Substring(1).TrimEnd("`r")); $changed.Add($next); continue }
            $text = if ($line.Length -gt 0) { $line.Substring(1) } else { '' }
            if ($old[$next].TrimEnd("`r") -cne $text.TrimEnd("`r")) { Fail "revert: $diffPath does not apply at line $($next + 1)" }
            if ($line.StartsWith('-')) { $changed.Add($next) } else { $result.Add($old[$next]) }
            $next++
        }
        $i = $j - 1
    }
    while ($next -lt $old.Count) { $result.Add($old[$next]); $next++ }
    # The variant's SHA-256 with either line ending, since the diff does not carry the one the reverted copy was written with.
    $hashes = @("`r`n", "`n" | ForEach-Object {
        [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($result -join $_) + $_))).Replace('-', '')
    })
    return [pscustomobject]@{ Changed = $changed.ToArray(); Hashes = $hashes }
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
    Fail "revert: no declaration of $name"
}

$REVERTS = @(
    @{ Directory = 'revert-r11'; File = $ENGINE_FILES[0]; Method = 'WindowCallPoints'
       Failing = @("${HEAP_CLASS}Probe_answers_as_run_time_calls_for_or_as_its_named_difference(name: `"merged-span-cell`")", 'points:as-span')
       Controls = @('points:span-ctor', 'points:string-as-span', 'points:as-span-at-1') },
    @{ Directory = 'revert-r12'; File = $ENGINE_FILES[0]; Method = 'WindowConstructorPoints'
       Failing = @("${HEAP_CLASS}Probe_answers_as_run_time_calls_for_or_as_its_named_difference(name: `"returned-memory-ctor-cell`")", 'points:span-ctor')
       Controls = @('points:as-span', 'points:memory-ctor-at-1', 'points:span-ctor-ref') },
    @{ Directory = 'revert-decider'; File = $ENGINE_FILES[0]; Method = 'CoversArray'
       Failing = @("${HEAP_CLASS}Probe_answers_as_run_time_calls_for_or_as_its_named_difference(name: `"ref-slot-cell`")",
                   "${HEAP_CLASS}Probe_answers_as_run_time_calls_for_or_as_its_named_difference(name: `"cast-memory-ctor-cell`")")
       Controls = @('points:as-span', 'points:span-ctor') },
    @{ Directory = 'revert-whole'; File = $ENGINE_FILES[0]; Method = 'CoversWholeArray'
       Failing = @('points:as-span-at-1', 'points:span-ctor-at-1')
       Controls = @('points:as-span', 'points:span-ctor', 'points:memory-ctor-at-1', 'points:foreign-ctor', 'points:foreign-as-span',
                    'points:source-memory-extensions') },
    @{ Directory = 'revert-r13'; File = $ENGINE_FILES[1]; Method = 'IsRecognizedWindowConstructor'
       Failing = @("${MEMORY_CLASS}Probe_answers_as_run_time_calls_for_or_as_its_named_difference(name: `"memory-constructor-over-the-array`")",
                   "${HEAP_CLASS}Memory_constructors_leave_no_gap")
       Controls = @('points:as-span', 'points:span-ctor') },
    @{ Directory = 'revert-r14'; File = $ENGINE_FILES[2]; Method = 'CannotBe'
       Failing = @('copy-from:memory')
       Controls = @('ConcurrencyHunter.Core.Tests.Engine.TypeSafetyTests.A_member_of_a_span_keeps_an_array_the_span_is_made_from') }
)

# A test name a revert entry stands for: a points form, any copy-from memory probe, or a full name.
function Resolve-RevertName([string] $entry, [hashtable] $outcomes, [string] $wanted) {
    if ($entry.StartsWith('points:')) { return , @("${HEAP_CLASS}Window_value_points_as_its_form_calls_for(form: `"$($entry.Substring(7))`")") }
    if ($entry -eq 'copy-from:memory') {
        return , @($outcomes.Keys | Where-Object { $_ -like "${HEAP_CLASS}Probe_answers_as_run_time_calls_for_or_as_its_named_difference(name: `"copy-from-memory*-cell`")" -and $outcomes[$_].Outcome -eq $wanted })
    }
    return , @($entry)
}

# Each revert directory of the parts made: its files, its build, its failing probes and passing controls, its variant inside the
# part's method, reproduced by its diff, its hashes of the engine and test files, written before its trx, and read by the
# orchestrator in the run log.
function Test-Reverts([string[]] $changed) {
    $log = Get-Content -LiteralPath '.forge/20261128-200051-5f7f46/forge.log' -Raw
    $tests = @($HEAP_FIXTURES, $HEAP_TESTS, $MEMORY_TESTS, 'src/ConcurrencyHunter.Core.Tests/Engine/TypeSafetyTests.cs')
    foreach ($revert in $REVERTS) {
        if ($revert.File -eq $ENGINE_FILES[2] -and $changed -cnotcontains $ENGINE_FILES[2]) { continue }
        $directory = "scratch/e1/$($revert.Directory)"
        if (-not (Test-Path -LiteralPath $directory -PathType Container)) { Fail "revert: $directory does not exist" }
        $files = @(Get-ChildItem -LiteralPath $directory -File | ForEach-Object Name)
        $trx = @($files | Where-Object { $_.EndsWith('.trx') })
        $expected = @('build.log', 'engine.sha256', 'test.log', 'tests.sha256', 'variant.diff', 'variant.sha256')
        $other = @($files | Where-Object { $expected -cnotcontains $_ -and -not $_.EndsWith('.trx') })
        if ($trx.Count -ne 1 -or $other.Count -ne 0 -or @($expected | Where-Object { $files -cnotcontains $_ }).Count -ne 0) {
            Fail "revert: $directory holds $($files -join ', '), not exactly the build and test logs, one trx and the four hash and diff files"
        }
        if (-not (Select-String -LiteralPath "$directory/build.log" -Pattern 'Build succeeded' -Quiet)) { Fail "revert: $directory/build.log does not report the build succeeded" }
        $xml = [xml] (Get-Content -LiteralPath "$directory/$($trx[0])" -Raw)
        if ([int] $xml.TestRun.ResultSummary.Counters.failed -lt 1) { Fail "revert: $directory's trx shows no failure" }
        $outcomes = @{}
        foreach ($result in @($xml.TestRun.Results.UnitTestResult)) {
            # A passed result has no Output element, so the message is read by tag name rather than by property.
            $message = @($result.GetElementsByTagName('Message') | ForEach-Object { $_.InnerText }) -join "`n"
            $outcomes[$result.testName] = [pscustomobject]@{ Outcome = $result.outcome; Message = $message }
        }
        foreach ($entry in $revert.Failing) {
            $names = Resolve-RevertName $entry $outcomes 'Failed'
            if ($names.Count -eq 0) { Fail "revert: no $entry failed in $directory" }
            foreach ($name in $names) {
                if (-not $outcomes.ContainsKey($name) -or $outcomes[$name].Outcome -ne 'Failed') { Fail "revert: $name did not fail in $directory" }
                if ($outcomes[$name].Message -notmatch 'Assert\.' -or $outcomes[$name].Message -match 'error CS[0-9]+') { Fail "revert: $name failed in $directory without an assertion's message" }
            }
        }
        foreach ($entry in $revert.Controls) {
            foreach ($name in (Resolve-RevertName $entry $outcomes 'Passed')) {
                if (-not $outcomes.ContainsKey($name) -or $outcomes[$name].Outcome -ne 'Passed') { Fail "revert: control $name did not pass in $directory" }
            }
        }
        $handedOver = @(Get-Content -LiteralPath $revert.File)
        $variant = Resolve-Diff "$directory/variant.diff" $handedOver
        $range = Get-MethodRange $handedOver $revert.Method
        if ($variant.Changed.Count -eq 0) { Fail "revert: $directory/variant.diff changes nothing" }
        foreach ($line in $variant.Changed) {
            if ($line -lt $range[0] -or $line -gt $range[1]) { Fail "revert: $directory/variant.diff changes line $($line + 1) of $($revert.File), outside $($revert.Method)" }
        }
        $variantHashes = Read-HashFile "$directory/variant.sha256"
        foreach ($path in $changed) {
            if (-not $variantHashes.ContainsKey($path)) { Fail "revert: $directory/variant.sha256 has no entry for $path" }
            $current = Get-FileSha $path
            if ($path -ceq $revert.File) {
                if ($variantHashes[$path] -eq $current) { Fail "revert: $directory's variant of $path equals the handed-over file" }
                if ($variant.Hashes -notcontains $variantHashes[$path]) { Fail "revert: $directory/variant.diff applied to $path does not give the file variant.sha256 names" }
            } elseif ($variantHashes[$path] -ne $current) { Fail "revert: $directory ran with $path other than the handed-over file" }
        }
        $testHashes = Read-HashFile "$directory/tests.sha256"
        foreach ($path in $tests) {
            if (-not $testHashes.ContainsKey($path) -or $testHashes[$path] -ne (Get-FileSha $path)) { Fail "revert: $directory/tests.sha256 does not hold $path as the tree holds it now" }
        }
        $engineHashes = Read-HashFile "$directory/engine.sha256"
        foreach ($path in $changed) {
            if (-not $engineHashes.ContainsKey($path) -or $engineHashes[$path] -ne (Get-FileSha $path)) { Fail "revert: $directory/engine.sha256 does not hold $path as the tree holds it now" }
        }
        if ((Get-Item -LiteralPath "$directory/$($trx[0])").LastWriteTimeUtc -le (Get-Item -LiteralPath "$directory/variant.sha256").LastWriteTimeUtc) {
            Fail "revert: $directory's trx was not written after variant.sha256"
        }
        if ($log -notmatch "Variant reading $($revert.Directory):") { Fail "revert: the run log holds no orchestrator's reading of $directory/variant.diff ('Variant reading $($revert.Directory):')" }
    }
}

# The rows of a cost file: input, N, run and the four measures.
function Read-CostRows([string] $path) {
    return , @(Get-Content -LiteralPath $path | Select-Object -Skip 1 | Where-Object { $_.Trim() } | ForEach-Object { , ($_ -split "`t") } |
               Where-Object { $_[2] -match '^[0-9]+$' })
}

function Get-Median([double[]] $values) {
    $sorted = @($values | Sort-Object)
    if ($sorted.Count % 2 -eq 1) { return $sorted[[int][Math]::Floor($sorted.Count / 2)] }
    return ($sorted[$sorted.Count / 2 - 1] + $sorted[$sorted.Count / 2]) / 2
}

# The cost files and R19's verdict: medians of all runs a side per input and N; time and bytes within their bounds; the excess of
# accesses per array never above 1.25 times its value at the input's smallest N (or 1).
function Test-Costs {
    Test-Pinned $COST_BASE $COST_BASE_SHA256 'task 5'
    Test-Pinned $COST_PROBE $COST_PROBE_SHA256 'task 5'
    $baseHeader = (Get-Content -LiteralPath $COST_BASE -TotalCount 1)
    $baseHashes = @([regex]::Matches($baseHeader, '[0-9A-Fa-f]{64}') | ForEach-Object { $_.Value })
    Test-CostFile 'scratch/e1/cost/stack.tsv' @(@($ENGINE_FILES | ForEach-Object { Get-FileSha $_ }) + $COST_PROBE_SHA256)
    $rerunBase = 'scratch/e1/cost/reruns-base.tsv'
    $rerunStack = 'scratch/e1/cost/reruns-stack.tsv'
    if ((Test-Path -LiteralPath $rerunBase) -ne (Test-Path -LiteralPath $rerunStack)) { Fail 'cost: one rerun file exists without the other' }
    $base = Read-CostRows $COST_BASE
    $stack = Read-CostRows 'scratch/e1/cost/stack.tsv'
    if (Test-Path -LiteralPath $rerunBase) {
        Test-CostFile $rerunBase $baseHashes
        Test-CostFile $rerunStack @(@($ENGINE_FILES | ForEach-Object { Get-FileSha $_ }) + $COST_PROBE_SHA256)
        $base += Read-CostRows $rerunBase
        $stack += Read-CostRows $rerunStack
    }
    foreach ($workload in @($base | ForEach-Object { $_[0] } | Sort-Object -Unique)) {
        $sizes = @($base | Where-Object { $_[0] -eq $workload } | ForEach-Object { [int] $_[1] } | Sort-Object -Unique)
        $smallest = $null
        foreach ($size in $sizes) {
            $b = @($base | Where-Object { $_[0] -eq $workload -and [int] $_[1] -eq $size })
            $s = @($stack | Where-Object { $_[0] -eq $workload -and [int] $_[1] -eq $size })
            if ($s.Count -ne $b.Count) { Fail "cost: $workload N=$size has $($b.Count) base runs and $($s.Count) stack runs" }
            $time = @{ Base = Get-Median @($b | ForEach-Object { [double] $_[3] }); Stack = Get-Median @($s | ForEach-Object { [double] $_[3] }) }
            $bytes = @{ Base = Get-Median @($b | ForEach-Object { [double] $_[4] }); Stack = Get-Median @($s | ForEach-Object { [double] $_[4] }) }
            $accesses = @{ Base = Get-Median @($b | ForEach-Object { [double] $_[5] }); Stack = Get-Median @($s | ForEach-Object { [double] $_[5] }) }
            if ($time.Stack -gt 1.25 * $time.Base + 50) { Fail "cost: $workload N=$size takes $($time.Stack) ms against the base's $($time.Base)" }
            if ($bytes.Stack -gt 1.25 * $bytes.Base + 16MB) { Fail "cost: $workload N=$size allocates $($bytes.Stack) bytes against the base's $($bytes.Base)" }
            $perArray = [Math]::Max(0, $accesses.Stack - $accesses.Base) / $size
            if ($null -eq $smallest) { $smallest = [Math]::Max($perArray, 1) }
            if ($perArray -gt 1.25 * $smallest) { Fail "cost: $workload N=$size collects $perArray accesses more per array, past 1.25 times the smallest N's" }
        }
    }
}

# A paragraph of a Markdown file: from the line a pattern starts to the next blank line.
function Get-Paragraph([string] $path, [string] $pattern) {
    [string[]] $lines = @(Get-Content -LiteralPath $path)
    $start = [Array]::FindIndex($lines, [Predicate[string]] { param($line) $line -match $pattern })
    if ($start -lt 0) { Fail "docs: no paragraph of $path matches '$pattern'" }
    $end = $start
    while ($end + 1 -lt $lines.Count -and $lines[$end + 1].Trim()) { $end++ }
    return ($lines[$start..$end] -join "`n")
}

function Test-DocTokens([string[]] $changed) {
    $td034 = Get-Paragraph 'docs/SPEC.md' '^\*\*TD-034\.\*\*'
    foreach ($token in 'Memory<T>(T[])', 'ReadOnlyMemory<T>(T[])', 'MemoryManager<T>') { if (-not $td034.Contains($token)) { Fail "docs: TD-034 does not name $token" } }
    $td043 = Get-Paragraph 'docs/SPEC.md' '^\*\*TD-043\.\*\*'
    foreach ($token in 'points-to', 'AsSpan(array)', 'AsSpan(array, start)', 'Slice') { if (-not $td043.Contains($token)) { Fail "docs: TD-043 does not name $token" } }
    if ($changed -ccontains $ENGINE_FILES[2]) {
        foreach ($paragraph in (Get-Paragraph 'docs/SPEC.md' 'Массив — это и span'), (Get-Paragraph 'CONTEXT.md' 'since a span made from it is the array')) {
            foreach ($token in 'Memory<T>', 'ReadOnlyMemory<T>') { if (-not $paragraph.Contains($token)) { Fail "docs: a receiver passage does not name $token" } }
        }
    }
}

# The leaf values of a JSON value by path, fingerprints apart.
function Get-JsonLeaves($value, [string] $path, [hashtable] $leaves) {
    if ($value -is [System.Collections.IDictionary]) { foreach ($key in $value.Keys) { Get-JsonLeaves $value[$key] $(if ($path) { "$path.$key" } else { $key }) $leaves } }
    elseif ($value -is [System.Collections.IList] -and $value -isnot [string]) { for ($i = 0; $i -lt $value.Count; $i++) { Get-JsonLeaves $value[$i] "$path[$i]" $leaves } }
    else { $leaves[$path] = [string] $value }
}

# demo-shift.md accounts for every difference between HEAD's demo snapshot and the working one, each line with its kind and verdict.
function Test-DemoShift {
    $shift = 'scratch/e1/demo-shift.md'
    if (-not (Test-Path -LiteralPath $shift -PathType Leaf)) { Fail "demo: $shift does not exist" }
    $lines = @(Get-Content -LiteralPath $shift | Where-Object { $_.Trim() })
    $head = (Invoke-Git @('show', 'HEAD:./src/ConcurrencyHunter.Cli.Tests/Snapshots/demo.json')) -join "`n" | ConvertFrom-Json -AsHashtable
    $work = Get-Content -LiteralPath 'src/ConcurrencyHunter.Cli.Tests/Snapshots/demo.json' -Raw | ConvertFrom-Json -AsHashtable
    $headPrints = @($head.counts.fingerprints)
    $workPrints = @($work.counts.fingerprints)
    $head.counts.Remove('fingerprints'); $work.counts.Remove('fingerprints')
    $headLeaves = @{}; $workLeaves = @{}
    Get-JsonLeaves $head '' $headLeaves; Get-JsonLeaves $work '' $workLeaves
    $paths = @(@($headLeaves.Keys) + @($workLeaves.Keys) | Sort-Object -Unique | Where-Object { $headLeaves[$_] -ne $workLeaves[$_] })
    $removed = @($headPrints | Where-Object { $workPrints -cnotcontains $_ })
    $added = @($workPrints | Where-Object { $headPrints -cnotcontains $_ })
    if ($paths.Count -eq 0 -and $removed.Count -eq 0 -and $added.Count -eq 0) {
        if ($lines.Count -ne 1 -or $lines[0].Trim() -ne 'unchanged') { Fail "demo: the snapshot equals HEAD's, so $shift must read 'unchanged' alone" }
        return , $lines
    }
    if ($lines | Where-Object { $_ -match '^\s*added\s+FALSE\b' }) { Fail 'demo: a line records an added false pair' }
    foreach ($print in $removed) {
        if (-not ($lines | Where-Object { $_ -match '^\s*removed\s+NO_RACE\b' -and $_.Contains($print) })) { Fail "demo: the removed fingerprint $print has no 'removed NO_RACE' line" }
    }
    foreach ($print in $added) {
        if (-not ($lines | Where-Object { $_ -match '^\s*added\s+(REAL|TD034)\b' -and $_.Contains($print) })) { Fail "demo: the added fingerprint $print has no 'added REAL' or 'added TD034' line" }
    }
    foreach ($path in $paths) {
        if (-not ($lines | Where-Object { $_ -match '^\s*changed\b' -and $_.Contains($path) })) { Fail "demo: the changed value $path has no 'changed' line" }
    }
    return , $lines
}

# The section of the run record whose heading starts a text, by its subsections.
function Get-RecordSections([string] $heading) {
    [string[]] $lines = @(Get-Content -LiteralPath $RECORD)
    $start = [Array]::FindIndex($lines, [Predicate[string]] { param($line) $line.StartsWith($heading) })
    if ($start -lt 0) { Fail "record: no section heading starting '$heading' in $RECORD" }
    $sections = @{}; $current = $null
    for ($i = $start + 1; $i -lt $lines.Count -and -not $lines[$i].StartsWith('## '); $i++) {
        if ($lines[$i].StartsWith('### ')) { $current = $lines[$i].Substring(4).Trim(); $sections[$current] = [System.Collections.Generic.List[string]]::new(); continue }
        if ($current) { $sections[$current].Add($lines[$i]) }
    }
    return $sections
}

# The lines of slice 1's grid and issues subsections in a text of the record: from the line after `### Сетка форм` of the
# `## #554, #563` section to its `### Прогоны` line.
function Get-Slice1CitationRegion([string[]] $lines, [string] $what) {
    $section = [Array]::FindIndex($lines, [Predicate[string]] { param($line) $line.StartsWith('## #554, #563') })
    if ($section -lt 0) { Fail "record: the $what record has no section '## #554, #563'" }
    $grid = [Array]::FindIndex($lines, $section, [Predicate[string]] { param($line) $line -ceq '### Сетка форм' })
    $runs = [Array]::FindIndex($lines, $section, [Predicate[string]] { param($line) $line -ceq '### Прогоны' })
    if ($grid -lt 0 -or $runs -lt $grid) { Fail "record: the $what record's slice-1 section lacks '### Сетка форм' before '### Прогоны'" }
    return [pscustomobject]@{ Start = $grid + 1; End = $runs }
}

# The probe names a dictionary of a class names.
function Get-DictionaryKeys([string] $path, [string] $declaration) {
    $body = Get-DictionaryBlock (Get-Content -LiteralPath $path -Raw) $declaration "$path's dictionary"
    return , @([regex]::Matches($body, '(?m)^\s*\["(?<name>[a-z0-9-]+)"\]\s*=') | ForEach-Object { $_.Groups['name'].Value } | Sort-Object -Unique)
}

function Test-HeapRecord([string[]] $changed, [string[]] $shiftLines) {
    $blob = Invoke-Git @('show', ':./docs/runs/5g-E1.md')
    $staged = @(foreach ($line in $blob) { $line.TrimEnd("`r") })
    $working = @(Get-Content -LiteralPath $RECORD)
    # D-0026: slice 1's grid and issues subsections, from `### Сетка форм` to `### Прогоны` of `## #554, #563`, may change in
    # table rows and list lines; before them the staged record is unchanged, after them it is a prefix of the working one.
    $stagedRegion = Get-Slice1CitationRegion $staged 'staged'
    $workingRegion = Get-Slice1CitationRegion $working 'working'
    if ($stagedRegion.Start -ne $workingRegion.Start) { Fail 'record: the staged record changed before slice 1''s grid subsection' }
    for ($i = 0; $i -lt $stagedRegion.Start; $i++) {
        if ($working[$i] -cne $staged[$i]) { Fail "record: line $($i + 1) of the staged record changed" }
    }
    $removed = [System.Collections.Generic.List[string]]::new([string[]] @($staged[$stagedRegion.Start..($stagedRegion.End - 1)]))
    $added = [System.Collections.Generic.List[string]]::new()
    foreach ($line in @($working[$workingRegion.Start..($workingRegion.End - 1)])) { if (-not $removed.Remove($line)) { $added.Add($line) } }
    foreach ($line in @($removed) + @($added)) {
        if (-not ($line.StartsWith('|') -or $line.StartsWith('- '))) { Fail "record: slice 1's grid or issues subsection changed outside table rows and list lines: '$line'" }
    }
    $offset = $workingRegion.End - $stagedRegion.End
    for ($i = $stagedRegion.End; $i -lt $staged.Count; $i++) {
        if ($i + $offset -ge $working.Count -or $working[$i + $offset] -cne $staged[$i]) { Fail "record: line $($i + 1) of the staged record changed; past slice 1's issues subsection slice 2 only appends" }
    }
    $sections = Get-RecordSections '## #552'
    foreach ($name in 'Изменение', 'Сетка форм', 'Монотонность', 'Откаты частей', 'Demo', 'Стоимость', 'Прогоны') {
        if (-not $sections.ContainsKey($name) -or -not (($sections[$name] -join "`n").Trim())) { Fail "record: subsection '### $name' is missing or empty" }
    }
    $text = @{}; foreach ($key in $sections.Keys) { $text[$key] = $sections[$key] -join "`n" }
    foreach ($token in 'R11', 'R12', 'R13', 'R14', 'CoversArray', 'CoversWholeArray') { if (-not $text['Изменение'].Contains($token)) { Fail "record: the change subsection does not name $token" } }
    if ($changed -cnotcontains $ENGINE_FILES[2]) {
        foreach ($probe in 'copy-from-memory-cell', 'copy-from-memory-at-1-cell', 'copy-from-memory-ctor-cell', 'copy-from-memory-ctor-at-1-cell') {
            if (-not $text['Изменение'].Contains($probe)) { Fail "record: R14 was not made, and the change subsection does not name $probe" }
        }
    }
    foreach ($route in 'returned-merged', 'callee-merged', 'opaque-read', 'copy-into', 'copy-from', 'task-run', 'returned', 'merged', 'stored', 'fill') {
        if (-not $text['Сетка форм'].Contains($route)) { Fail "record: the grid subsection does not name the route $route" }
    }
    if ($text['Сетка форм'] -notmatch '(?<![0-9])94(?![0-9])') { Fail 'record: the grid subsection does not give the 94 probes its routes sum to' }
    $differences = @((Get-DictionaryKeys $HEAP_TESTS 'Dictionary<string, ProbeDifference> Differences') + (Get-DictionaryKeys $MEMORY_TESTS 'Dictionary<string, ProbeDifference> Differences'))
    $added = @((Get-DictionaryKeys $HEAP_TESTS '\bAdded') + (Get-DictionaryKeys $MEMORY_TESTS '\bAdded'))
    $removed = @((Get-DictionaryKeys $HEAP_TESTS '\bRemoved') + (Get-DictionaryKeys $MEMORY_TESTS '\bRemoved'))
    foreach ($probe in @($differences + $added + $POINTS_FORMS)) { if (-not $text['Сетка форм'].Contains($probe)) { Fail "record: the grid subsection does not name $probe" } }
    foreach ($probe in $removed) { if (-not $text['Монотонность'].Contains($probe)) { Fail "record: the monotonicity subsection does not name $probe" } }
    foreach ($issue in '#578', '#579', '#581') {
        if ($text['Монотонность'] -notmatch "$issue(?![0-9])") { Fail "record: the monotonicity subsection does not name $issue" }
    }
    foreach ($revert in $REVERTS) {
        if ($revert.File -eq $ENGINE_FILES[2] -and $changed -cnotcontains $ENGINE_FILES[2]) { continue }
        if (-not $text['Откаты частей'].Contains($revert.Directory)) { Fail "record: the revert subsection does not name $($revert.Directory)" }
    }
    foreach ($line in $shiftLines) {
        $tokens = @($line.Trim() -split '\s+')
        $keys = @([regex]::Matches($line, '(?<![0-9a-f])[0-9a-f]{16}(?![0-9a-f])') | ForEach-Object { $_.Value }) + @($(if ($tokens[0] -eq 'changed' -and $tokens.Count -gt 1) { $tokens[1] }))
        foreach ($key in $keys) {
            if (-not $text['Demo'].Contains($key)) { Fail "record: the demo subsection does not carry '$key' of demo-shift.md" }
        }
    }
    $cost = $text['Стоимость'] -replace '(?<=[0-9])[,  ](?=[0-9]{3})', ''
    foreach ($size in '8', '64', '512', '10', '100', '1000') { if ($cost -notmatch "(?<![0-9])$size(?![0-9])") { Fail "record: the cost subsection does not name N = $size" } }
    $runs = $text['Прогоны'] -replace '(?<=[0-9])[,  ](?=[0-9]{3})', ''
    foreach ($directory in 'scratch/e1/t5/', 'scratch/e1/t6/', 'scratch/e1/g2/') {
        if (-not $text['Прогоны'].Contains($directory)) { Fail "record: the runs subsection does not name $directory" }
        foreach ($log in 'build.log', 'test.log') {
            if (-not (Test-Path -LiteralPath "$directory$log")) { Fail "record: $directory$log does not exist" }
        }
        foreach ($trx in @(Get-ChildItem -LiteralPath $directory -Filter *.trx -File)) {
            $total = ([xml] (Get-Content -LiteralPath $trx.FullName -Raw)).TestRun.ResultSummary.Counters.total
            if ($runs -notmatch "(?<![0-9])$total(?![0-9])") { Fail "record: the runs subsection does not give the $total cases of a trx in $directory" }
        }
        if ($text['Прогоны'] -match '\.trx\b') { Fail 'record: the runs subsection names a trx file' }
    }
    $draft = 'scratch/e1/commit-message-slice2.txt'
    if (-not (Test-Path -LiteralPath $draft)) { Fail "commit: $draft does not exist" }
    $raw = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $draft))
    $line = if ($raw.EndsWith("`r`n")) { $raw.Substring(0, $raw.Length - 2) } elseif ($raw.EndsWith("`n")) { $raw.Substring(0, $raw.Length - 1) } else { $raw }
    if (-not $line -or $line.Contains("`n") -or $line.Contains("`r")) { Fail "commit: $draft is not exactly one non-empty line" }
    if (-not $line.EndsWith('(#552, run 5g E1)')) { Fail 'commit: the line does not end exactly with (#552, run 5g E1)' }
    foreach ($word in 'Co-Authored-By', 'gate', 'suite', 'гейт', 'сюит') {
        if ($line.IndexOf($word, [StringComparison]::OrdinalIgnoreCase) -ge 0) { Fail "commit: the draft contains '$word'" }
    }
}

# The checks of the engine change: runs, baseline, scope with the engine files, pins, frozen Probes, and the reverts.
function Test-HeapEngine([string] $directory, [string[]] $classes, [string[]] $singles, [int] $projects, [hashtable] $extra) {
    $changed = Get-ChangedEngineFiles
    $memoryNames = Get-MemoryNames
    $names = $HEAP_ENGINE_NAMES + $memoryNames
    if ($changed -ccontains $ENGINE_FILES[2]) { $names += $TYPE_SAFETY_FACT }
    Test-RunDirectory $directory $names $classes $singles $projects
    Test-AddedRows ($PROBE_NAMES + $MATRIX_NAMES + $names) @()
    $allowed = @{ $HEAP_FIXTURES = @('??'); $HEAP_TESTS = @('??'); $HEAP_BASE = @('??'); $MEMORY_TESTS = @(' M')
                  $ENGINE_FILES[0] = @(' M'); $ENGINE_FILES[1] = @(' M') }
    if ($changed -ccontains $ENGINE_FILES[2]) { $allowed[$ENGINE_FILES[2]] = @(' M'); $allowed['src/ConcurrencyHunter.Core.Tests/Engine/TypeSafetyTests.cs'] = @(' M') }
    foreach ($key in $extra.Keys) { $allowed[$key] = $extra[$key] }
    Test-SnapshotScope $allowed @($HEAP_FIXTURES, $HEAP_TESTS, $HEAP_BASE, $MEMORY_TESTS, $ENGINE_FILES[0], $ENGINE_FILES[1])
    Test-Pinned $HEAP_FIXTURES $HEAP_FIXTURES_SHA256 'task 4'
    Test-Pinned $HEAP_BASE $HEAP_BASE_SHA256 'task 5'
    Test-Pinned $COST_BASE $COST_BASE_SHA256 'task 5'
    Test-Pinned $COST_PROBE $COST_PROBE_SHA256 'task 5'
    Test-FixtureProbes
    Test-MemoryDictionaries @('Probes')
    Test-HeapBaseRecord
    Test-Reverts $changed
    return , $changed
}

$G2_CLASSES = @('WindowHeapProbeTests', 'MemoryWindowProbeTests', 'TypeSafetyTests', 'CancellationCoverageTests', 'IterationShortcutMatrixTests',
                'ArrayEnumerationTests', 'AsyncTailArrayParameterProbeTests', 'AtomicOperationTests', 'CollectionCountersTests',
                'CollectionPatternProbeTests', 'CompoundAssignmentLoweringTests', 'DeepReadTests', 'ElementSelectorTests', 'KnownCallShapeTests',
                'ModelLockTests', 'PairContentTests', 'RefChainTests', 'ReferenceAccessTests', 'SemanticGapTests', 'TextNumbersTests',
                'UnknownEffectTests', 'UserSliceOffsetTests', 'TreeConfinedTests', 'AwaiterRecognitionTests', 'ValueProvenanceTests')
$G2_SINGLES = @('MetricsCommandTests.Demo_measurement_matches_the_snapshot')

# The docs, the demo snapshot and CONTEXT.md where R14 was made may show beside the engine change from task 7 on.
function Get-DocsFiles([bool] $r14) {
    $files = @{ 'docs/SPEC.md' = @(' M'); 'src/ConcurrencyHunter.Cli.Tests/Snapshots/demo.json' = @(' M') }
    if ($r14) { $files['CONTEXT.md'] = @(' M') }
    return $files
}

# The checks of task 7: task 6's over G2's filter with the docs in scope, the costs, check-docs, the doc tokens and the demo's shift.
function Test-HeapDocs([string] $directory, [hashtable] $extra) {
    $r14 = (Invoke-Git @('diff', '--name-only', 'HEAD', '--relative', '--', $ENGINE_FILES[2])).Count -gt 0
    $allowed = Get-DocsFiles $r14
    foreach ($key in $extra.Keys) { $allowed[$key] = $extra[$key] }
    $changed = Test-HeapEngine $directory $G2_CLASSES $G2_SINGLES 2 $allowed
    Test-Costs
    Test-Docs
    Test-DocTokens $changed
    $shift = Test-DemoShift
    return [pscustomobject]@{ Changed = $changed; Shift = @($shift) }
}

$trxPath = if ($Trx) { [IO.Path]::GetFullPath($Trx, (Get-Location).Path) } else { $null }
$trxDirectory = if ($TrxDirectory) { [IO.Path]::GetFullPath($TrxDirectory, (Get-Location).Path) } else { $null }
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
        Test-AddedRows ($PROBE_NAMES + $MATRIX_NAMES) (Get-Slice2Names)
        Test-SnapshotScope $SLICE2_FILES @('docs/runs/5g-E1.md')
        Test-BaseRecord
        Test-Docs
        Test-Record
        Test-CommitDraft
    }
    'heap-truth' {
        if ($HEAP_PROBES.Count -ne 94 -or $HEAP_SITES.Count -ne 28 -or $POINTS_FORMS.Count -ne 35) {
            Fail "heap-truth: the script's inventory holds $($HEAP_PROBES.Count) probes, $($HEAP_SITES.Count) sites and $($POINTS_FORMS.Count) forms"
        }
        Test-SnapshotScope @{ $HEAP_FIXTURES = @('??') } @($HEAP_FIXTURES)
        Test-NoEngineChange
        & git diff --quiet -- build/test-baseline.txt
        if ($LASTEXITCODE -ne 0) { Fail 'baseline: the working baseline differs from the index' }
        if (Test-Path -LiteralPath $HEAP_BASE) { Fail "heap-truth: $HEAP_BASE exists before task 5" }
        if (Test-Path -LiteralPath $HEAP_TESTS) { Fail "heap-truth: $HEAP_TESTS exists before task 5" }
        Test-FixtureProbes
    }
    'heap-grid' {
        if ($HEAP_GRID_NAMES.Count -ne 218) { Fail "heap-grid: the script's inventory holds $($HEAP_GRID_NAMES.Count) names, not 218" }
        $memoryNames = Get-MemoryNames
        Test-RunDirectory $trxDirectory ($HEAP_GRID_NAMES + $memoryNames) @('WindowHeapProbeTests', 'MemoryWindowProbeTests') @() 1
        Test-AddedRows ($PROBE_NAMES + $MATRIX_NAMES + $HEAP_GRID_NAMES + $memoryNames) @()
        Test-SnapshotScope @{ $HEAP_FIXTURES = @('??'); $HEAP_TESTS = @('??'); $HEAP_BASE = @('??'); $MEMORY_TESTS = @(' M') } @($HEAP_FIXTURES, $HEAP_TESTS, $HEAP_BASE, $MEMORY_TESTS)
        Test-NoEngineChange
        Test-Pinned $HEAP_FIXTURES $HEAP_FIXTURES_SHA256 'task 4'
        Test-FixtureProbes
        Test-MemoryDictionaries @('Probes', 'Differences')
        Test-HeapBaseRecord
        Test-EmptyDeltas
        if (-not (Test-Path -LiteralPath $COST_PROBE -PathType Leaf)) { Fail "cost: $COST_PROBE does not exist" }
        Test-CostFile $COST_BASE @(@($ENGINE_FILES | ForEach-Object { (Get-FileHash -Algorithm SHA256 -LiteralPath $_).Hash }) + (Get-FileHash -Algorithm SHA256 -LiteralPath $COST_PROBE).Hash)
    }
    'heap-engine' {
        $classes = @('WindowHeapProbeTests', 'MemoryWindowProbeTests', 'TypeSafetyTests', 'CancellationCoverageTests')
        $null = Test-HeapEngine $trxDirectory $classes @() 1 @{}
    }
    'heap-docs' {
        $null = Test-HeapDocs $trxDirectory @{}
    }
    'heap-final' {
        $docs = Test-HeapDocs $trxDirectory @{}
        $status = Invoke-Git @('status', '--porcelain=v1', '--', $RECORD)
        if (-not ($status | Where-Object { $_.Length -gt 3 -and $_[1] -eq 'M' })) {
            Fail "record: $RECORD shows no working change"
        }
        Test-HeapRecord $docs.Changed $docs.Shift
    }
}

Write-Host "PASS: -Step $Step"
exit 0
