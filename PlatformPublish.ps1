# runs under PowerShell 7 on Windows, Linux and macOS, and under Windows PowerShell 5.1 on Windows, which is what a Windows machine has without installing
# anything (`powershell -File PlatformPublish.ps1`). Paths are written with forward slashes, which every one of them takes.
[CmdletBinding()]
param(
    [switch]$Silent,
    [string]$Configuration = "Debug",
    [string]$PlatformRoot = "artifacts/rdcore-dev",
    # e.g. win-x64, linux-x64, osx-x64, osx-arm64: a framework-dependent publish for that runtime; omitted, the build is portable (no RID), with the
    # executables of the system it is built on.
    [string]$RuntimeIdentifier,
    # appended to the Directory.Build.props VersionPrefix, e.g. rc.1 -> 0.1.0-rc.1.
    [string]$VersionSuffix,
    # the RDCore.SDK package version to build on, when it is not the one Directory.Build.props sets (RDCoreSdkVersion), e.g. 0.2.9-local.3edc6ce.
    [string]$SdkVersion,
    # a package folder or feed to restore from as well, for an RDCore.SDK package that is not published; a folder is relative to the current directory.
    [string]$Feed
)

$ErrorActionPreference = "Stop"

Write-Host "RDCore Platform Local Publish Script"
Write-Host ""

# GetFullPath also expands 8.3 short names, so paths below compare like with like
$RepoRoot = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $PSScriptRoot).Path)
$StagingRoot = [IO.Path]::GetFullPath((Join-Path $RepoRoot "artifacts/staging"))

# Windows PowerShell 5.1 has no $IsWindows; the separator says the same on every version.
$OnWindows = [IO.Path]::DirectorySeparatorChar -eq '\'

# the executables are .NET apphosts, named for the system they run on: rdc.exe on Windows, rdc elsewhere. A RID names that system, and a
# portable build has the apphosts of the system that builds it.
$TargetsWindows = if ($RuntimeIdentifier) { $RuntimeIdentifier -like "win*" } else { $OnWindows }
$ExecutableSuffix = if ($TargetsWindows) { ".exe" } else { "" }

# a relative platform root resolves against the repo, not the caller's working directory.
if (-not [IO.Path]::IsPathRooted($PlatformRoot))
{
    $PlatformRoot = Join-Path $RepoRoot $PlatformRoot
}
$PlatformRoot = [IO.Path]::GetFullPath($PlatformRoot)

# the platform root is emptied and rebuilt: refuse anything that does not already look like one,
# so a mistyped -PlatformRoot cannot take an unrelated folder with it.
if ((Test-Path -LiteralPath $PlatformRoot) `
    -and (Get-ChildItem -LiteralPath $PlatformRoot -Force | Select-Object -First 1) `
    -and -not (Test-Path -LiteralPath (Join-Path $PlatformRoot "rdcore.json") -PathType Leaf))
{
    throw "Refusing to replace '$PlatformRoot': it is not empty and has no rdcore.json at its top level."
}

