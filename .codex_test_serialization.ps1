$ErrorActionPreference='Stop'
# Build first
& "$PSScriptRoot\.codex_build.ps1"
if($LASTEXITCODE -ne 0){ exit $LASTEXITCODE }
# Run only tests tagged 'serialization'
$runner = "E:\Entitas-main\Entitas-main\Tests\Tests\bin\Debug\Tests.exe"
if(-not (Test-Path $runner)) { Write-Host "Runner not found: $runner"; exit 3 }
& $runner serialization
exit $LASTEXITCODE
