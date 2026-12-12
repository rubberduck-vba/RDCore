#Requires -Version 7.2
# writes SOURCE.md, then release.json, into a platform root that is otherwise complete (THIRD-PARTY-NOTICES.txt
# included): release.json lists the size and SHA-256 of every file, so it is written last.
#
# SOURCE.md is the "clear directions" GPLv3 section 6(d) asks for next to the object code: where the corresponding
# source of this exact build is. release.json is the machine-readable description of the release (schema 1).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PlatformRoot,
    # owner/repo, e.g. rubberduck-vba/RDCore
    [Parameter(Mandatory)][string]$Repository,
    # e.g. https://github.com
    [Parameter(Mandatory)][string]$ServerUrl,
    # the release tag, on tag builds only
    [string]$Tag,
    # the workflow run that built the tree
    [string]$RunUrl
)

$ErrorActionPreference = "Stop"

$Root = (Resolve-Path -LiteralPath $PlatformRoot).Path
if ($Repository -notmatch "^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$") { throw "Repository '$Repository' is not owner/repo." }
$ServerUrl = $ServerUrl.TrimEnd("/")
if ($ServerUrl -notmatch "^https?://[^\s/]+$") { throw "ServerUrl '$ServerUrl' is not a server URL." }
$RepositoryUrl = "$ServerUrl/$Repository"

