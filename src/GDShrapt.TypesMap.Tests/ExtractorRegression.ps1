#requires -Version 7.0
# Run with the .NET 10 SDK and a Godot 4.8 .NET console executable.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Editor,
    [Parameter(Mandatory)][string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$Editor = (Resolve-Path -LiteralPath $Editor).Path
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Use a fresh output directory.' }
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$src = Split-Path $PSScriptRoot
$project = Join-Path $out 'GDShrapt.TypesMap.Extractor'
$library = Join-Path $out 'GDShrapt.TypesMap'
foreach ($name in 'GDShrapt.TypesMap', 'GDShrapt.TypesMap.Extractor') {
    $target = New-Item -ItemType Directory -Path (Join-Path $out $name)
    Get-ChildItem (Join-Path $src $name) -Force |
        Where-Object Name -NotIn 'bin','obj','.godot' |
        Copy-Item -Destination $target.FullName -Recurse
    # Retarget only the scratch projects, leaving extraction logic untouched.
    $file = Join-Path $target.FullName "$name.csproj"
    $xml = (Get-Content $file -Raw).Replace('net8.0','net10.0')
    $xml = $xml.Replace('Godot.NET.Sdk/4.6.1','Godot.NET.Sdk/4.8.0')
    $xml.Replace('Version="4.6.1"','Version="4.8.0"') | Set-Content $file -NoNewline
}
$dump = New-Item -ItemType Directory -Path (Join-Path $out 'api-dump')
Push-Location $dump.FullName
try {
    & $Editor --headless --dump-extension-api-with-docs *> "$out/dump.log"
    if ($LASTEXITCODE -ne 0 -or !(Test-Path extension_api.json)) { throw 'API dump failed.' }
    Copy-Item -LiteralPath extension_api.json -Destination $project
} finally {
    Pop-Location
}
Push-Location $project
try {
    dotnet build -p:GeneratePackageOnBuild=false -v:q *> "$out/build.log"
    if ($LASTEXITCODE -ne 0) { throw 'Extractor build failed.' }
    $manifest = Join-Path $library 'Files/AssemblyData.json'
    $before = (Get-FileHash $manifest).Hash
    & $Editor --headless --path $project --quit-after 2 *> "$out/extract.log"
    if ($LASTEXITCODE -ne 0) { throw "Editor exit $LASTEXITCODE" }
    if ((Get-FileHash $manifest).Hash -eq $before) { throw 'Stale manifest.' }
    if (!(Select-String "$out/extract.log" -Pattern '^Godot version: 4\.8-stable')) {
        throw 'Expected a Godot 4.8 stable extraction.'
    }
    $errors = @(Select-String "$out/extract.log" -Pattern '^(ERROR|SCRIPT ERROR):')
    if ($errors.Count) { throw "$($errors.Count) engine errors. See $out/extract.log" }
} finally {
    Pop-Location
}