# staging is wiped too, so neither folder may sit inside the other. Both are full paths, with the system's separator.
$Separator = [string][IO.Path]::DirectorySeparatorChar
$PlatformPrefix = $PlatformRoot.TrimEnd($Separator) + $Separator
$StagingPrefix = $StagingRoot.TrimEnd($Separator) + $Separator
if ($PlatformPrefix.StartsWith($StagingPrefix, [StringComparison]::OrdinalIgnoreCase) `
    -or $StagingPrefix.StartsWith($PlatformPrefix, [StringComparison]::OrdinalIgnoreCase))
{
    throw "The platform root '$PlatformRoot' and the staging folder '$StagingRoot' must not contain one another."
}

# shipped at the top of every platform root; checked now so a missing file fails before a long publish.
$RootDocuments = @("LICENSE-GPLv3.md", "NOTICE.md")
foreach ($document in $RootDocuments)
{
    if (-not (Test-Path -LiteralPath (Join-Path $RepoRoot $document) -PathType Leaf))
    {
        throw "$document is missing from the repository root."
    }
}

# where rdc login signs in, from RDCORE_MARKETPLACE_TENANT_ID, _CLIENT_ID and _SCOPE: $null when none of the three is set, which is a build with no
# marketplace to sign in to. Only the publishing reads them: rdc takes these settings from platform-settings.json alone. A value is never printed.
function Get-MarketplaceSettings
{
    $variables = [ordered]@{
        TenantId = "RDCORE_MARKETPLACE_TENANT_ID"
        ClientId = "RDCORE_MARKETPLACE_CLIENT_ID"
        Scope = "RDCORE_MARKETPLACE_SCOPE"
    }
    $values = [ordered]@{}
    foreach ($setting in $variables.Keys)
    {
        # trimmed: a line break or a space pasted with a value is an ordinary slip, and is not part of the value.
        $values[$setting] = ([string][Environment]::GetEnvironmentVariable($variables[$setting])).Trim()
    }

    $missing = @($variables.Keys | Where-Object { [string]::IsNullOrEmpty($values[$_]) } | ForEach-Object { $variables[$_] })
    if ($missing.Count -eq $variables.Count)
    {
        return $null
    }
    if ($missing.Count -gt 0)
    {
        throw "The marketplace variables are set all together or not at all. Missing: $($missing -join ', ')."
    }

    foreach ($setting in $variables.Keys)
    {
        if ($values[$setting] -match '[\s\p{Cc}]')
        {
            throw "$($variables[$setting]) holds white space or a control character."
        }
    }

    $guid = [guid]::Empty
    foreach ($setting in "TenantId", "ClientId")
    {
        if (-not [guid]::TryParseExact($values[$setting], "D", [ref]$guid))
        {
            throw "$($variables[$setting]) is not a GUID (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx)."
        }
    }
    return $values
}

# checked now, so that a wrong value fails before the platform root is wiped and a long publish.
$Marketplace = Get-MarketplaceSettings

# the trimmed first line a git command prints for this repo, or $null when git is missing or fails.
# stderr is merged and dropped, and only the exit code decides: under Windows PowerShell 5.1 a redirected
# stderr line throws while $ErrorActionPreference is Stop, even when git succeeds (a warning, say).
function Invoke-Git([string[]]$Arguments)
{
    $ErrorActionPreference = "Continue"
    try
    {
        $output = @(& git -C $RepoRoot @Arguments 2>&1 | Where-Object { $_ -is [string] })
    }
    catch
    {
        # git is not on PATH
        return $null
    }
    if ($LASTEXITCODE -ne 0 -or $output.Count -eq 0)
    {
        return $null
    }
    return $output[0].Trim()
}

# the manifest records the commit and its date, both from git: checked now so a source download without .git,
# or a machine without git, fails before the platform root is wiped rather than after a long publish.
$HeadCommit = Invoke-Git "rev-parse", "HEAD"
if ($HeadCommit -notmatch '^[0-9a-f]{40}$')
{
    throw "Could not read the commit of '$RepoRoot' (git rev-parse HEAD): this script needs git on PATH and a git clone, not a source download."
}

Write-Host "Validate paths:"
Write-Host "📁 Staging: " $StagingRoot
Write-Host "📁 Platform:" $PlatformRoot
Write-Host "⚙️ Configuration:" $Configuration
if ($RuntimeIdentifier) { Write-Host "⚙️ Runtime:" $RuntimeIdentifier }
if ($VersionSuffix) { Write-Host "⚙️ Version suffix:" $VersionSuffix }

if (-not $Silent) {
    $Confirmation = Read-Host "(Y/y)es to proceed: "
    if ($Confirmation -ne "Y"){
      throw "Operation was cancelled by the user."

    }
}
Write-Host "✅ User confirmation cleared."

# Name is the project's staging folder; Folder is where it goes under the platform root. rdc sits at the root itself, beside rdcore.json: its root is
# its own folder (PlatformEnvironment.ApplyOwnFolderAsRoot). It is one file there (SingleFile), so that the root holds little else than rdc, the
# settings and the notices. What the programs rdc build writes run on are files, in runtime/: the same rdc published as files, which rdc build copies a
# program's runtime from (ProgramOutput.ShippedRuntimeFolder). Every other component has a folder of its own under the root.
$Projects = @(
    @{
        Name = "RDCore.CLI.runtime"
        Folder = "runtime"
        Project = "RDCore.CLI/RDCore.CLI.csproj"
    },
    @{
        Name = "RDCore.CLI"
        Folder = ""
        Project = "RDCore.CLI/RDCore.CLI.csproj"
        SingleFile = $true
        ReadyToRun = $true
    },
    @{
        Name = "RDCore.LanguageServer"
        Folder = "RDCore.LanguageServer"
        Project = "RDCore.LanguageServer/RDCore.LanguageServer.csproj"
        ReadyToRun = $true
    },
    @{
        Name = "RDCore.Parsing"
        Folder = "RDCore.Parsing"
        Project = "RDCore.ParseServer/RDCore.ParseServer.csproj"
        ReadyToRun = $true
    },
    @{
        Name = "Extensions/RDCore.Diagnostics"
        Folder = "Extensions/RDCore.Diagnostics"
        Project = "RDCore.Diagnostics/RDCore.Diagnostics.csproj"
        ReadyToRun = $true
    }
)

Write-Host ""
Write-Host "Cleaning previous outputs..."

# -LiteralPath throughout: -Path would read [ ] in a folder name as a wildcard and delete a sibling instead.
Remove-Item -LiteralPath $StagingRoot -Recurse -Force -ErrorAction SilentlyContinue

# emptied with rdcore.json last: a file held open by a running process (a client using this tree's language
# server, say) stops the wipe with the manifest still in place, so the guard above accepts the next run.
if (Test-Path -LiteralPath $PlatformRoot)
{
    Get-ChildItem -LiteralPath $PlatformRoot -Force | Where-Object Name -ne "rdcore.json" |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    if (-not (Get-ChildItem -LiteralPath $PlatformRoot -Force | Where-Object Name -ne "rdcore.json"))
    {
        Remove-Item -LiteralPath (Join-Path $PlatformRoot "rdcore.json") -Force -ErrorAction SilentlyContinue
    }
    if (Get-ChildItem -LiteralPath $PlatformRoot -Force | Select-Object -First 1)
    {
        throw "Could not empty '$PlatformRoot': close any process running from it, then run this script again."
    }
}

New-Item $StagingRoot -ItemType Directory -Force | Out-Null
New-Item $PlatformRoot -ItemType Directory -Force | Out-Null

Write-Host "✅ Done."

Write-Host ""
Write-Host "Publishing projects..."
Write-Host ""

$PublishArguments = @("--configuration", $Configuration)
if ($RuntimeIdentifier)
{
    $PublishArguments += @("-r", $RuntimeIdentifier, "--self-contained", "false")
}
if ($VersionSuffix)
{
    $PublishArguments += "-p:VersionSuffix=$VersionSuffix"
}
# every publish restores and builds what it publishes: each one is given the SDK package to build on, and where to find it.
if ($SdkVersion)
{
    $PublishArguments += "-p:RDCoreSdkVersion=$SdkVersion"
    Write-Host "Building on RDCore.SDK $SdkVersion."
}
if ($Feed)
{
    # a folder is given to the restore as a full path: a relative one would be taken from each project's folder.
    if (Test-Path -LiteralPath $Feed -PathType Container)
    {
        $Feed = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $Feed).Path)
    }
    $PublishArguments += "-p:RestoreAdditionalProjectSources=$Feed"
}
# deterministic source paths (/_/...) in the PDBs; only meaningful on a CI checkout.
if ($env:GITHUB_ACTIONS -eq "true")
{
    $PublishArguments += "-p:ContinuousIntegrationBuild=true"
}

# a single-file executable is one system's: rdc is published for the one the tree is, or for this one when the tree is portable. It is framework-dependent,
# as every component is, and its natives (SkiaSharp's, for RDForms) are in it too, extracted on its first start (IncludeNativeLibrariesForSelfExtract):
# AppContext.BaseDirectory stays the folder of rdc.exe, the platform root. RDCore.CLI.csproj sets both when given RdcSingleFile.
# Windows PowerShell 5.1 runs on .NET Framework, which has no RuntimeIdentifier: there, on Windows only, the RID is the system's architecture's (win-x64).
$SystemRid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if (-not $SystemRid)
{
    $SystemRid = "win-" + [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
}
$SingleFileRid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else { $SystemRid }
$SingleFileArguments = @(
    "-p:RdcSingleFile=true"
)
if (-not $RuntimeIdentifier)
{
    $SingleFileArguments += @("-r", $SingleFileRid, "--self-contained", "false")
}

# ReadyToRun: the components that start the platform are compiled ahead of time for the tree's system, so that their start is not spent compiling them
# just in time. Code compiled for one system loads on no other: runtime/, which rdc build copies into a program for any system and which this script runs
# under this system's dotnet, stays IL; and a tree for another system is all IL, because this script loads the extensions' assemblies to describe them.
# The releases are built on the system each one is for, so every release is compiled ahead of time.
$ReadyToRun = $RuntimeIdentifier -and $RuntimeIdentifier -eq $SystemRid
if ($ReadyToRun) { Write-Host "⚙️ ReadyToRun: the components that start the platform, for $RuntimeIdentifier." }

foreach ($project in $Projects)
{
    $publishPath = Join-Path $StagingRoot $project.Name
    $projPath = Join-Path $RepoRoot $project.Project

    New-Item $publishPath -ItemType Directory -Force | Out-Null

    $projectArguments = if ($project.SingleFile) { @($PublishArguments) + $SingleFileArguments } else { @($PublishArguments) }
    if ($ReadyToRun -and $project.ReadyToRun)
    {
        $projectArguments += "-p:PublishReadyToRun=true"

        # the .NET SDK reuses a compiled image (obj/.../R2R) when its input assembly is not newer than it (Microsoft.NET.CrossGen.targets, _CreateR2RImages),
        # and a package's assemblies keep the timestamps they were packed with: a publish on another RDCore.SDK pack would ship the earlier one's code.
        Get-ChildItem -LiteralPath (Join-Path (Split-Path $projPath) "obj") -Directory -Filter "R2R" -Recurse -ErrorAction SilentlyContinue |
            Remove-Item -Recurse -Force
    }
    dotnet publish $projPath --output $publishPath @projectArguments

    if ($LASTEXITCODE -ne 0)
    {
        throw "Publish failed for $($project.Name)"
    }

    if ($project.SingleFile)
    {
        # the symbols of what is in the executable are runtime/'s: the root keeps none.
        Get-ChildItem -LiteralPath $publishPath -Filter "*.pdb" -File | Remove-Item -Force
    }
    elseif ($project.Folder -eq "runtime")
    {
        # what a built program runs on, and the rdc.dll this script runs under the dotnet host: rdc's executable is the one at the root, and so is the
        # application host its programs are made of (apphost/).
        Get-ChildItem -LiteralPath $publishPath -Filter "rdc$ExecutableSuffix" -File | Remove-Item -Force
        Remove-Item -LiteralPath (Join-Path $publishPath "apphost") -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Host "🚀 $($project.Name) was published successfully."
}

Write-Host ""
Write-Host "🧩 Assembling platform..."
Write-Host ""

# what the platform ships, and nothing it writes: its logs go to its user's folders (PlatformEnvironment.LogsDirectory), so it can be installed read-only.
$PlatformFolders = @(
    "Extensions",
    "Symbols"
)

foreach ($folder in $PlatformFolders)
{
    New-Item `
        (Join-Path $PlatformRoot $folder) `
        -ItemType Directory `
        -Force | Out-Null
}

