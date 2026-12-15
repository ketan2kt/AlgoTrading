$ErrorActionPreference='Stop'
. "$PSScriptRoot/verify-strategy-promotion.ps1" -Path 'fixture'
$asOf=[datetimeoffset]'2027-01-04T14:00:00+05:30'
function Example {
    $r = @{kind="strategy"; reason="Test fixture"; tests=@("tests/TradingSystem.UnitTests/DailyStrategyReviewTests.cs")
        observationSessions=@(16,17,18,21,22,23,24,28,29,30 | ForEach-Object {"2026-12-$_"})
        affected=@('nifty','sensex'); minimumGain=150
        observationComplete=$true; allSessionsAccountedFor=$true; frozenBeforeHoldout=$true; entryAndExitPricesVerified=$true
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
    try { Test-StrategyPromotion $v $asOf | Out-Null }
    catch {return}
    throw "Incorrectly accepted fixture: $edit"
}
Test-StrategyPromotion (Example) $asOf | Out-Null
Reject {param($v) $v.observationSessions=$v.observationSessions[0..8]}
Reject {param($v) $v.observationSessions[4]=$v.observationSessions[3]}
Reject {param($v) $v.observationSessions[9]='2027-01-04'}
Reject {param($v) $v.unseen.from=$v.history.to}
Reject {param($v) $v.unseen.nifty.gross=-1; $v.unseen.nifty.baseGross=-100}
Reject {param($v) $v.history.sensex.unpriced=1}
Reject {param($v) $v.unseen.nifty.winnersMissed=1}
Reject {param($v) $v.unseen.nifty.stressedCost=301}
Reject {param($v) $v.affected=@('bank-nifty')}
Reject {param($v) $v.kind='market-retirement'}
Reject {param($v) $v.history.drawdown=450}
Reject {param($v) $v.unseen.sensex.lossesEnlarged=1}
Reject {param($v) $v.minimumGain=501}
Reject {param($v) $v.unseen.nifty.cost=$null}
Write-Output 'Strategy validation: positive control and 14 rejection cases passed.'
