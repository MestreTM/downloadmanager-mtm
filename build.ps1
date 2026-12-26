# Compila, junta tudo em dist\app e gera dist\MDM-Setup-<versão>.exe
param([switch]$SkipInstaller, [string]$Version)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot; $app = "$root\dist\app"
# A versão mora só em Directory.Build.props.
if (-not $Version) { $Version = "$(([xml](Get-Content "$root\Directory.Build.props" -Raw)).Project.PropertyGroup.Version)".Trim() }
if (Test-Path $app) { Remove-Item $app -Recurse -Force }
$common = '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:PublishReadyToRun=true', '-p:DebugType=none', "-p:Version=$Version", '-o', $app, '-v', 'q', '--nologo'
# A ponte primeiro: os arquivos do WPF publicados com o aplicativo devem prevalecer.
foreach ($p in 'MDM.Host', 'MDM.App') { dotnet publish "$root\src\$p" @common; if ($LASTEXITCODE) { throw "Falha ao publicar $p" } }
Copy-Item "$root\extension" "$app\extension" -Recurse
if ($SkipInstaller) { return }

$inno = "$root\tools\innosetup"
if (-not (Test-Path "$inno\tools\ISCC.exe")) {
    $zip = "$env:TEMP\innosetup-$([guid]::NewGuid()).zip"
    Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/tools.innosetup/7.1.1/tools.innosetup.7.1.1.nupkg' -OutFile $zip
    Expand-Archive $zip $inno; Remove-Item $zip
}
$sig = Get-AuthenticodeSignature "$inno\tools\ISCC.exe"
if ($sig.Status -ne 'Valid') { throw "ISCC.exe sem assinatura válida: $($sig.Status)" }
& "$inno\tools\ISCC.exe" /Qp "/DAppVersion=$Version" "$root\installer\mdm.iss"
if ($LASTEXITCODE) { throw 'Falha ao gerar o instalador' }
Get-Item "$root\dist\MDM-Setup-$Version.exe"
