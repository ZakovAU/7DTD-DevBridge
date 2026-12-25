# Builds everything and creates the zip for a release in the folder "release".
# Needs the HarmonyX fork (branch hot-reload-7dtd) next to this folder, see docs/harmony.md
$ErrorActionPreference = 'Stop'
$harmony = Join-Path $PSScriptRoot '..\HarmonyX' | Resolve-Path
$version = ([xml](Get-Content "$PSScriptRoot\ModInfo.xml")).xml.Version.value

dotnet build "$harmony\Harmony" -c Release -f net452
if ($LASTEXITCODE) { throw 'HarmonyX was not built' }
$harmonyBuild = "$harmony\Harmony\bin\Release\net452"
dotnet build "$PSScriptRoot\DevBridge.csproj" -c Release "-p:HarmonyDir=$harmonyBuild"
if ($LASTEXITCODE) { throw 'The mod was not built' }

$release = "$PSScriptRoot\release"
$content = "$release\content"
if (Test-Path $content) { Remove-Item $content -Recurse }
$null = New-Item -ItemType Directory "$content\Harmony", "$content\Mods"
Copy-Item "$PSScriptRoot\bin\DevBridge" "$content\Mods\DevBridge" -Recurse
Copy-Item "$harmonyBuild\0Harmony.dll", "$harmony\LICENSE", "$harmony\LICENSE.Harmony" "$content\Harmony"
Copy-Item "$PSScriptRoot\docs\install.txt" "$content\INSTALL.txt"

$zip = "$release\DevBridge-$version.zip"
Compress-Archive "$content\*" $zip -Force
Get-ChildItem $content -Recurse -Filter *.dll | Get-FileHash | ForEach-Object { "$($_.Hash.ToLower())  $(Split-Path $_.Path -Leaf)" }
"$((Get-FileHash $zip).Hash.ToLower())  $(Split-Path $zip -Leaf)"
