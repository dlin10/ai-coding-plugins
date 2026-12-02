<#
.SYNOPSIS
Fails when a change drops a real race the window probes' labels already hold: run it before a change to the window storage state
lands.

.DESCRIPTION
The tests judge the window probes' state against src/ConcurrencyHunter.Core.Tests/Engine/WindowStorageBase.json and
WindowStorageAnswers.json, and a label whose Race is real requires its race (its sites and rule) to be given or missed with an issue.
They cannot see a real label that a change deletes together with its finding. This script compares the labels of both files in the
working tree with those of a base commit (-Base, by default HEAD, of which an uncommitted patch is the difference) and fails, naming
each, when a label the base calls real is gone from the working tree, or when a label of the base that the working tree keeps, real
or not, has another Race or other Names there, compared ordinally. A label's Race and Names are its truth and do not change once
written: otherwise a label that is not real could be rewritten as real, and its finding would stand for a race whose own finding is
lost. A label is found by its class, probe, identity, sites and rule, so a changed key reads as a label gone.

-Base must name a commit, and the record must be read from it and from the working tree; WindowStorageAnswers.json may be absent from
either. The script prints how many real labels it found in the base and compared, and fails when the base holds fewer than the frozen
record's 115, so a wrong commit, a missing file or an empty reading cannot pass with nothing compared. Labels the base lacks are the
tests' to judge, and so is whether a label that is not real may go.
#>
[CmdletBinding()]
param([string] $Base = 'HEAD')

$ErrorActionPreference = 'Stop'
$realLabelsOfTheRecord = 115
$folder = 'plugins/concurrency-hunter/src/ConcurrencyHunter.Core.Tests/Engine'
$record = 'WindowStorageBase.json'
$state = 'WindowStorageAnswers.json'
$root = (git -C $PSScriptRoot rev-parse --show-toplevel).Trim()

function Stop-Check([string] $message) {
    Write-Host $message
    exit 1
}

# The labels of the given texts, by '<class>/<probe> || <identity> || <sites> || <rule>', each as '<race> <count> <names>', the
# names joined by U+001F. System.Text.Json reads every string as written: ConvertFrom-Json turns a string that reads as a date into a
# date, and its hashtables answer .Keys with a probe named Keys.
function Get-Labels([string[]] $texts) {
    $labels = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($text in $texts) {
        $families = @([Text.Json.JsonDocument]::Parse($text).RootElement.EnumerateObject() | Where-Object Name -CEQ 'Labels')
        if ($families.Count -eq 0) { continue }
        foreach ($family in $families[0].Value.EnumerateObject()) {
            foreach ($probe in $family.Value.EnumerateObject()) {
                foreach ($label in $probe.Value.EnumerateArray()) {
                    $field = { param($name) $label.GetProperty($name).GetString() }
                    $key = "$($family.Name)/$($probe.Name) || $(& $field Identity) || $(& $field Sites) || $(& $field Rule)"
                    $names = @($label.GetProperty('Names').EnumerateArray() | ForEach-Object { $_.GetString() })
                    $labels[$key] = "$(& $field Race) $($names.Count) $($names -join [char]0x1F)"
                }
            }
        }
    }
    return $labels
}

$commit = git -C $root rev-parse --verify --quiet "$Base^{commit}"
if ($LASTEXITCODE -ne 0 -or -not $commit) { Stop-Check "-Base '$Base' names no commit." }

$baseTexts = [Collections.Generic.List[string]]::new()
$text = git -C $root show "${commit}:$folder/$record" 2>$null
if ($LASTEXITCODE -ne 0) { Stop-Check "$Base holds no $folder/$record." }
$baseTexts.Add($text -join "`n")
$listed = git -C $root ls-tree --name-only $commit -- "$folder/$state"
if ($LASTEXITCODE -ne 0) { Stop-Check "The tree of $Base cannot be listed." }
if ($listed) {
    $text = git -C $root show "${commit}:$folder/$state" 2>$null
    if ($LASTEXITCODE -ne 0) { Stop-Check "$Base lists $folder/$state, which cannot be read." }
    $baseTexts.Add($text -join "`n")
}

$treeTexts = [Collections.Generic.List[string]]::new()
$recordPath = Join-Path $root "$folder/$record"
if (-not (Test-Path -LiteralPath $recordPath)) { Stop-Check "The working tree holds no $folder/$record." }
$treeTexts.Add([IO.File]::ReadAllText($recordPath))
$statePath = Join-Path $root "$folder/$state"
if (Test-Path -LiteralPath $statePath) { $treeTexts.Add([IO.File]::ReadAllText($statePath)) }

$before = Get-Labels $baseTexts
$after = Get-Labels $treeTexts
$real = @($before.Keys | Where-Object { $before[$_].StartsWith('real ', [StringComparison]::Ordinal) })
$failures = foreach ($key in $before.Keys) {
    if (-not $after.ContainsKey($key)) {
        if ($before[$key].StartsWith('real ', [StringComparison]::Ordinal)) { "gone: $key" }
    }
    elseif (-not [string]::Equals($after[$key], $before[$key], [StringComparison]::Ordinal)) {
        "changed: $key, $($before[$key]) -> $($after[$key])"
    }
}
Write-Host "Real labels in $Base ($commit): $($real.Count), compared: $($real.Count)."
if ($real.Count -lt $realLabelsOfTheRecord) {
    Stop-Check "$Base holds $($real.Count) real labels, fewer than the record's $realLabelsOfTheRecord."
}
if ($failures) {
    $failures | ForEach-Object { Write-Host $_ }
    Stop-Check "$(@($failures).Count) label(s) of $Base are gone or changed."
}
Write-Host 'Every real label of the base is kept.'
exit 0
