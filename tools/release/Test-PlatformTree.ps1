#Requires -Version 7.2
# checks an assembled platform root (PlatformPublish.ps1 output, or an extracted release zip) before it ships.
#
# collects every failure rather than stopping at the first, prints them, and exits 1; exits 0 with a one-line
# summary otherwise. -RequireReleaseFiles adds the files the release scripts write and checks release.json against
# the tree byte for byte, so it runs after New-ReleaseMetadata.ps1 (and again on the extracted zip).
# the marketplace of platform-settings.json is compared with the RDCORE_MARKETPLACE_* variables of this environment, the ones the publish was given.
# -AnyMarketplace checks its form alone, for a tree whose variables are not at hand, such as a downloaded release.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PlatformRoot,
    [string]$ExpectedCommit,
    [switch]$RequireReleaseFiles,
    [switch]$AnyMarketplace
)

$ErrorActionPreference = "Stop"

$Root = (Resolve-Path -LiteralPath $PlatformRoot).Path
$Failures = [Collections.Generic.List[string]]::new()
function Add-Failure([string]$Message) { $Failures.Add($Message) }

# root-relative, forward slashes: how rdcore.json and release.json name files
function Get-RelativePath([string]$Path) { [IO.Path]::GetRelativePath($Root, $Path).Replace("\", "/") }

# a root-relative path from a manifest must stay inside the root
function Test-RelativePath([string]$Path) {
    $Path -and -not [IO.Path]::IsPathRooted($Path) -and -not ($Path -split "[/\\]" -contains "..")
}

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

function Get-Sha256([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

# an executable is an apphost named for the system of the tree's RID: rdc.exe for a win-* RID, rdc for any other. a portable
# tree ("any") has the executables of the system that built it, either way.
function Test-ExecutableName([string]$What, [string]$Path) {
    if (-not $Manifest -or -not $Manifest.rid -or $Manifest.rid -ceq "any") { return }
    $windows = $Manifest.rid -like "win*"
    $exe = $Path -like "*.exe"
    if ($windows -and -not $exe) { Add-Failure "$What '$Path' has no .exe, which an executable for $($Manifest.rid) has." }
    elseif (-not $windows -and $exe) { Add-Failure "$What '$Path' ends in .exe, which an executable for $($Manifest.rid) does not." }
}

# off Windows, an executable can be started only if its execute bit is set: the archive keeps it, and nothing else would put it back.
function Test-ExecutableMode([string]$What, [string]$Path) {
    if ($IsWindows) { return }
    $mode = (Get-Item -LiteralPath $Path -Force).UnixMode
    if ($mode -and $mode.Length -ge 4 -and $mode[3] -ne 'x') { Add-Failure "$What '$(Get-RelativePath $Path)' is not executable ($mode)." }
}

# (a) rdcore.json: present, parses, the contract's keys in the contract's order, and every path it names exists
$ManifestKeys = @("platformVersion", "commit", "rid", "generatedUtc", "hostService", "langService", "parseServer", "extensionsDirectory", "coreExtension")
$Manifest = $null
$ManifestPath = Join-Path $Root "rdcore.json"
if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
    Add-Failure "rdcore.json is missing."
}
else {
    $bytes = [IO.File]::ReadAllBytes($ManifestPath)
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        Add-Failure "rdcore.json starts with a UTF-8 byte order mark."
    }
    try {
        $Manifest = Read-PlatformManifest $ManifestPath
    }
    catch {
        Add-Failure "rdcore.json does not parse: $($_.Exception.Message)"
    }
}

if ($Manifest) {
    $keys = @($Manifest.Keys)
    if (($keys -join ",") -cne ($ManifestKeys -join ",")) {
        Add-Failure "rdcore.json keys are [$($keys -join ", ")], expected [$($ManifestKeys -join ", ")] in that order."
    }
    foreach ($key in $ManifestKeys) {
        if (-not $Manifest[$key]) { Add-Failure "rdcore.json: '$key' is missing, empty or not a string." }
    }
    if ($Manifest.platformVersion -and $Manifest.platformVersion -cnotmatch "^\d+\.\d+\.\d+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$") {
        Add-Failure "rdcore.json: platformVersion '$($Manifest.platformVersion)' is not a SemVer version without build metadata."
    }
    if ($Manifest.commit -and $Manifest.commit -cnotmatch "^[0-9a-f]{40}$") {
        Add-Failure "rdcore.json: commit '$($Manifest.commit)' is not a full lower-case SHA-1."
    }
    $generated = [DateTime]::MinValue
    if ($Manifest.generatedUtc -and -not ([DateTime]::TryParseExact($Manifest.generatedUtc, "o", [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::RoundtripKind, [ref]$generated) -and $generated.Kind -eq [DateTimeKind]::Utc)) {
        Add-Failure "rdcore.json: generatedUtc '$($Manifest.generatedUtc)' is not a UTC round-trip ('o') timestamp."
    }
    foreach ($key in "hostService", "langService", "parseServer") {
        $path = $Manifest[$key]
        if (-not $path) { continue }
        if (-not (Test-RelativePath $path)) { Add-Failure "rdcore.json: $key '$path' is not a path inside the platform root."; continue }
        if (-not (Test-Path -LiteralPath (Join-Path $Root $path) -PathType Leaf)) { Add-Failure "rdcore.json: $key '$path' does not exist."; continue }
        Test-ExecutableName "rdcore.json: $key" $path
        Test-ExecutableMode "rdcore.json: $key" (Join-Path $Root $path)
    }
    $extensions = $Manifest.extensionsDirectory
    if ($extensions -and -not ((Test-RelativePath $extensions) -and (Test-Path -LiteralPath (Join-Path $Root $extensions) -PathType Container))) {
        Add-Failure "rdcore.json: extensionsDirectory '$extensions' is not an existing folder inside the platform root."
    }
}

# (b) every extension as the language server validates it: folder named after the Title, Name present, and the
# FileHash base64(SHA-512) of the exe. describe-ext hashed the exe, so this catches any change made after it.
$ExtensionCount = 0
$ExtensionTitles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$ExtensionsRoot =if ($Manifest -and $Manifest.extensionsDirectory) { Join-Path $Root $Manifest.extensionsDirectory }
if ($ExtensionsRoot -and (Test-Path -LiteralPath $ExtensionsRoot -PathType Container)) {
    foreach ($folder in Get-ChildItem -LiteralPath $ExtensionsRoot -Directory) {
        $relative = Get-RelativePath $folder.FullName
        $manifestFile = Join-Path $folder.FullName "extension.manifest.json"
        if (-not (Test-Path -LiteralPath $manifestFile -PathType Leaf)) { Add-Failure "$relative has no extension.manifest.json."; continue }
        try {
            $extension = Get-Content -LiteralPath $manifestFile -Raw | ConvertFrom-Json
        }
        catch {
            Add-Failure "$relative/extension.manifest.json does not parse: $($_.Exception.Message)"
            continue
        }
        $ExtensionCount++
        if ($extension.Title -cne $folder.Name) { Add-Failure "$relative/extension.manifest.json: Title '$($extension.Title)' does not match its folder name." }
        else { [void]$ExtensionTitles.Add($folder.Name) }
        $name = [string]$extension.Name
        $executable = Join-Path $folder.FullName $name
        if (-not $name -or $name -match "[/\\]" -or -not (Test-Path -LiteralPath $executable -PathType Leaf)) {
            Add-Failure "$relative/extension.manifest.json: Name '$name' is not a file in that folder."
            continue
        }
        Test-ExecutableName "$relative/extension.manifest.json: Name" $name
        Test-ExecutableMode "$relative/extension.manifest.json: Name" $executable
        $sha512 = [Security.Cryptography.SHA512]::Create()
        $stream = [IO.File]::OpenRead($executable)
        try { $fileHash = [Convert]::ToBase64String($sha512.ComputeHash($stream)) } finally { $stream.Dispose(); $sha512.Dispose() }
        if (-not $extension.FileHash) {
            Add-Failure "$relative/extension.manifest.json has no FileHash."
        }
        elseif ($fileHash -cne $extension.FileHash) {
            Add-Failure "$relative/extension.manifest.json: FileHash does not match base64(SHA-512) of $name; the exe changed after describe-ext."
        }
    }
    if ($ExtensionCount -eq 0) { Add-Failure "no extension manifests under $(Get-RelativePath $ExtensionsRoot)." }
    # the extension whose title is coreExtension (ignoring case) is the core one, and the first-party diagnostic prefixes are its own
    if ($Manifest.coreExtension -and -not $ExtensionTitles.Contains($Manifest.coreExtension)) {
        Add-Failure "rdcore.json: coreExtension '$($Manifest.coreExtension)' is not an extension under $(Get-RelativePath $ExtensionsRoot)."
    }
}

# (c) every first-party assembly carries the same informational version, <platformVersion>+<commit>. The assemblies of the
# RDCore.SDK and RDCore.SDK.Protocols packages and of the RDCore.Forms package (RDCore.Forms, RDCore.Forms.Avalonia)
# come from NuGet and carry their package's version instead: the same one in every folder.
$PackageAssemblyNames = @("RDCore.SDK.dll", "RDCore.SDK.Protocols.dll", "RDCore.Forms.dll", "RDCore.Forms.Avalonia.dll")
$Assemblies = @(Get-ChildItem -LiteralPath $Root -Recurse -File |
    Where-Object { ($_.Name -like "RDCore.*.dll" -or $_.Name -eq "rdc.dll") -and $_.Name -notlike "*.resources.dll" -and $_.Name -notin $PackageAssemblyNames })
if ($Assemblies.Count -eq 0) {
    Add-Failure "no first-party assemblies (RDCore.*.dll, rdc.dll) found."
}
if ($Manifest -and $Manifest.platformVersion -and $Manifest.commit) {
    $expected = "$($Manifest.platformVersion)+$($Manifest.commit)"
    foreach ($assembly in $Assemblies) {
        $productVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly.FullName).ProductVersion
        if ($productVersion -cne $expected) {
            Add-Failure "$(Get-RelativePath $assembly.FullName): product version '$productVersion', expected '$expected'."
        }
    }
}
foreach ($name in $PackageAssemblyNames) {
    $copies = @(Get-ChildItem -LiteralPath $Root -Recurse -File -Filter $name)
    if ($copies.Count -eq 0) { Add-Failure "$name is missing from the tree."; continue }
    $versions = @($copies | ForEach-Object { [Diagnostics.FileVersionInfo]::GetVersionInfo($_.FullName).ProductVersion } | Sort-Object -Unique)
    if ($versions.Count -ne 1) { Add-Failure "$($name): the component folders ship different versions ($($versions -join ', '))." }
}
if ($ExpectedCommit -and $Manifest -and $Manifest.commit -cne $ExpectedCommit.ToLowerInvariant()) {
    Add-Failure "rdcore.json: commit '$($Manifest.commit)' is not the expected commit '$ExpectedCommit'."
}

# (d) the documents every tree ships, and with -RequireReleaseFiles the release files and release.json's inventory
$Required = @("LICENSE-GPLv3.md", "NOTICE.md")
if ($RequireReleaseFiles) { $Required += @("THIRD-PARTY-NOTICES.txt", "THIRD-PARTY-NOTICES.json", "SOURCE.md", "release.json") }
foreach ($file in $Required) {
    if (-not (Test-Path -LiteralPath (Join-Path $Root $file) -PathType Leaf)) { Add-Failure "$file is missing from the platform root." }
}

$ReleaseFileCount = 0
$ReleasePath = Join-Path $Root "release.json"
if ($RequireReleaseFiles -and (Test-Path -LiteralPath $ReleasePath -PathType Leaf)) {
    $release = $null
    try {
        $release = Get-Content -LiteralPath $ReleasePath -Raw | ConvertFrom-Json
    }
    catch {
        Add-Failure "release.json does not parse: $($_.Exception.Message)"
    }
    if ($release) {
        if ($release.schema -ne 1) { Add-Failure "release.json: schema '$($release.schema)', expected 1." }
        if ($release.hashAlgorithm -cne "sha256") { Add-Failure "release.json: hashAlgorithm '$($release.hashAlgorithm)', expected 'sha256'." }

        # the RDCore.SDK and RDCore.SDK.Protocols packages the tree was built with: the one version of each its .deps.json files name
        foreach ($pair in @(@("sdk", "RDCore.SDK"), @("protocols", "RDCore.SDK.Protocols"))) {
            $member = $pair[0]
            $package = $pair[1]
            $entry = $release.$member
            $packageVersions = @(& (Join-Path $PSScriptRoot "Get-SdkPackageVersion.ps1") -PlatformRoot $Root -Package $package)
            if (-not $entry) { Add-Failure "release.json has no $member."; continue }
            if ([string]$entry.package -cne $package) { Add-Failure "release.json: $member.package '$($entry.package)', expected '$package'." }
            if ($packageVersions.Count -ne 1) {
                Add-Failure "the tree's .deps.json files name $(if ($packageVersions.Count) { "$package versions $($packageVersions -join ', ')" } else { "no $package package" }); a release is built with exactly one."
            }
            elseif ([string]$entry.version -cne $packageVersions[0]) {
                Add-Failure "release.json: $member.version '$($entry.version)' does not match the $package package the tree references, $($packageVersions[0])."
            }
        }
        if ($Manifest) {
            foreach ($pair in @(@("version", "platformVersion"), @("commit", "commit"), @("rid", "rid"))) {
                if ([string]$release.($pair[0]) -cne $Manifest[$pair[1]]) {
                    Add-Failure "release.json: $($pair[0]) '$($release.($pair[0]))' does not match rdcore.json $($pair[1]) '$($Manifest[$pair[1]])'."
                }
            }
            foreach ($key in "hostService", "langService", "parseServer", "extensionsDirectory") {
                if ([string]$release.entryPoints.$key -cne $Manifest[$key]) { Add-Failure "release.json: entryPoints.$key does not match rdcore.json." }
            }
        }

        $listed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $previous = $null
        foreach ($entry in @($release.files)) {
            $path = [string]$entry.path
            $ReleaseFileCount++
            if (-not (Test-RelativePath $path) -or $path.Contains("\")) { Add-Failure "release.json: '$path' is not a root-relative path with forward slashes."; continue }
            if (-not $listed.Add($path)) { Add-Failure "release.json: '$path' is listed twice."; continue }
            if ($null -ne $previous -and [string]::CompareOrdinal($previous, $path) -gt 0) { Add-Failure "release.json: files are not in ordinal order at '$path'." }
            $previous = $path
            $file = Join-Path $Root $path
            if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { Add-Failure "release.json lists '$path', which does not exist."; continue }
            $size = (Get-Item -LiteralPath $file).Length
            if ($size -ne $entry.size) { Add-Failure "release.json: '$path' is $size bytes, listed as $($entry.size)." }
            elseif ((Get-Sha256 $file) -cne $entry.sha256) { Add-Failure "release.json: '$path' does not match its listed sha256." }
        }

        # Logs/ is reported by (e) below
        foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -File -Force) {
            $path = Get-RelativePath $file.FullName
            if ($path -ceq "release.json" -or $path.StartsWith("Logs/", [StringComparison]::OrdinalIgnoreCase)) { continue }
            if (-not $listed.Contains($path)) { Add-Failure "'$path' is not listed in release.json." }
        }
    }
}

# (e) the platform writes nothing into its tree (its logs go to its user's folders): a Logs/ here was left by a build older than that
$LogsPath = Join-Path $Root "Logs"
if (Test-Path -LiteralPath $LogsPath -PathType Container) {
    $logs = @(Get-ChildItem -LiteralPath $LogsPath -Recurse -File -Force)
    if ($logs.Count -gt 0) { Add-Failure "Logs/ holds $($logs.Count) file(s), which no current build writes there. Publish it again." }
}

# (f) rdc build makes a program's executable of the .NET application host, which a machine with only the .NET runtime does not have: rdc ships the one of
# each runtime the platform is published for (PlatformRuntimeIdentifiers in Directory.Build.props) beside it, as the SDK's packs have them
# (RDCore.CLI.csproj), with the placeholder for the program's assembly still in it; and the one of the tree's RID, when it is not among them. a portable
# tree ("any") ships the host of the system that built it, which is one of them.
if ($Manifest -and $Manifest.hostService -and (Test-RelativePath $Manifest.hostService)) {
    $props = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot "../../Directory.Build.props") -Raw)
    $rids = @(@($props.Project.PropertyGroup | ForEach-Object { $_.PlatformRuntimeIdentifiers } | Where-Object { $_ }) -join ";" -split ";" | Where-Object { $_ })
    if (-not $rids.Count) { Add-Failure "Directory.Build.props names no PlatformRuntimeIdentifiers: the application hosts rdc ships are not checked." }
    if ($Manifest.rid -and $Manifest.rid -cne "any" -and $rids -cnotcontains $Manifest.rid) { $rids += $Manifest.rid }
    foreach ($rid in $rids) {
        $hostFile = if ($rid -like "win*") { "apphost.exe" } else { "apphost" }
        # rdc's folder: the root itself, where rdc is, which Join-Path refuses to be given as an empty child path.
        $hostFolder = Split-Path $Manifest.hostService -Parent
        $pack = Join-Path $(if ($hostFolder) { Join-Path $Root $hostFolder } else { $Root }) "apphost/packs/Microsoft.NETCore.App.Host.$rid"
        $hosts = @(if (Test-Path -LiteralPath $pack -PathType Container) {
            Get-ChildItem -LiteralPath $pack -Directory | ForEach-Object { Join-Path $_.FullName "runtimes/$rid/native/$hostFile" } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }
        })
        if ($hosts.Count -ne 1) {
            Add-Failure "$(Get-RelativePath $pack) has $($hosts.Count) application host(s) for $rid, expected one: rdc build makes no executable for $rid without it."
            continue
        }

        # the hex SHA-256 of "foobar" (AppHost.Placeholder)
        $placeholder = "c3ab8ff13720e8ad9047dd39466b3c8974e592c2fa383d4a3960714caef0c4f2"
        $text = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($hosts[0]))
        $at = $text.IndexOf($placeholder, [StringComparison]::Ordinal)
        if ($at -lt 0 -or $text.IndexOf($placeholder, $at + $placeholder.Length, [StringComparison]::Ordinal) -ge 0) {
            Add-Failure "$(Get-RelativePath $hosts[0]) does not have the placeholder for the program's assembly exactly once: it is not an application host rdc build can patch."
        }
    }
}

