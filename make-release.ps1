# Builds everything and creates the zip for a release in the folder "release".
# Needs the HarmonyX fork (branch hot-reload-7dtd) next to this folder, see docs/harmony.md
$ErrorActionPreference = 'Stop'
$harmony = Join-Path $PSScriptRoot '..\HarmonyX' | Resolve-Path
$harmonyBase = 'ef84f6e4' # HarmonyX 2.13.0, the version of the game
$version = ([xml](Get-Content "$PSScriptRoot\ModInfo.xml")).xml.Version.value

# The zip contains the source, it has to be the one that was built
foreach ($repo in $PSScriptRoot, $harmony) {
	if (git -C $repo status --porcelain) { throw "There are uncommitted changes in $repo" }
}

$release = "$PSScriptRoot\release"
$content = "$release\content"
if (Test-Path $content) { Remove-Item $content -Recurse -Force }
$null = New-Item -ItemType Directory "$content\Harmony", "$content\Mods", "$content\docs", "$content\source"

dotnet build "$harmony\Harmony" -c Release -f net452
if ($LASTEXITCODE) { throw 'HarmonyX was not built' }
$harmonyBuild = "$harmony\Harmony\bin\Release\net452"
dotnet build "$PSScriptRoot\DevBridge.csproj" -c Release "-p:HarmonyDir=$harmonyBuild"
if ($LASTEXITCODE) { throw 'The mod was not built' }
dotnet publish "$PSScriptRoot\mcp" -c Release -o "$content\McpServer"
if ($LASTEXITCODE) { throw 'The MCP server was not built' }

Copy-Item "$PSScriptRoot\bin\DevBridge" "$content\Mods\DevBridge" -Recurse
Copy-Item "$harmonyBuild\0Harmony.dll", "$harmony\LICENSE", "$harmony\LICENSE.Harmony" "$content\Harmony"
Copy-Item "$PSScriptRoot\docs\third-party.txt" "$content\McpServer\LICENSES.txt"
Copy-Item "$PSScriptRoot\docs\install.txt" "$content\INSTALL.txt"
Copy-Item "$PSScriptRoot\docs\testing.txt" "$content\TESTING.txt"
Copy-Item "$PSScriptRoot\docs\harmony.md", "$PSScriptRoot\docs\reference.md" "$content\docs"

# Only files that are in git, without its history
git -C $PSScriptRoot archive --format=zip -o "$release\source.zip" HEAD
if ($LASTEXITCODE) { throw 'The source was not exported' }
Expand-Archive "$release\source.zip" "$content\source\DevBridge"
Remove-Item "$release\source.zip"
git -C $harmony diff "--output=$content\source\HarmonyX-2.13.0-hot-reload.patch" $harmonyBase HEAD
if ($LASTEXITCODE) { throw 'The changes of HarmonyX were not exported' }

$zip = "$release\DevBridge-$version.zip"
Compress-Archive "$content\*" $zip -Force
foreach ($file in "$content\Harmony\0Harmony.dll", "$content\Mods\DevBridge\DevBridge.dll", "$content\McpServer\DevBridgeMcp.dll", $zip) {
	"$((Get-FileHash $file).Hash.ToLower())  $(Split-Path $file -Leaf)"
}
