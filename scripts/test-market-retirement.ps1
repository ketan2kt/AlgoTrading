$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/verify-market-retirement.ps1"
$raw = Get-Content -Raw -LiteralPath 'docs/strategy-reviews/retire-market-20261215.json'
$when = [datetimeoffset]'2026-12-15T18:00:00Z'
Test-RetirementEvidence ($raw | ConvertFrom-Json) $when
function Reject-Retirement([scriptblock]$edit) {
    $value = $raw | ConvertFrom-Json
    & $edit $value
    try { Test-RetirementEvidence $value $when } catch { return }
    throw "Accepted invalid retirement: $edit"
}
Reject-Retirement { param($v) $v.exposure.openLive=1 }
Reject-Retirement { param($v) $v.exposure.openPaper=1 }
Reject-Retirement { param($v) $v.exposure.pending=$null }
Reject-Retirement { param($v) $v.feeds.upstox=@('NIFTY BANK') }
Reject-Retirement { param($v) $v.feeds.groww=@('BANKNIFTY') }
Reject-Retirement { param($v) $v.tests=@() }
Reject-Retirement { param($v) $v.market='nifty' }
Reject-Retirement { param($v) $v.kind='strategy' }
Reject-Retirement { param($v) $v.exposure.checkedUtc='2026-12-14T17:43:00Z' }
try { Test-RetirementEvidence ($raw | ConvertFrom-Json) ($when.AddDays(1)); throw 'Accepted expired receipt.' }
catch { if ($_.Exception.Message -notlike 'Recheck exposure*') { throw } }
$before = '7cb01e9af8909f51426356a0370f1fc705f31858'
try { Test-RetirementScope $before $before; throw 'Accepted a different tree.' }
catch { if ($_.Exception.Message -notlike 'Unreviewed changes under*') { throw } }
Write-Output 'Retirement: positive control and 11 rejection cases passed.'