# (i) where rdc login signs in (PlatformPublish.ps1): platform-settings.json names all of the marketplace's three settings, or none:
# those of the variables, trimmed as the publish trims them. Values are not printed.
$SettingsFile = Join-Path $Root "platform-settings.json"
if (-not (Test-Path -LiteralPath $SettingsFile -PathType Leaf)) {
    Add-Failure "platform-settings.json is missing."
}
else {
    try {
        $marketplace = (Get-Content -LiteralPath $SettingsFile -Raw | ConvertFrom-Json).Configuration.CLI.Marketplace
        if ($AnyMarketplace) {
            if ($null -ne $marketplace) {
                $guid = [guid]::Empty
                foreach ($setting in "TenantId", "ClientId") {
                    if (-not [guid]::TryParseExact([string]$marketplace.$setting, "D", [ref]$guid)) { Add-Failure "platform-settings.json: the marketplace's $setting is not a GUID." }
                }
                if ([string]::IsNullOrWhiteSpace([string]$marketplace.Scope)) { Add-Failure "platform-settings.json: the marketplace's Scope is empty." }
            }
        }
        else {
            $given = [ordered]@{
                TenantId = ([string]$env:RDCORE_MARKETPLACE_TENANT_ID).Trim()
                ClientId = ([string]$env:RDCORE_MARKETPLACE_CLIENT_ID).Trim()
                Scope = ([string]$env:RDCORE_MARKETPLACE_SCOPE).Trim()
            }
            if (-not ($given.Values -ne "")) {
                if ($null -ne $marketplace) { Add-Failure "platform-settings.json has a marketplace, and no RDCORE_MARKETPLACE_* variable is set." }
            }
            else {
                foreach ($setting in $given.Keys) {
                    if (-not $given[$setting] -or [string]$marketplace.$setting -cne $given[$setting]) {
                        Add-Failure "platform-settings.json: the marketplace's $setting is not the value of its RDCORE_MARKETPLACE_* variable."
                    }
                }
            }
        }
    }
    catch {
        Add-Failure "platform-settings.json is not valid JSON."
    }
}

