param([string[]] $Destination = @("$PSScriptRoot\..\invokyr-gamemasters-toybox"))

$ErrorActionPreference = 'Stop'
foreach ($repo in $Destination) {
    $root = (Resolve-Path -LiteralPath $repo).Path
    foreach ($part in 'Source', 'Tests') {
        $folder = (New-Item -ItemType Directory -Force -Path "$root\TwitchTools\$part").FullName
        $filter = if ($part -eq 'Source') { '*.cs' } else { 'ProtocolTests.cs' }
        Get-ChildItem -LiteralPath "$PSScriptRoot\$part" -File -Filter $filter |
            Copy-Item -Destination $folder
    }
    Write-Output "Updated $root\TwitchTools"
}
