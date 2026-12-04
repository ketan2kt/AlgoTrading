[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d{4}-\d{2}-\d{2}$')][string]$Date,
    [ValidateSet('Groww','Upstox','Observed')][string]$Source='Groww',
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$target=[IO.Path]::GetFullPath($Output)
if(Test-Path -LiteralPath $target){throw 'Refusing to overwrite an existing export.'}
$build=Join-Path $root 'tools/ReplayInputExport/bin/Release/net10.0'
foreach($name in @('ReplayInputExport.dll','ReplayInputExport.deps.json','ReplayInputExport.runtimeconfig.json')){
    if(!(Test-Path -LiteralPath (Join-Path $build $name))){throw 'Build tools/ReplayInputExport in Release first.'}
}
$remoteRoot='https://sarthitradingweb5amvyarepxaci.scm.azurewebsites.net'
$leaf='readonly-replay-'+[guid]::NewGuid().ToString('N')
$remote='/home/data/'+$leaf
$uploaded=@();$token=$null;$headers=$null
try{
    $token=((az account get-access-token --resource https://management.azure.com/ --query accessToken -o tsv --only-show-errors)-join '').Trim()
    if($LASTEXITCODE -ne 0 -or !$token){throw 'Existing Azure authentication unavailable.'}
    $headers=@{Authorization="Bearer $token"}
    $init=Invoke-RestMethod "$remoteRoot/api/command" -Method Post -Headers $headers -ContentType 'application/json' -Body (@{command="mkdir $remote";dir='/home/data'}|ConvertTo-Json -Compress) -TimeoutSec 25
    if($init.ExitCode -ne 0){throw 'Cannot create isolated read-only export directory.'}
    foreach($file in Get-ChildItem -LiteralPath $build -File|Where-Object{$_.Extension -eq '.dll' -or $_.Name -like '*.deps.json' -or $_.Name -like '*.runtimeconfig.json'}){
        $uri="$remoteRoot/api/vfs/data/$leaf/$($file.Name)"
        Invoke-WebRequest $uri -Method Put -Headers ($headers+@{'If-None-Match'='*'}) -InFile $file.FullName -ContentType 'application/octet-stream' -TimeoutSec 30|Out-Null
        $uploaded+=$uri
    }
    $outputUri="$remoteRoot/api/vfs/data/$leaf/inputs.json";$uploaded+=$outputUri
    $result=Invoke-RestMethod "$remoteRoot/api/command" -Method Post -Headers $headers -ContentType 'application/json' -Body (@{command="dotnet $remote/ReplayInputExport.dll $Date $Source $remote/inputs.json";dir='/home/site/wwwroot'}|ConvertTo-Json -Compress) -TimeoutSec 100
    $result.Output
    if($result.ExitCode -ne 0){
        # Exporter stderr deliberately contains only exception types/SQLSTATE,
        # never connection/configuration values. Retain that useful diagnosis.
        $safe=[regex]::Match([string]$result.Error,'Replay input export failed: [A-Za-z]+ / [A-Za-z]*(?: / [0-9A-Z]+)?')
        throw "Read-only export failed: $($safe.Value). No production settings or orders changed."
    }
    Invoke-WebRequest $outputUri -Headers $headers -OutFile $target -TimeoutSec 45|Out-Null
}finally{
    foreach($uri in $uploaded){
        try{Invoke-WebRequest $uri -Method Delete -Headers ($headers+@{'If-Match'='*'}) -TimeoutSec 15|Out-Null}
        catch{if($_.Exception.Response.StatusCode.value__ -ne 404){Write-Warning "Isolated export cleanup needs retry: $uri"}}
    }
    $token=$null;$headers=$null
}