# (g) the root is for a user to find their way in: rdc as one file (hostService), the settings, the notices, and the components' folders. Everything
# else is in a subfolder. appsettings.json is rdc's own settings, which the generic host reads from the application's folder (AppHost's content root).
$RootFiles = @([string]$Manifest.hostService, "rdcore.json", "platform-settings.json", "appsettings.json") +
    $Required + @("THIRD-PARTY-NOTICES.txt", "THIRD-PARTY-NOTICES.json", "SOURCE.md", "release.json")
$RootFolders = @("Extensions", "Symbols", "RDCore.LanguageServer", "RDCore.Parsing", "runtime", "apphost", "Themes", "Logs")
foreach ($entry in Get-ChildItem -LiteralPath $Root -Force) {
    $expected = if ($entry.PSIsContainer) { $RootFolders } else { $RootFiles }
    if ($entry.Name -cnotin $expected) {
        Add-Failure "the platform root holds $(if ($entry.PSIsContainer) { 'a folder' } else { 'a file' }) '$($entry.Name)' that belongs in a subfolder."
    }
}

# (h) every first-party assembly in runtime/ is IL for any architecture (PlatformTarget in Directory.Build.props): a tree's rdc.dll runs under any machine's
# dotnet, and rdc build copies those assemblies into a program for any runtime. One built for the tree's architecture alone loads under no other dotnet.
# The components that start the platform may instead be compiled ahead of time (ReadyToRun, PlatformPublish.ps1) for the tree's own system, and for no
# other: code compiled for another system does not load. Such an image names its system in its machine, the architecture's machine combined with the
# operating system's value (the runtime's ReadyToRun format), and is an IL library.
function Get-ReadyToRunMachine([string]$Rid) {
    if (-not $Rid -or $Rid -ceq "any") { return $null }
    $os, $architecture = $Rid -split "-", 2
    $architectures = @{ "x64" = 0x8664; "arm64" = 0xAA64; "x86" = 0x014C; "arm" = 0x01C4 }
    $systems = @{ "win" = 0; "linux" = 0x7B79; "osx" = 0x4644; "freebsd" = 0xADC4 }
    if (-not $architectures.ContainsKey($architecture) -or -not $systems.ContainsKey($os)) { return $null }
    return $architectures[$architecture] -bxor $systems[$os]
}
$ReadyToRunMachine = if ($Manifest) { Get-ReadyToRunMachine ([string]$Manifest.rid) } else { $null }
$RuntimeFolder = Join-Path $Root "runtime"
foreach ($assembly in $Assemblies) {
    $stream = [IO.File]::OpenRead($assembly.FullName)
    try {
        $headers = [Reflection.PortableExecutable.PEReader]::new($stream).PEHeaders
        $flags = if ($headers.CorHeader) { $headers.CorHeader.Flags } else { 0 }
        $machine = $headers.CoffHeader.Machine
        $anyCpu = $machine -eq [Reflection.PortableExecutable.Machine]::I386 `
            -and ($flags -band [Reflection.PortableExecutable.CorFlags]::ILOnly) `
            -and -not ($flags -band [Reflection.PortableExecutable.CorFlags]::Requires32Bit)
        $inRuntime = $assembly.FullName.StartsWith($RuntimeFolder + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
        $readyToRun = -not $inRuntime -and $null -ne $ReadyToRunMachine -and [int]$machine -eq $ReadyToRunMachine `
            -and ($flags -band [Reflection.PortableExecutable.CorFlags]::ILLibrary)
        if (-not $anyCpu -and -not $readyToRun) {
            $what = if ($inRuntime) { "no other architecture's dotnet loads it, and rdc build copies it into programs for any runtime" }
                else { "it is neither IL for any architecture nor compiled ahead of time for $($Manifest.rid)" }
            Add-Failure "$(Get-RelativePath $assembly.FullName) is built for machine $machine alone (flags $flags): $what."
        }
    }
    finally {
        $stream.Dispose()
    }
}

if ($Failures.Count -gt 0) {
    Write-Host "Platform tree check FAILED for ${Root}:"
    # annotations surface the failures on the workflow run summary
    $prefix = if ($env:GITHUB_ACTIONS -eq "true") { "::error title=Test-PlatformTree::" } else { "  ❌ " }
    foreach ($failure in $Failures) { Write-Host "$prefix$failure" }
    exit 1
}

$summary = "RDCore $($Manifest.platformVersion) ($($Manifest.commit), $($Manifest.rid)): $($Assemblies.Count) first-party assemblies, $ExtensionCount extension(s)"
if ($RequireReleaseFiles) { $summary += ", $ReleaseFileCount files match release.json" }
Write-Host "✅ Platform tree OK: $summary."
exit 0
