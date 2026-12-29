param([Parameter(Mandatory=$true)][string]$PlatformDirectory)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$source = Join-Path $root 'tools\OneC\DevRefreshDomainExtension'
$output = Join-Path $root 'dist\DevRefreshDomain.cfe'
$ibcmd = Join-Path $PlatformDirectory 'ibcmd.exe'
$work = Join-Path $root ('.tools\cfe-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
New-Item -ItemType Directory -Path (Split-Path $output) -Force | Out-Null
$database = @("--db-path=$work\file", "--data=$work\data")
try {
    & $ibcmd infobase create @database --force
    if ($LASTEXITCODE) { throw 'Cannot create temporary infobase' }
    & $ibcmd extension create @database --name=DevRefreshDomain --name-prefix=DR_ --purpose=add-on
    if ($LASTEXITCODE) { throw 'Cannot create extension' }
    & $ibcmd config import @database --extension=DevRefreshDomain $source
    if ($LASTEXITCODE) { throw 'Cannot import extension' }
    & $ibcmd config save @database --extension=DevRefreshDomain "$work\DevRefreshDomain.cfe"
    if ($LASTEXITCODE) { throw 'Cannot build extension' }
    Copy-Item -LiteralPath "$work\DevRefreshDomain.cfe" -Destination $output -Force
    Write-Output $output
}
finally {
    $resolved = (Resolve-Path -LiteralPath $work).Path
    if ((Split-Path $resolved) -ne (Join-Path $root '.tools') -or (Split-Path $resolved -Leaf) -notmatch '^cfe-[a-f0-9]{32}$') {
        throw 'Unexpected build cleanup path'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