# the descriptions of the libraries a project can reference are part of the platform: <repo>/Symbols/<Library>.json is deployed to <platform>/Symbols,
# where a library is found by its name. A platform that ships none has an empty folder.
$SymbolsSource = Join-Path $RepoRoot "Symbols"
if (Test-Path -LiteralPath $SymbolsSource -PathType Container)
{
    # -Filter, not a wildcard path: a repo root with [ ] in its name would otherwise match nothing, or another folder.
    Get-ChildItem -LiteralPath $SymbolsSource -Filter "*.json" -File |
        Copy-Item -Destination (Join-Path $PlatformRoot "Symbols") -Force
}

foreach ($project in $Projects)
{
    $source = Join-Path $StagingRoot $project.Name
    $target = if ($project.Folder) { Join-Path $PlatformRoot $project.Folder } else { $PlatformRoot }

    # -Force: the root itself is there already.
    New-Item $target -ItemType "directory" -Force | Out-Null
    Get-ChildItem -LiteralPath $source | Copy-Item -Destination $target -Recurse
}

foreach ($document in $RootDocuments)
{
    Copy-Item -LiteralPath (Join-Path $RepoRoot $document) -Destination $PlatformRoot
}

# every RDCore.SDK assembly in the tree is the one its deps.json names: a stale compiled image (ReadyToRun) carries an earlier package's version.
foreach ($depsFile in Get-ChildItem -LiteralPath $PlatformRoot -Filter "*.deps.json" -File -Recurse)
{
    $deps = Get-Content -LiteralPath $depsFile.FullName -Raw
    foreach ($match in [regex]::Matches($deps, '"(RDCore\.SDK[\w.]*)/([^"]+)": \{'))
    {
        $assembly = Join-Path $depsFile.DirectoryName ($match.Groups[1].Value + ".dll")
        if (Test-Path -LiteralPath $assembly -PathType Leaf)
        {
            $published = ([Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).ProductVersion -split '\+')[0]
            if ($published -ne $match.Groups[2].Value)
            {
                throw "$assembly is $($match.Groups[1].Value) $published, but $($depsFile.Name) names $($match.Groups[2].Value): a stale compiled image was published."
            }
        }
    }
}

