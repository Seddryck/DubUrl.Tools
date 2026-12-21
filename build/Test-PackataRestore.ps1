[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$CoreVersion,
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$PackataDirectory
)
$ErrorActionPreference = 'Stop'

$packageDirectory = (Resolve-Path -LiteralPath $PackageDirectory).Path
$packataDirectory = (Resolve-Path -LiteralPath $PackataDirectory).Path
$packageName = 'DubUrl.Application'
if (-not (Test-Path -LiteralPath (Join-Path $packageDirectory "$packageName.$Version.nupkg") -PathType Leaf)) {
    throw "Missing $packageName $Version in the local feed."
}

# The Packata checkout is disposable. Update every direct reference so a stale
# reference cannot cause NuGet to resolve a different Application package.
$updatedProjects = @(
    foreach ($project in Get-ChildItem (Join-Path $packataDirectory 'src') -Filter '*.csproj' -File -Recurse) {
        [xml]$document = Get-Content -LiteralPath $project.FullName -Raw
        $references = $document.SelectNodes("//PackageReference[@Include='$packageName']")
        if ($references.Count -eq 0) { continue }
        foreach ($reference in $references) {
            $reference.SetAttribute('Version', "[$Version]")
        }
        $document.Save($project.FullName)
        $project
    }
)
if ($updatedProjects.Count -eq 0) { throw 'Packata has no direct DubUrl.Application package references.' }

# An empty global package folder forces NuGet to honor source mapping.
$restoreDirectory = Join-Path $packataDirectory "obj/packata-package-restore-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $restoreDirectory | Out-Null
$nugetConfig = Join-Path $restoreDirectory 'NuGet.Config'
$feedPath = [Security.SecurityElement]::Escape($packageDirectory)
@"
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$feedPath" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="$packageName" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $nugetConfig -Encoding utf8

$packages = Join-Path $restoreDirectory 'packages'
dotnet restore (Join-Path $packataDirectory 'src/Packata.ResourceReaders.Database/Packata.ResourceReaders.Database.csproj') --configfile $nugetConfig --packages $packages -p:DubUrlCoreVersion=$CoreVersion -warnaserror:NU1608
if ($LASTEXITCODE -ne 0) { throw 'Packata restore against the packed Application library failed.' }
