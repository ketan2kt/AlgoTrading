# Check the approved retirement only. No production credentials in CI.
[CmdletBinding()]
param([object]$Review, [string]$Base, [string]$Head, [switch]$WorkingTree)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Test-RetirementEvidence($r, [datetimeoffset]$now) {
    if ($r.kind -cne 'market-retirement' -or $r.market -cne 'bank-nifty' -or
        $r.remaining -isnot [array] -or ($r.remaining -join ',') -cne 'nifty,sensex' -or
        [string]::IsNullOrWhiteSpace($r.reason)) { throw 'Invalid retirement scope.' }
    if ($r.exposure.source -cne 'production ledger and filled paper order reconciliation') {
        throw 'Missing production reconciliation.'
    }
    $checked = [datetimeoffset]$r.exposure.checkedUtc
    if ($checked -gt $now -or $checked -lt [datetimeoffset]'2026-12-15T17:43:00Z' -or
        $now -ge [datetimeoffset]'2026-12-16T09:00:00+05:30') {
        throw 'Recheck exposure before another session.'
    }
    foreach ($field in 'openLive','openPaper','pending') {
        $n = $r.exposure.$field
        if (($n -isnot [long] -and $n -isnot [int]) -or $n -ne 0) { throw "Outstanding or unknown $field." }
    }
    foreach ($provider in 'groww','upstox') {
        if ($r.feeds.$provider -isnot [array] -or $r.feeds.$provider.Count -ne 0) {
            throw "Retired subscriptions remain on $provider."
        }
    }
    foreach ($test in @(
        'tests/TradingSystem.ContractTests/RetiredMarketTests.cs',
        'tests/TradingSystem.ContractTests/GrowwReadOnlyContractTests.cs',
        'tests/TradingSystem.ContractTests/UpstoxIndexStreamingTests.cs',
        'tests/TradingSystem.IntegrationTests/FeedIndependentLiveEntryTests.cs',
        'tests/TradingSystem.IntegrationTests/FastPositionProtectionTests.cs',
        'tests/TradingSystem.IntegrationTests/SwingAutomationPersistenceTests.cs',
        'tests/TradingSystem.UnitTests/PaperPnlSummaryCalculatorTests.cs'
    )) {
        if ($r.tests -cnotcontains $test -or !(Test-Path -LiteralPath $test -PathType Leaf)) {
            throw "Missing retirement regression: $test"
        }
    }
}

function Test-RetirementScope($parent, $tree) {
    if ($parent -cne '7cb01e9af8909f51426356a0370f1fc705f31858') { throw 'Unreviewed base.' }
    # Bind to the exact reviewed code, tests, UI and tooling, not a self-declared classification.
    $approved = @{
        'src' = 'd43a6f91f51086806cdb708f2e6105b071c4ea64'
        'tests' = '2285537f3377f38fa83f873149bc0ec0ab3064c6'
        'tools' = 'b374a70063bd29258b3bdf6970c9d4d69426411b'
        'trading-system-web' = '0fc84d8ccfb9a7811e37b55b88ade42cc76436c3'
    }
    foreach ($key in $approved.Keys) {
        $id = git rev-parse --verify "${tree}:$key"
        if ($LASTEXITCODE -or $id -cne $approved[$key]) { throw "Unreviewed changes under $key." }
    }
    $other = git diff --name-only $parent $tree
    if ($LASTEXITCODE) { throw 'Could not validate retirement delta.' }
    foreach ($path in $other) {
        if ($path -cnotmatch '^(src|tests|tools|trading-system-web|docs)/' -and
            $path -cnotmatch '^scripts/(check-entry-path-impact|tasks|verify-entry-path-review|(verify|test)-(strategy-promotion|market-retirement))\.ps1$') {
            throw "Unexpected retirement edit: $path"
        }
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Test-RetirementEvidence $Review ([datetimeoffset]::UtcNow)
    $parent = git rev-parse --verify $Base
    if ($LASTEXITCODE) { throw 'Missing retirement base.' }
    if ($WorkingTree) {
        git diff --quiet
        if ($LASTEXITCODE -or @(git ls-files --others --exclude-standard).Count) {
            throw 'Stage the entire retirement for local verification.'
        }
        $tree = git write-tree
    } else {
        $tree = git rev-parse --verify "$Head^{tree}"
    }
    if ($LASTEXITCODE) { throw 'Missing retirement tree.' }
    Test-RetirementScope $parent $tree
    Write-Output 'Retirement evidence accepted for this exact two-index revision. CI regression tests still required.'
}