# a JSON string literal: quotes, backslashes and control characters escaped, everything else as-is.
function ConvertTo-JsonStringLiteral([string]$Value)
{
    $escaped = $Value.Replace('\', '\\').Replace('"', '\"')
    $escaped = [regex]::Replace($escaped, '[\x00-\x1f]', { param($match) '\u{0:x4}' -f [int][char]$match.Value })
    return '"' + $escaped + '"'
}

# written by hand rather than with ConvertTo-Json, whose indentation and escaping differ between
# Windows PowerShell 5.1 and pwsh 7: a flat object of strings, 2-space indent, LF, trailing newline.
function ConvertTo-ManifestJson([System.Collections.Specialized.OrderedDictionary]$Properties)
{
    $members = foreach ($key in $Properties.Keys)
    {
        "  " + (ConvertTo-JsonStringLiteral $key) + ": " + (ConvertTo-JsonStringLiteral $Properties[$key])
    }
    return "{`n" + ($members -join ",`n") + "`n}`n"
}

# the version is the one the build stamped (VersionPrefix[-VersionSuffix]+<commit sha>), not recomputed here;
# the sha it carries must be the HEAD read before publishing, or the manifest would name a commit the tree was not built from.
$LanguageServerAssembly = Join-Path $PlatformRoot "RDCore.LanguageServer/RDCore.LanguageServer.dll"
$ProductVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($LanguageServerAssembly).ProductVersion
$VersionParts = @($ProductVersion -split '\+', 2)
$PlatformVersion = $VersionParts[0]
$Commit = $HeadCommit
if (-not $PlatformVersion)
{
    throw "Could not read the version this platform was built from (product version '$ProductVersion')."
}
if ($VersionParts.Count -gt 1 -and $VersionParts[1] -ne $Commit)
{
    throw "The platform was built from a different commit ('$ProductVersion') than the one read before publishing ($Commit)."
}

# the commit time rather than the wall clock, so the manifest (and the release zip's timestamps) depend only on the commit.
$CommitDate = Invoke-Git "log", "-1", "--format=%cI", $Commit
$GeneratedUtc = if ($CommitDate) { [DateTimeOffset]::Parse($CommitDate, [Globalization.CultureInfo]::InvariantCulture).UtcDateTime } else { (Get-Date).ToUniversalTime() }

$Rid = if ($RuntimeIdentifier) { $RuntimeIdentifier } else { "any" }

$Manifest = ConvertTo-ManifestJson ([ordered]@{
    platformVersion = $PlatformVersion
    commit = $Commit
    rid = $Rid
    generatedUtc = $GeneratedUtc.ToString("o", [Globalization.CultureInfo]::InvariantCulture)

    hostService = "rdc$ExecutableSuffix"
    langService = "RDCore.LanguageServer/RDCore.LanguageServer$ExecutableSuffix"
    parseServer = "RDCore.Parsing/RDCore.ParseServer$ExecutableSuffix"

    extensionsDirectory = "Extensions"
    # the extension the platform bundles: the first-party diagnostic prefixes (RDC, RDX) are its own.
    coreExtension = "RDCore.Diagnostics"
})

$ManifestPath = Join-Path $PlatformRoot "rdcore.json"
[IO.File]::WriteAllText($ManifestPath, $Manifest, (New-Object Text.UTF8Encoding $false))

# the platform's settings, which every process of the platform reads below its own appsettings.json: the extensions it loads are the platform's, and the
# same for each of its processes. A user's settings add to the list; a setting only the platform sets is this file's alone. The first-party extensions
# shipped apart from the platform (RDCore.Web, RDCore.UnitTesting) are allowed too, and load once they are published into its Extensions folder.
$PlatformSettings = @'
{
  "Configuration": {
    "Platform": {
      "Extensions": {
        "Allowed": [ "RDCore.Diagnostics", "RDCore.Web", "RDCore.UnitTesting" ],
        "Blocked": []
      }
    }
  }
}
'@
if ($Marketplace)
{
    # through the serializer, which escapes whatever a value holds. Without a marketplace the text above is written as it is.
    $settings = $PlatformSettings | ConvertFrom-Json
    $settings.Configuration | Add-Member -NotePropertyName CLI -NotePropertyValue ([ordered]@{ Marketplace = $Marketplace })
    $PlatformSettings = $settings | ConvertTo-Json -Depth 8
    Write-Host "🔑 This build has the marketplace to sign in to."
}
else
{
    Write-Host "ℹ️ No RDCORE_MARKETPLACE_* variables: this build has no marketplace to sign in to."
}
$PlatformSettingsPath = Join-Path $PlatformRoot "platform-settings.json"
[IO.File]::WriteAllText($PlatformSettingsPath, $PlatformSettings.Replace("`r`n", "`n") + "`n", (New-Object Text.UTF8Encoding $false))

Write-Host ""
Write-Host "🧩 Generating extension manifests..."
Write-Host ""

# each extension gets an extension.manifest.json, reflected off its executable by `rdc describe-ext`
# (command mode, unsafe dev signing). The language server discovers extensions by this manifest.
# rdc runs through the dotnet host (`dotnet rdc.dll`) rather than its apphost, which is the target system's: a tree published for
# another system (-RuntimeIdentifier linux-x64 on Windows, or win-arm64 on an x64 machine, say) has an rdc this one cannot start, and the same rdc.dll, built
# for any architecture (PlatformTarget in Directory.Build.props).
# relative to the extension folder (Extensions/<Folder>) it runs in, so that no folder name of the platform root is in the path:
# a root like rdcore[1] is then never read as a wildcard. rdc.dll is runtime/'s, the root's rdc being one file: its folder holds no rdcore.json, so it is
# named the root, two folders up, with --platform-root.
$Dotnet = "dotnet"
$RdcAssembly = "../../runtime/rdc.dll"

$Extensions = @(
    @{ Folder = "RDCore.Diagnostics"; Executable = "RDCore.Diagnostics$ExecutableSuffix"; Description = "RDCore core inspection extension." }
)

foreach ($extension in $Extensions)
{
    $extensionFolder = Join-Path $PlatformRoot "Extensions/$($extension.Folder)"

    Push-Location -LiteralPath $extensionFolder
    try
    {
        # --unsafe-dev-mode only lets describe-ext run without a signing setup. the manifest FileHash it
        # records is base64(SHA-512) of this exact exe, so nothing may modify the exe after this step. Its output goes through a pipe, which is
        # not a console: rdc shows no splash as it starts, and the one splash the script shows is the one at its end.
        & $Dotnet $RdcAssembly describe-ext $extension.Executable --description $extension.Description --overwrite --unsafe-dev-mode --platform-root "../.." |
            Out-Host
        if ($LASTEXITCODE -ne 0)
        {
            throw "describe-ext failed for $($extension.Folder) (exit $LASTEXITCODE)."
        }
    }
    finally
    {
        Pop-Location
    }

    Write-Host "🧩 $(Join-Path $extensionFolder 'extension.manifest.json')"
}

# the platform's splash, as the platform just published says it (`rdc splash`): the script keeps no copy of it, and the SDK is its only home. It runs
# from the platform root, rdc's folder, for the reason describe-ext runs from the extension's, and a splash that cannot be shown is not a publish that
# failed.
Write-Host ""
Push-Location -LiteralPath $PlatformRoot
try
{
    & $Dotnet "runtime/rdc.dll" splash --platform-root "."
    if ($LASTEXITCODE -ne 0)
    {
        Write-Warning "rdc splash failed (exit $LASTEXITCODE)."
    }
}
finally
{
    Pop-Location
}

Write-Host ""
Write-Host "Platform root assembled:"
Write-Host "  $PlatformRoot"
Write-Host ""
Write-Host "Manifest:"
Write-Host "  $ManifestPath"
Write-Host ""
Write-Host "✅ Done."