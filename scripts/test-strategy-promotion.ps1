$ErrorActionPreference='Stop'
. "$PSScriptRoot/verify-strategy-promotion.ps1" -Path 'fixture'
$asOf=[datetimeoffset]'2027-01-04T14:00:00+05:30'
function Example {
    $r = @{kind="strategy"; reason="Test fixture"; tests=@("tests/TradingSystem.UnitTests/DailyStrategyReviewTests.cs")
        observationSessions=@('2026-12-16','2026-12-17')
        affected=@('nifty','sensex'); minimumGain=150
        allSessionsAccountedFor=$true; frozenBeforeHoldout=$true; entryAndExitPricesVerified=$true
        stress='Synthetic higher costs'; baseline='Synthetic control'; evidence='Unit test only'}
    foreach ($window in @('history','unseen')) {
        $year = if($window -eq 'history'){2024}else{2025}
        $s = @{from="$year-01-01"; to="$year-12-31"; sessionCount=200; drawdown=300; baseDrawdown=400}
        foreach ($m in @('nifty','sensex')) {
            $s[$m] = @{baseGross=200; gross=300; cost=40; baseCost=40; stressedCost=60; baseStressedCost=60
                winnersMissed=0; winnersCut=0; lossesEnlarged=0; delayed=0; replacements=0; unpriced=0
                replacementNet=0; delayedNet=0; drawdown=120; baseDrawdown=145}
        }
        $r[$window]=$s
    }
    $r | ConvertTo-Json -Depth 8 | ConvertFrom-Json
}
function Reject([scriptblock]$edit) {
    $v=Example
    & $edit $v
    try { Test-StrategyPromotion $v $asOf -EvaluatePerformance | Out-Null }
    catch {return}
    throw "Incorrectly accepted fixture: $edit"
}
function Reject-Technical([scriptblock]$edit) {
    $v=Example
    & $edit $v
    try { Test-StrategyPromotion $v $asOf | Out-Null }
    catch {return}
    throw "Incorrectly accepted a malformed release: $edit"
}
$technical = Example
$technical.PSObject.Properties.Remove('history')
$technical.PSObject.Properties.Remove('unseen')
$technical.entryAndExitPricesVerified = $false
$technical.allSessionsAccountedFor = $false
$summary = Test-StrategyPromotion $technical $asOf
if ($summary -notmatch 'Financial performance is not certified') {
    throw 'A technical pass must not imply financial validation.'
}
Reject-Technical {param($v) $v.reason=''}
Reject-Technical {param($v) $v.tests=@()}
Reject-Technical {param($v) $v.tests=@('tests/MissingReleaseTest.cs')}
Reject-Technical {param($v) $v.affected=@('unknown')}
Reject-Technical {param($v) $v.observationSessions[1]='2027-01-04'}
Reject-Technical {param($v) $v.kind='engineering'; $v | Add-Member tradeDecisionsUnchanged $false}
Test-StrategyPromotion (Example) $asOf -EvaluatePerformance | Out-Null
$v=Example
$v.observationSessions=@('2026-12-16')
$v.history.sensex.winnersMissed=5
$v.unseen.nifty.winnersMissed=1
$report=Test-StrategyPromotion $v $asOf -EvaluatePerformance
if (!($report -match 'history sensex: 5 winners missed') -or !($report -match 'unseen nifty: 1 winners missed')) {
    throw 'Missed winners must remain visible.'
}
if ($report -notcontains 'history nifty after costs: previous 160.00, current 260.00, difference +100.00 INR.' -or
    $report -notcontains 'unseen combined stressed: previous 280.00, current 480.00, difference +200.00 INR.') {
    throw 'Show previous, current and net difference together.'
}
$v.observationSessions=@()
Test-StrategyPromotion $v $asOf -EvaluatePerformance | Out-Null
$v.PSObject.Properties.Remove('observationSessions')
Test-StrategyPromotion $v $asOf -EvaluatePerformance | Out-Null
Reject {param($v) $v.observationSessions[1]=$v.observationSessions[0]}
Reject {param($v) $v.observationSessions[1]='2027-01-04'}
Reject {param($v) $v.observationSessions='2026-12-16'}
Reject {param($v) $v.frozenBeforeHoldout=$false}
Reject {param($v) $v.PSObject.Properties.Remove('frozenBeforeHoldout')}
Reject {param($v) $v.allSessionsAccountedFor=$false}
Reject {param($v) $v.entryAndExitPricesVerified=$false}
Reject {param($v) $v.unseen.from=$v.history.to}
Reject {param($v) $v.unseen.nifty.gross=-1; $v.unseen.nifty.baseGross=-100}
Reject {param($v) $v.history.sensex.unpriced=1}
Reject {param($v) $v.unseen.nifty.winnersMissed=-1}
Reject {param($v) $v.unseen.nifty.winnersCut=1}
Reject {param($v) $v.unseen.nifty.stressedCost=301}
Reject {param($v) $v.affected=@('bank-nifty')}
Reject {param($v) $v.kind='market-retirement'}
Reject {param($v) $v.history.drawdown=450}
Reject {param($v) $v.unseen.sensex.lossesEnlarged=1}
Reject {param($v) $v.minimumGain=501}
Reject {param($v) $v.unseen.nifty.cost=$null}
Write-Output 'Tests passed: technical release requirements and independent optional financial review.'

# Verify the actual receipt parser used in the CI job. Only an explicit,
# reconciled zero is a full replacement; an absent baseline still fails.
function Test-EntryReceipt([scriptblock]$edit, [bool]$accept) {
    $receipt = @{
        source = 'read-only diagnostics'; market = 'sensex'; limitation = 'Synthetic test fixture'
        from = '2026-12-16'; to = '2026-12-17'; removeStrategies = @('Old *')
        historicalRegularEntries = 14; historicallyRemoved = 14; historicallyRetained = 0
        strategyBreakdown = @(
            @{strategy = 'Old call'; count = 9; removed = $true}
            @{strategy = 'Old put'; count = 5; removed = $true}
        )
    }
    & $edit $receipt
    $file = New-TemporaryFile
    try {
        $receipt | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file.FullName -Encoding utf8
        try {
            $result = & "$PSScriptRoot/verify-entry-path-review.ps1" -ReviewOnly $file.FullName
        } catch {
            if ($accept) { throw }
            return
        }
        if (!$accept) { throw "Invalid entry receipt accepted: $edit" }
        if (($receipt.historicallyRetained -eq 0) -ne [bool]($result -match 'Full replacement')) {
            throw 'The entry review must distinguish full and partial replacements.'
        }
    } finally {
        Remove-Item -LiteralPath $file.FullName
    }
}
Test-EntryReceipt {} $true
Test-EntryReceipt {
    param($r)
    $r.removeStrategies = @('Old call')
    $r.strategyBreakdown[1].removed = $false
    $r.historicallyRemoved = 9
    $r.historicallyRetained = 5
} $true
Test-EntryReceipt {param($r) $r.Remove('historicallyRetained')} $false
Test-EntryReceipt {param($r) $r.historicallyRetained = -1} $false
Test-EntryReceipt {param($r) $r.historicallyRemoved = 13} $false
Test-EntryReceipt {param($r) $r.historicalRegularEntries = 0; $r.historicallyRemoved = 0} $false
Test-EntryReceipt {param($r) $r.strategyBreakdown[0].removed = $false} $false
Write-Output 'Entry-path validation passed: full replacement, partial retention and invalid receipts.'
