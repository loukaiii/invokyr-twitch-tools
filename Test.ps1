param(
    [string] $UnityData = 'C:\Program Files\Unity\Hub\Editor\6000.3.14f1\Editor\Data',
    [string] $RuntimeFolder,
    [string] $Output = "$PSScriptRoot\dist"
)

$ErrorActionPreference = 'Stop'
$dotnet = "$UnityData\NetCoreRuntime\dotnet.exe"
$compiler = "$UnityData\DotNetSdkRoslyn\csc.dll"
if (!(Test-Path -LiteralPath $dotnet) -or !(Test-Path -LiteralPath $compiler)) {
    throw 'Set -UnityData to the Editor\Data folder containing NetCoreRuntime and DotNetSdkRoslyn.'
}
if (!$RuntimeFolder) {
    $RuntimeFolder = Get-ChildItem -LiteralPath "$UnityData\NetCoreRuntime\shared\Microsoft.NETCore.App" -Directory -Filter '6.*' |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (!$RuntimeFolder -or !(Test-Path -LiteralPath "$RuntimeFolder\System.Private.CoreLib.dll")) {
    throw 'Set -RuntimeFolder to a .NET 6 runtime directory.'
}

$refs = @('System.Private.CoreLib', 'netstandard', 'System.Runtime', 'System.Collections', 'System.Console',
    'System.Memory', 'System.Threading', 'System.Private.Uri', 'System.Net.WebSockets', 'System.Net.WebSockets.Client') |
    ForEach-Object { "/reference:$RuntimeFolder\$_.dll" }
$files = Get-ChildItem -LiteralPath "$PSScriptRoot\Source","$PSScriptRoot\Tests" -File -Filter '*.cs' |
    Sort-Object FullName | Select-Object -ExpandProperty FullName
$folder = (New-Item -ItemType Directory -Force -Path $Output).FullName
$dll = "$folder\TwitchTools.Tests.dll"
& $dotnet $compiler /nologo /langversion:9 /nostdlib+ /warnaserror /target:exe "/out:$dll" @refs @files
if ($LASTEXITCODE) { throw 'Test build failed.' }
$config = '{"runtimeOptions":{"tfm":"net6.0","framework":{"name":"Microsoft.NETCore.App","version":"6.0.0"}}}'
Set-Content -LiteralPath "$folder\TwitchTools.Tests.runtimeconfig.json" -Value $config -Encoding ascii
& $dotnet $dll
if ($LASTEXITCODE) { throw 'Tests failed.' }
