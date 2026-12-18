[CmdletBinding(DefaultParameterSetName = 'Changes')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Changes')]
    [string]$Base,
    [Parameter(Mandatory, ParameterSetName = 'Changes')]
    [string]$Head,
    [Parameter(Mandatory, ParameterSetName = 'Receipt')]
    [string]$ReviewOnly,
    [Parameter(ParameterSetName = 'Changes')]
    [switch]$WorkingTree
)

$ErrorActionPreference = 'Stop'
if ($ReviewOnly) {
    $reviews = @($ReviewOnly)
} else {
    if ($WorkingTree) {
        if ($Head -ne 'HEAD' -or $env:GITHUB_ACTIONS -eq 'true') {
            throw 'Local working-tree checks require -Head HEAD outside CI.'
        }
        $changed = @(& git diff --name-only $Base)
        if ($LASTEXITCODE -ne 0) { throw 'Could not inspect local changes.' }
        $changed += @(& git ls-files --others --exclude-standard)
    } else {
        $changed = @(& git diff --name-only $Base $Head)
    }
    if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the proposed changes.' }
    $entryCode = @($changed | Where-Object {
        $_ -match '^src/TradingSystem\.Application/(Strategies|Execution)/' -or
        $_ -match '^src/TradingSystem\.Infrastructure/Execution/(AutomatedPaperTradingService|MultiMarketPaperTradingService|HeroZeroPaperTradingService|IntradayExpansionPairService)\.cs$'
    })
    if ($entryCode.Count -eq 0) {
        Write-Output 'Entry-path review: no entry-decision modules changed.'
        return
    }
    $reviews = @($changed | Where-Object { $_ -match '^docs/entry-path-reviews/[a-z0-9-]+\.json$' })
    if ($reviews.Count -eq 0) {
        throw "Entry-decision code changed ($($entryCode -join ', ')), but no new docs/entry-path-reviews/*.json was committed. Run check-entry-path-impact.ps1 with -ReviewId and include the generated review."
    }
}

foreach ($path in $reviews) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Review file missing: $path" }
    $review = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($review.source -ne 'read-only diagnostics' -or
        $review.market -notin @('nifty', 'sensex', 'bank-nifty') -or
        @($review.removeStrategies).Count -eq 0 -or
        @($review.strategyBreakdown).Count -eq 0 -or
        [string]::IsNullOrWhiteSpace($review.limitation)) {
        throw "Incomplete entry-path evidence in $path."
    }
    $from = [DateOnly]::ParseExact($review.from, 'yyyy-MM-dd')
    $to = [DateOnly]::ParseExact($review.to, 'yyyy-MM-dd')
    if ($to.DayNumber -lt $from.DayNumber -or $to.DayNumber - $from.DayNumber -gt 30) {
        throw "Invalid review window in $path."
    }
    # Zero retained is valid for a full replacement. Missing counts are not zero.
    foreach ($field in 'historicalRegularEntries', 'historicallyRemoved', 'historicallyRetained') {
        if ($review.$field -isnot [int] -and $review.$field -isnot [long]) {
            throw "Missing or invalid count '$field' in $path."
        }
    }
    $total = [int]$review.historicalRegularEntries
    $removed = [int]$review.historicallyRemoved
    $retained = [int]$review.historicallyRetained
    $breakdownCount = 0
    $breakdownRemoved = 0
    foreach ($group in @($review.strategyBreakdown)) {
        if (($group.count -isnot [int] -and $group.count -isnot [long]) -or
            [int]$group.count -le 0 -or $group.removed -isnot [bool] -or
            [string]::IsNullOrWhiteSpace($group.strategy)) {
            throw "Invalid strategy breakdown in $path."
        }
        $matchesRemoval = @($review.removeStrategies | Where-Object {
            $group.strategy -like $_
        }).Count -gt 0
        if ($matchesRemoval -ne [bool]$group.removed) {
            throw "Removal classification does not match the patterns in $path."
        }
        $breakdownCount += [int]$group.count
        if ($matchesRemoval) { $breakdownRemoved += [int]$group.count }
    }
    if ($total -le 0 -or $removed -lt 0 -or $retained -lt 0 -or
        $total -ne $removed + $retained -or $total -ne $breakdownCount -or
        $removed -ne $breakdownRemoved) {
        throw "Entry-path review failed in ${path}: missing baseline or inconsistent regular entry counts."
    }
    if ($retained -eq 0) {
        Write-Output "Full replacement for $($review.market): all $total observed regular entries used displaced paths."
    }
    Write-Output "Entry-path review passed: $path ($($review.market): $retained/$total regular entries historically retained)."
}

# Keep the historical path check mandatory even for engineering-only changes.
if (-not $ReviewOnly) {
    $qualifications = @($changed | Where-Object { $_ -match '^docs/strategy-reviews/[a-z0-9-]+\.json$' })
    if ($qualifications.Count -ne 1) {
        throw 'Submit one decision-impact review in docs/strategy-reviews for the entire proposed change. See docs/strategy-review.md.'
    }
    $decision = Get-Content -LiteralPath $qualifications[0] -Raw | ConvertFrom-Json
    if ($decision.kind -ceq 'market-retirement') {
        if (($reviews.Count -ne 2) -or
            $reviews -cnotcontains 'docs/entry-path-reviews/retire-bank-nifty-20261215.json' -or
            $reviews -cnotcontains 'docs/entry-path-reviews/retire-bank-sensex-20261215.json') {
            throw 'Retirement requires both remaining market reviews.'
        }
        & "$PSScriptRoot/verify-market-retirement.ps1" -Review $decision -Base $Base -Head $Head -WorkingTree:$WorkingTree
    } else {
        & "$PSScriptRoot/verify-strategy-promotion.ps1" -Path $qualifications[0]
    }
}
