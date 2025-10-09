$ErrorActionPreference='Stop'
function Find-MSBuild {
  $candidates = @(
    (Get-Command msbuild.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Path),
    'C:\\Program Files\\Microsoft Visual Studio\\2022\\Community\\MSBuild\\Current\\Bin\\MSBuild.exe',
    'C:\\Program Files\\Microsoft Visual Studio\\2022\\Professional\\MSBuild\\Current\\Bin\\MSBuild.exe',
    'C:\\Program Files\\Microsoft Visual Studio\\2022\\Enterprise\\MSBuild\\Current\\Bin\\MSBuild.exe',
    'C:\\Program Files (x86)\\Microsoft Visual Studio\\2019\\BuildTools\\MSBuild\\Current\\Bin\\MSBuild.exe',
    'C:\\Program Files (x86)\\Microsoft Visual Studio\\2019\\Community\\MSBuild\\Current\\Bin\\MSBuild.exe',
    'C:\\Windows\\Microsoft.NET\\Framework\\v4.0.30319\\MSBuild.exe',
    'C:\\Windows\\Microsoft.NET\\Framework64\\v4.0.30319\\MSBuild.exe'
  ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
  if(-not $candidates){
    $vswhere='C:\\Program Files (x86)\\Microsoft Visual Studio\\Installer\\vswhere.exe'
    if(Test-Path $vswhere){
      $msbPath = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\MSBuild.exe | Select-Object -First 1
      if($msbPath){ return $msbPath }
    }
  }
  return $candidates
}
$msbPath = Find-MSBuild
if(-not $msbPath){ Write-Host 'MSBuild not found'; exit 2 }
Write-Host ("Using MSBuild: {0}" -f $msbPath)
& $msbPath 'E:\Entitas-main\Entitas-main\Entitas.sln' /m /t:Rebuild /p:Configuration=Debug /verbosity:minimal
exit $LASTEXITCODE
