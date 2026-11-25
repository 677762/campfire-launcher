param([switch]$Check, [switch]$Publish, [switch]$InstallCheck, [switch]$FabricCheck, [switch]$ModernCheck)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $root '.tools/cli'
$env:NUGET_PACKAGES = Join-Path $root '.tools/nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $root '.tools/nuget-http'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:TEMP = $env:TMP = Join-Path $root '.tools/tmp'
[IO.Directory]::CreateDirectory($env:TEMP) | Out-Null
$env:CAMPFIRE_DATA = Join-Path $root 'Data'
$dotnet = Join-Path $root '.tools/dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }
Push-Location -LiteralPath $root
try {
    if ($Check -or $InstallCheck -or $FabricCheck -or $ModernCheck) {
        $checkArgs = @()
        if ($InstallCheck -or $FabricCheck -or $ModernCheck) { $checkArgs += '--install' }
        if ($FabricCheck) { $checkArgs += '--fabric' }
        if ($ModernCheck) { $checkArgs += '--modern' }
        & $dotnet run --project 'Launcher.Checks/Launcher.Checks.csproj' -- @checkArgs
    } elseif ($Publish) {
        & $dotnet publish 'Launcher.App/Launcher.App.csproj' -c Release -r win-x64 --self-contained -o (Join-Path $root 'Release')
        if (!$LASTEXITCODE) { [IO.File]::WriteAllText((Join-Path $root 'Release/portable-root.txt'), '../Data') }
    } else {
        & $dotnet build 'Launcher.App/Launcher.App.csproj'
    }
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
} finally { Pop-Location }