function Get-RelativePath([string]$Path) { [IO.Path]::GetRelativePath($Root, $Path).Replace("\", "/") }

# System.Text.Json, as the runtime reads it; ConvertFrom-Json would also turn generatedUtc into a DateTime
function Read-PlatformManifest([string]$Path) {
    $document = [Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($Path))
    try {
        $manifest = [ordered]@{}
        foreach ($property in $document.RootElement.EnumerateObject()) {
            $manifest[$property.Name] = if ($property.Value.ValueKind -eq "String") { $property.Value.GetString() } else { $null }
        }
        $manifest
    }
    finally { $document.Dispose() }
}

# UTF-8 without BOM, LF, trailing newline
function Write-TextFile([string]$Path, [string[]]$Lines) {
    [IO.File]::WriteAllText($Path, (($Lines -join "`n").TrimEnd("`n") + "`n"), [Text.UTF8Encoding]::new($false))
}

$Manifest = Read-PlatformManifest (Join-Path $Root "rdcore.json")
foreach ($key in "platformVersion", "commit", "rid", "hostService", "langService", "parseServer", "extensionsDirectory") {
    if (-not $Manifest[$key]) { throw "rdcore.json has no '$key'." }
}
$Version = $Manifest.platformVersion
$Commit = $Manifest.commit
# the tag names the version the binaries were built as, or the release would be mislabelled
if ($Tag -and $Tag -cne "v$Version") { throw "Tag '$Tag' does not match the built version '$Version' (expected 'v$Version')." }

# the framework the language server was built against is the minimum runtime; a self-contained tree has none.
# its runtimeconfig is named after the executable without .exe: RDCore.LanguageServer off Windows has no extension to change.
$RuntimeConfigPath = Join-Path $Root (($Manifest.langService -replace '\.exe$', '') + ".runtimeconfig.json")
$RuntimeOptions = (Get-Content -LiteralPath $RuntimeConfigPath -Raw | ConvertFrom-Json).runtimeOptions
$Framework = @($RuntimeOptions.framework) + @($RuntimeOptions.frameworks) | Where-Object { $_ -and $_.name -eq "Microsoft.NETCore.App" } | Select-Object -First 1
if (-not $Framework) { throw "$(Get-RelativePath $RuntimeConfigPath) names no Microsoft.NETCore.App framework; is the tree framework-dependent?" }

# the version of an RDCore package the tree was built with, as the build resolved it: every component's .deps.json names the package version
# it loads, and a release is built with one.
function Get-BuiltPackageVersion([string]$Package) {
    $versions = @(& (Join-Path $PSScriptRoot "Get-SdkPackageVersion.ps1") -PlatformRoot $Root -Package $Package)
    if ($versions.Count -ne 1) {
        throw "The tree's .deps.json files name $(if ($versions.Count) { "$Package versions $($versions -join ', ')" } else { "no $Package package" }); a release is built with exactly one."
    }
    $versions[0]
}

# the RDCore.SDK package, and the RDCore.SDK.Protocols one the platform ships with (it comes in through the SDK, whose release may run ahead of it).
# an installer reads the Protocols one to offer only a release whose Protocols its own is compatible with.
$SdkVersion = Get-BuiltPackageVersion "RDCore.SDK"
$ProtocolsVersion = Get-BuiltPackageVersion "RDCore.SDK.Protocols"

$SourceRef = if ($Tag) { $Tag } else { $Commit }
$SourceUrl = "$RepositoryUrl/tree/$SourceRef"
$RepositoryName = $Repository.Split("/")[1]

$English = @(
    "# RDCore ${Version}: source code"
    ""
    "This archive contains RDCore $Version (``$($Manifest.rid)``), built from $RepositoryUrl."
    ""
    "The complete corresponding source code of this build is available at no charge at:"
    ""
    "<$SourceUrl>"
    ""
    "- Commit: ``$Commit``"
    $(if ($Tag) { "- Tag: ``$Tag``" } else { "- Tag: none (this build is not a tagged release)" })
    $(if ($RunUrl) { "- Built by: <$RunUrl>" })
    ""
    "With git:"
    ""
    "    git clone $RepositoryUrl.git"
    "    cd $RepositoryName"
    "    git checkout $Commit"
    ""
    "The scripts that built and packaged it (``PlatformPublish.ps1``, ``tools/release/``, ``.github/workflows/release.yml``) are part of that source."
    ""
    "The licence text, ``LICENSE-GPLv3.md``, is included in this archive; ``NOTICE.md`` says what it covers, and ``THIRD-PARTY-NOTICES.txt`` lists the packages the archive contains and their licences, the MIT-licensed RDCore.SDK and RDCore.SDK.Protocols packages among them."
) | Where-Object { $null -ne $_ }

$French = @(
    "# RDCore $Version : code source"
    ""
    "Cette archive contient RDCore $Version (``$($Manifest.rid)``), compilé à partir de $RepositoryUrl."
    ""
    "Le code source correspondant complet de cette compilation est disponible gratuitement à l'adresse :"
    ""
    "<$SourceUrl>"
    ""
    "- Commit : ``$Commit``"
    $(if ($Tag) { "- Étiquette : ``$Tag``" } else { "- Étiquette : aucune (cette compilation n'est pas une version étiquetée)" })
    $(if ($RunUrl) { "- Compilé par : <$RunUrl>" })
    ""
    "Avec git :"
    ""
    "    git clone $RepositoryUrl.git"
    "    cd $RepositoryName"
    "    git checkout $Commit"
    ""
    "Les scripts qui l'ont compilée et empaquetée (``PlatformPublish.ps1``, ``tools/release/``, ``.github/workflows/release.yml``) font partie de ce code source."
    ""
    "Le texte de licence, ``LICENSE-GPLv3.md``, est inclus dans cette archive; ``NOTICE.md`` précise ce qu'il couvre, et ``THIRD-PARTY-NOTICES.txt`` énumère les paquets que contient l'archive et leurs licences, dont les paquets RDCore.SDK et RDCore.SDK.Protocols, sous licence MIT."
) | Where-Object { $null -ne $_ }

Write-TextFile (Join-Path $Root "SOURCE.md") ($English + @("", "---", "") + $French)

# every file of the tree except release.json itself, the checksums file and a Logs/ an older build left (Test-PlatformTree refuses one)
$Paths = [string[]]@(Get-ChildItem -LiteralPath $Root -Recurse -File -Force |
    ForEach-Object { Get-RelativePath $_.FullName } |
    Where-Object { $_ -cne "release.json" -and $_ -cne "SHA256SUMS" -and -not $_.StartsWith("Logs/", [StringComparison]::OrdinalIgnoreCase) })
[Array]::Sort($Paths, [StringComparer]::Ordinal)

$Files = foreach ($path in $Paths) {
    $file = Get-Item -LiteralPath (Join-Path $Root $path) -Force
    [ordered]@{
        path   = $path
        size   = $file.Length
        sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}

$LanguageServer = $Manifest.langService
$Release = [ordered]@{
    schema        = 1
    name          = "RDCore"
    version       = $Version
    commit        = $Commit
    rid           = $Manifest.rid
    deployment    = "framework-dependent"
    sdk           = [ordered]@{
        package = "RDCore.SDK"
        version = $SdkVersion
    }
    protocols     = [ordered]@{
        package = "RDCore.SDK.Protocols"
        version = $ProtocolsVersion
    }
    runtime       = [ordered]@{
        name           = "Microsoft.NETCore.App"
        minimumVersion = [string]$Framework.version
    }
    entryPoints   = [ordered]@{
        hostService         = $Manifest.hostService
        langService         = $LanguageServer
        parseServer         = $Manifest.parseServer
        extensionsDirectory = $Manifest.extensionsDirectory
    }
    launch        = [ordered]@{
        languageServer = [ordered]@{
            path             = $LanguageServer
            # appsettings.json is read from the working directory
            workingDirectory = [IO.Path]::GetDirectoryName($LanguageServer).Replace("\", "/")
            # without the client's process ID the server, and the processes it starts, never exit when the client dies; the server is given its platform root,
            # which it never derives (PlatformEnvironment.Root)
            arguments        = @("--client-process-id", "{clientProcessId}", "--pipe-name", "{pipe}", "--workspace", "{workspaceUri}",
                "--platform-root", "{platformRoot}")
        }
    }
    source        = [ordered]@{
        repository = $RepositoryUrl
        tag        = if ($Tag) { $Tag } else { $null }
        commit     = $Commit
    }
    hashAlgorithm = "sha256"
    files         = @($Files)
}

# ConvertTo-Json indents with 2 spaces but ends lines with the platform's newline
$Json = ($Release | ConvertTo-Json -Depth 10).Replace("`r`n", "`n")
Write-TextFile (Join-Path $Root "release.json") @($Json)

Write-Host "📄 SOURCE.md: $SourceUrl"
Write-Host "📄 release.json: RDCore $Version ($Commit, $($Manifest.rid)), $($Paths.Count) files, runtime $($Framework.name) $($Framework.version)+, RDCore.SDK $SdkVersion, RDCore.SDK.Protocols $ProtocolsVersion"
