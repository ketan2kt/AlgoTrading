# Additional to the entry-path impact review. No database, broker or network access.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [switch]$FinancialReview
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Test-StrategyPromotion($Review, [datetimeoffset]$Now, [switch]$EvaluatePerformance) {
    $markets = @('nifty','sensex')
    if ([string]::IsNullOrWhiteSpace($Review.reason) -or
        $Review.tests -isnot [array] -or $Review.tests.Count -eq 0) {
        throw 'Explain the change and identify its tests.'
    }
    foreach ($test in $Review.tests) {
        if ($test -notmatch '^tests/[a-z0-9._/-]+\.cs$' -or $test.Contains('..') -or
                !(Test-Path -LiteralPath $test -PathType Leaf)) { throw "Missing test: $test" }
    }
    if ($Review.kind -ceq 'engineering') {
        if ($Review.tradeDecisionsUnchanged -isnot [bool] -or !$Review.tradeDecisionsUnchanged) {
            throw 'Decision changes require a strategy review, not an engineering declaration.'
        }
        Write-Output 'Engineering only: review the stated invariants against the diff; no profitability claim.'
        return
    }
    if ($Review.kind -cne 'strategy') { throw 'Unknown review kind.' }
    if ($Review.affected -isnot [array] -or $Review.affected.Count -eq 0 -or
        @($Review.affected | Where-Object { $_ -cnotin $markets }).Count) {
        throw 'Specify affected indexes.'
    }
    function Require-Number($n) {
        if ($n -isnot [long] -and $n -isnot [int] -and $n -isnot [decimal] -and
            !($n -is [double] -and [double]::IsFinite($n))) { throw 'Expected a finite number.' }
        return [decimal]$n
    }
    function Require-Count($n) {
        if (($n -isnot [long] -and $n -isnot [int]) -or $n -lt 0) { throw 'Expected a nonnegative count.' }
    }
    function Write-Comparison([string]$label, [decimal]$before, [decimal]$after) {
        $format = [cultureinfo]::GetCultureInfo('en-IN')
        $change = ($after - $before).ToString('+#,##0.00;-#,##0.00;0.00', $format)
        Write-Output "${label}: previous $($before.ToString('N2',$format)), current $($after.ToString('N2',$format)), difference $change INR."
    }
    $ist = $Now.ToOffset([timespan]::FromMinutes(330))
    $today = [DateOnly]::FromDateTime($ist.DateTime)
    # Operational dates are optional context, independent of the historical evaluation.
    $dates = @()
    if ($Review.PSObject.Properties['observationSessions']) {
        $dates = $Review.observationSessions
        if ($dates -isnot [array]) { throw 'Expected an array of observation dates.' }
    }
    $previous = [DateOnly]::MinValue
    foreach ($stamp in $dates) {
        $day = [DateOnly]::ParseExact($stamp,'yyyy-MM-dd')
        if ($day -le $previous -or $day -gt $today -or
            ($day -eq $today -and $ist.TimeOfDay -lt [timespan]::FromMinutes(930))) {
            throw 'Incomplete, out-of-order or duplicate observation session.'
        }
        $previous = $day
    }
    # A technical release is not a finding of profitability. Financial analysis
    # stays available on demand and never fabricates results for missing data.
    if (!$EvaluatePerformance) {
        Write-Output "Technical strategy review passed for $($Review.affected -join ', '). Financial performance is not certified by CI."
        return
    }
    $unverified = foreach ($field in 'frozenBeforeHoldout','allSessionsAccountedFor','entryAndExitPricesVerified') {
        $property = $Review.PSObject.Properties[$field]
        if (!$property -or $property.Value -isnot [bool] -or !$property.Value) { $field }
    }
    if ($unverified) { throw "Unverified strategy evidence: $($unverified -join ', ')." }
    $floor = Require-Number $Review.minimumGain
    if ($floor -le 0 -or [string]::IsNullOrWhiteSpace($Review.evidence) -or
        [string]::IsNullOrWhiteSpace($Review.baseline) -or [string]::IsNullOrWhiteSpace($Review.stress)) {
        throw 'Provide a baseline, evidence reference, predeclared positive gain threshold and cost stress.'
    }
    foreach ($key in @('history','unseen')) {
        $sample = $Review.$key
        if ($sample -is [array] -or $null -eq $sample) { throw 'Missing evaluation.' }
        Require-Count $sample.sessionCount
        if ($sample.sessionCount -lt 1) { throw 'An empty sample cannot qualify.' }
        $first = [DateOnly]::ParseExact($sample.from,'yyyy-MM-dd')
        $last = [DateOnly]::ParseExact($sample.to,'yyyy-MM-dd')
        if ($first -gt $last -or $last -gt $today -or $sample.sessionCount -gt 1 + $last.DayNumber - $first.DayNumber -or
            ($key -eq 'unseen' -and $first -le $historyEnd)) { throw 'Invalid or overlapping evaluation windows.' }
        if ($key -eq 'history') { $historyEnd = $last }
        $totals = @{baseline=0d; candidate=0d; stressBaseline=0d; stressCandidate=0d}
        foreach ($market in $markets) {
            $r = $sample.$market
            foreach ($field in @('winnersMissed','winnersCut','lossesEnlarged','replacements','delayed','unpriced')) {
                Require-Count $r.$field
            }
            Write-Output "${key} ${market}: $($r.winnersMissed) winners missed (reported, not a veto)."
            if ($r.winnersCut -or $r.lossesEnlarged -or $r.unpriced) {
                throw "$market has an adverse or unpriced comparison."
            }
            foreach ($field in @('gross','cost','stressedCost','baseGross','baseCost','baseStressedCost',
                                    'drawdown','baseDrawdown','replacementNet','delayedNet')) {
                $null = Require-Number $r.$field
            }
            if ($r.cost -lt 0 -or $r.baseCost -lt 0 -or $r.stressedCost -lt $r.cost -or
                $r.baseStressedCost -lt $r.baseCost -or $r.drawdown -lt 0 -or $r.drawdown -gt $r.baseDrawdown) {
                throw "$market has invalid costs or worse drawdown."
            }
            $a = [decimal]$r.baseGross - [decimal]$r.baseCost
            $b = [decimal]$r.gross - [decimal]$r.cost
            $sa = [decimal]$r.baseGross - [decimal]$r.baseStressedCost
            $sb = [decimal]$r.gross - [decimal]$r.stressedCost
            Write-Comparison "$key $market after costs" $a $b
            Write-Comparison "$key $market stressed" $sa $sb
            if ($market -cin $Review.affected) {
                if ($b -le 0 -or $b -le $a -or $sb -le 0 -or $sb -le $sa -or
                    $r.cost -eq 0 -or $r.stressedCost -eq $r.cost) {
                    throw "$market failed absolute profit, incremental profit or higher-cost checks."
                }
            } elseif ($a -ne $b -or $sa -ne $sb) { throw "$market changed but was not declared." }
            $totals.baseline += $a
            $totals.candidate += $b
            $totals.stressBaseline += $sa
            $totals.stressCandidate += $sb
        }
        Write-Comparison "$key combined after costs" $totals.baseline $totals.candidate
        Write-Comparison "$key combined stressed" $totals.stressBaseline $totals.stressCandidate
        if ((Require-Number $sample.drawdown) -lt 0 -or $sample.drawdown -gt (Require-Number $sample.baseDrawdown) -or
            $totals.candidate -le 0 -or $totals.candidate - $totals.baseline -lt $floor -or
            $totals.stressCandidate -le 0 -or $totals.stressCandidate -le $totals.stressBaseline) {
            throw 'Combined net, stress, materiality or drawdown requirement failed.'
        }
    }
}
if ($MyInvocation.InvocationName -ne '.') {
    Test-StrategyPromotion (Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json) ([datetimeoffset]::UtcNow) -EvaluatePerformance:$FinancialReview
}
