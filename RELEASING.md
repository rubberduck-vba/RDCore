# Releasing RDCore

This is the maintainer runbook for publishing a **preview build** of the RDCore platform.

## What a release is

- A GitHub **prerelease** carrying an archive for each supported system, the release metadata of each archive, and `SHA256SUMS`, which covers them all.

  | System | RID | Archive | Release metadata | Built on |
  |---|---|---|---|---|
  | Windows x64 | `win-x64` | `rdcore-win-x64.zip` | `rdcore-win-x64.release.json` | `windows-latest` |
  | Windows on Arm | `win-arm64` | `rdcore-win-arm64.zip` | `rdcore-win-arm64.release.json` | `windows-11-arm` |
  | Linux x64 | `linux-x64` | `rdcore-linux-x64.tar.gz` | `rdcore-linux-x64.release.json` | `ubuntu-latest` |
  | macOS, Intel | `osx-x64` | `rdcore-osx-x64.tar.gz` | `rdcore-osx-x64.release.json` | `macos-15-intel` |
  | macOS, Apple silicon | `osx-arm64` | `rdcore-osx-arm64.tar.gz` | `rdcore-osx-arm64.release.json` | `macos-latest` |

  `win-arm64` and `osx-arm64` are optional: when one's build job fails, the release goes ahead without its archive and its metadata, the publish job warns about it, and the release notes leave it out. Every other system is required.

- Each archive is the **platform root** itself (`rdcore.json` at its top level), used as extracted. It is not an installer, and it is not a certified build. A Linux or macOS archive is a tar.gz, which keeps the executables' execute bit.
- The release metadata of an archive is the `release.json` it contains, named after the archive so that the metadata of every archive can sit side by side in one release.
- The file names are the same at every release. The version is inside: `platformVersion` in `rdcore.json`, and `version` in `release.json`, which is also the `.release.json` beside the archive.
- Release configuration, _framework-dependent_: users need the .NET 11 runtime for their architecture.
- Everything is built by the **Release** workflow, each archive on its own system, from a `v*` tag a maintainer pushes, or makes by publishing the release with its notes.

The same tag publishes the **RDCore.Runtime.Hosting** package to nuget.org, with the same version (see [The hosting package](#the-hosting-package)).

The version depends on what started the workflow:

| Trigger | Version | What it produces |
|---|---|---|
| tag `v0.1.0` | `0.1.0` | the release and the package |
| tag `v0.1.0-rc.1` | `0.1.0-rc.1` | the release and the package |
| **Run workflow** (dry run, run number 42) | `0.1.0-ci.42` | short-lived workflow artifacts, no release, no package on nuget.org |
| pull request #350 (release-related paths only) | `0.1.0-pr.350` | build and package; only the metadata is uploaded, no archive |

Whatever the suffix, the binaries carry `AssemblyVersion` `<VersionPrefix>.0` (e.g. `0.1.0.0`) and `InformationalVersion` `<version>+<commit sha>`; `rdcore.json` carries `platformVersion` (the version, without the `+<sha>`), `commit` and `rid`.

---

## One-time setup (before the first tag)

Do all three before pushing any `v*` tag.

### 1. The `release` environment

**Settings → Environments → New environment**, name it `release`, then **Configure environment**:

- **Deployment protection rules**: tick **Required reviewers** and add the maintainers who may approve a release.
  - Untick **Allow administrators to bypass configured protection rules**, so the approval can't be skipped.
  - **Prevent self-review** stops the person who pushed the tag from approving their own run: only tick it when a second maintainer is always available.
- **Deployment branches and tags**: choose **Selected branches and tags** → **Add deployment branch or tag rule** → ref type **Tag**, name pattern `v*` → **Add rule**. Add no branch rule.
- **Save protection rules**.

👉 Why first: when a job refers to an environment that doesn't exist, GitHub creates it on the spot, **with no protection at all**. The workflow's preflight therefore refuses a tag run unless it can read `release` and finds that it requires reviewers and restricts deployment branches and tags. If GitHub doesn't answer, the preflight fails too: re-run the job. It only warns when administrators can bypass the protection rules, so untick that yourself.

### 2. A tag ruleset for `v*`

**Settings → Rules → Rulesets → New ruleset → New tag ruleset**:

- **Ruleset name**: e.g. `Release tags`; **Enforcement status**: **Active**.
- **Bypass list**: the maintainers only (e.g. the **Repository admin** role, or a maintainers team). Do **not** add GitHub Actions, any other app, or deploy keys.
- **Target tags** → **Add target** → **Include by pattern** → `v*` (that is, `refs/tags/v*`).
- **Rules**: tick **Restrict creations**, **Restrict updates** and **Restrict deletions**.
- **Create**.

Only people on the bypass list can then create, move or delete a release tag, and no workflow token can mint one. With the environment's `v*` tag policy, only a maintainer's tag can reach the `release` environment.

### 3. NuGet trusted publishing for RDCore.Runtime.Hosting

The *publish-package* job stores no API key: NuGet's trusted publishing gives it a short-lived key, for this repository's `release.yml` running in the `release` environment only. On nuget.org, signed in as a user who can act for the account that is to own the package (that user, or an organization the user administers):

1. **Your account → Trusted Publishing → Add a policy**, of type **GitHub Actions**: repository owner `rubberduck-vba`, repository `RDCore`, workflow file `release.yml`, environment `release`. Pick as the policy's owner the account that is to own `RDCore.Runtime.Hosting`.
1. **The package id's owner.** The first push creates `RDCore.Runtime.Hosting` under the policy's owner; every later push must come from an owner of the id. If the `RDCore` prefix is reserved on nuget.org, the policy's owner must be one of the prefix's owners, or the first push is refused.
1. **The `NUGET_USER` variable**: on GitHub, **Settings → Secrets and variables → Actions → Variables**, a variable `NUGET_USER` holding the nuget.org user name of the user who created the policy (the profile name, not an email address), even when the policy's owner is an organization: *NuGet login* refuses the organization's name. Skip this if the organization already sets it for this repository.

If the job's *NuGet login* step fails, check the policy's details and `NUGET_USER` against this list first.

### Optional, later

- **Immutable releases** (**Settings → General → Releases → Enable release immutability**): published assets and their tag can no longer change, and `gh release verify` becomes available. Only turn this on after a clean rehearsal (e.g. a full `v0.1.0-rc.1` run): a tag name used by an immutable release can **never be reused**, even after deleting the release, so a botched first attempt would burn that version for good.
- **Require actions to be pinned to a full-length commit SHA** (**Settings → Actions → General**): every workflow in this repository pins its actions to a full SHA (with the version in a comment), so this policy can be turned on; it then rejects any new unpinned `uses:`.

---

## Where `rdc login` signs in

A release build takes it from three **Actions variables**, set on the organization (**Settings → Secrets and variables → Actions → Variables**) with this repository among those that can read them:

|Variable|Value|
|---|---|
|`RDCORE_MARKETPLACE_TENANT_ID`|The tenant people sign in to, a GUID.|
|`RDCORE_MARKETPLACE_CLIENT_ID`|The identifier of `rdc` in that tenant, a GUID.|
|`RDCORE_MARKETPLACE_SCOPE`|The one scope `rdc` asks for, with no white space in it.|

They are variables rather than secrets: whoever downloads `rdc` can read them.

`PlatformPublish.ps1` reads them from its environment and writes them in the platform's `platform-settings.json`, without any white space around them. With none set, the build has no marketplace to sign in to, and `rdc login` says so. With only some set, or a malformed value, the publish fails. `rdc` never reads these variables itself.

The release workflow gives them to every build except a pull request's. A fork's run reads the fork's own variables.

Once the variables exist, a [dry run](#dry-run) must show **This build has the marketplace to sign in to** in each build job's *Publish the platform tree* step: variables this repository cannot read look like none, and the run still passes.

---

## Cutting a release

1. **Dry run the commit you will tag** ([Dry run](#dry-run)), and check its archives. Some breakage only shows up on the release path: a package bump that the notices' exact-version overrides don't know yet, or a reworded log line the language-server smoke test waits for. A pull request only runs this workflow when it touches the paths it watches.
1. **Check the version.** `<VersionPrefix>` in `Directory.Build.props` is the single source of the version (e.g. `0.1.0`). If it needs to change, change it in a normal pull request first.
1. **Pick the tag.** It must be `v<VersionPrefix>` (e.g. `v0.1.0`) or `v<VersionPrefix>-<suffix>` for a candidate (e.g. `v0.1.0-rc.1`). The suffix becomes the SemVer prerelease part of the version.
1. **Tag a commit that is already on `main`**, ideally one whose _Build and Test_ run is green. Either way works:
   - **Push the tag.** The publish job creates a draft prerelease with the notes it writes. With `origin` pointing at `rubberduck-vba/RDCore`:

     ```sh
     git fetch origin
     git merge-base --is-ancestor <commit> origin/main && echo "on main"
     git tag -a v0.1.0 -m "RDCore 0.1.0" <commit>
     git push origin v0.1.0
     ```

   - **Or create the release first**, with its title and notes: **Releases → Draft a new release**, a new tag `v…` on `main`, **Set as a pre-release**, then **Publish release**, which makes the tag. The publish job uploads the assets to that release and leaves its title and notes as they are. The release is public from the start, without its assets until the publish job has run. A release you only save as a draft makes no tag: push the tag yourself, and the publish job fills that draft the same way.

1. **Let the prepare and build jobs run.** Open the run under **Actions → Release**. The prepare job resolves the version, checks the tag and the `release` environment, and writes the release notes (`tools/release/release-notes.template.md`). Then one build job per RID, each on its own system, runs the tests (the `linux-x64` one then packs `RDCore.Runtime.Hosting` and checks it with `tools/release/Test-HostingPackage.ps1`), publishes the platform tree (`PlatformPublish.ps1`, Release, that RID), writes `THIRD-PARTY-NOTICES.txt`, `THIRD-PARTY-NOTICES.json`, `SOURCE.md` and `release.json` into it (`tools/release/New-ThirdPartyNotices.ps1`, `New-ReleaseMetadata.ps1`), gates it (`Test-PlatformTree.ps1`), smoke-launches the language server on a copy (`Test-LanguageServerStartup.ps1`) and archives it (`New-ReleaseArchive.ps1`). There is nothing to approve until every build job has finished. A required one that fails stops the release; when an optional one (`win-arm64`, `osx-arm64`) fails, the run still reaches approval, without that archive.
1. **Review, then approve.** Once the required build jobs are green, the run pauses on the `release` environment. Before approving, open the prepare job: **Resolve version** must print `Version <version> (tag run: True)` with the version you meant, and **Write the release notes** prints the notes the release will carry. If an optional build job failed, approving releases the other systems only: the notes the prepare job printed still list its system, and the publish job takes that system's lines out. Then **Review deployments** → tick `release` → **Approve and deploy**, within 30 days (the build jobs' assets are kept that long on a tag run). Two jobs wait on `release`, *publish* and *publish-package* ([The hosting package](#the-hosting-package)): one approval lets both run.
   - **Tagged the wrong commit?** **Reject** the waiting deployment (**Review deployments** → **Reject**) before you delete or move the tag: runs for the same tag go one at a time, so the run the new tag starts waits behind this one. Should this run be approved after the tag has moved, its publish job stops without creating a draft.
1. **Let the publish job run.** It checks that the tag still points at the commit the build jobs built, and finds the tag's release: it goes on when there is none, or one with no assets, drafts included. It checks each build job's checksums and joins them into one `SHA256SUMS`, and attests the build provenance of every archive and `.release.json`. Then, when the tag has no release, it creates a **draft** prerelease; either way it uploads every asset to the tag's release. It publishes nothing: a draft stays a draft.
1. **If the publish job fails**, what to do depends on the step that stopped it. A re-run (**Re-run failed jobs**) waits for approval again.
   - **At *Find the tag's release*, saying the release already has assets**: if they are this version's, there is nothing to re-run. Otherwise delete each asset, keeping the release and its notes: `gh release delete-asset <tag> <asset> -R rubberduck-vba/RDCore --yes`, for each asset `gh release view <tag> -R rubberduck-vba/RDCore` lists. Then re-run. A publish job that stopped at or after *Create the draft prerelease* can leave a draft with some of its assets, and this is how its re-run stops.
   - **At *Find the tag's release*, saying the tag has more than one release**: it lists each one's id. Keep the one whose notes you want and delete the others, keeping the tag: `gh api -X DELETE repos/rubberduck-vba/RDCore/releases/<id>`. Then re-run.
   - **At *Check the tag still points at the built commit***: the tag was moved after the build. Don't re-run this run: the run the moved tag started builds and publishes it.
   - **Any other step**: re-run.
1. **Check the draft, then publish it.** Under **Releases**, the draft is marked **Pre-release** and carries every asset (see [What a release is](#what-a-release-is)). Download them, [verify](#verifying-a-release) them, and try each archive on a clean machine of its system. Then edit the draft (its notes too, if needed) and **Publish release**, or `gh release edit <tag> -R rubberduck-vba/RDCore --draft=false`. A release you created and published yourself is public from the start: check its assets the same way.

## Dry run

**Actions → Release → Run workflow** (on `main`) → **Run workflow**. It builds, tests and packages like a release, then uploads each RID's archive, its metadata and its `SHA256SUMS` as a short-lived workflow artifact (`release-assets-<rid>`), and the notes as another (`release-notes`). The checked `RDCore.Runtime.Hosting` package is a third (`hosting-package`). No tag, no release, nothing on nuget.org.

A dry run does not exercise the release itself (the release, the upload of its assets and the push to nuget.org): only a pushed tag does.

## The hosting package

`RDCore.Runtime.Hosting` is the package a host references to run a composed program. It holds the platform's own assemblies a host needs, and names the packages they use from nuget.org as its dependencies. It holds neither the parser (`RDCore.Parsing`) nor ANTLR, which only the parser uses, and neither does anything it brings in: the parser's grammars are third-party GPL code, which the grant of `NOTICE.md` (*Your projects are yours*) does not cover.

- **Checked at every build.** The `linux-x64` build job packs it once its tests pass, then `tools/release/Test-HostingPackage.ps1` checks it: the package's version, its files and the dependencies its nuspec names, then the closure a host's restore of it resolves. A package that holds or brings in the parser or ANTLR fails the build job, so nothing waits on approval. A pull request that touches the release plumbing runs the same check.
- **Pushed on approval.** The *publish-package* job waits on the `release` environment beside *publish*, and the same approval lets it run. It checks that the tag still points at the built commit, then pushes `RDCore.Runtime.Hosting` `<version>` to nuget.org, where it is listed once nuget.org has validated and indexed it (usually within the hour). It does not wait for *publish*: the package is public once nuget.org lists it, whether the release is a draft or published.
- **If it fails**: at *Check the tag still points at the built commit*, do not re-run it (the run the moved tag started pushes the package); at any other step, **Re-run failed jobs** (a re-run waits for approval again). A version nuget.org already has is skipped, so a re-run never pushes it twice. If *NuGet login* fails, check the [trusted publishing setup](#3-nuget-trusted-publishing-for-rdcoreruntimehosting).
- **A tag pushed before the nuget.org setup**: *publish* still releases, and *publish-package* fails at *NuGet login*, before anything reaches nuget.org. Do the [setup](#3-nuget-trusted-publishing-for-rdcoreruntimehosting), then **Re-run failed jobs** within 30 days, while the build job's package is kept.
- **A package with a flaw**: a version on nuget.org can be unlisted but never replaced or deleted. Unlist it on nuget.org (**Manage package → Listing**) and fix forward with a new tag.

---

## Verifying a release

Download the assets into an empty folder: every release uses the same file names.

**Checksums.** `SHA256SUMS` covers every archive and every `.release.json`. In Git Bash or on Linux:

```sh
sha256sum -c SHA256SUMS
sha256sum -c --ignore-missing SHA256SUMS   # when only some of the assets were downloaded
```

On macOS, `shasum -a 256 -c SHA256SUMS` does the same once every asset is downloaded.

In PowerShell (`True` means the hash matches):

```powershell
Get-Content .\SHA256SUMS | ForEach-Object {
    $hash, $name = $_ -split '  ', 2
    if (Test-Path $name) { '{0}: {1}' -f $name, ((Get-FileHash $name).Hash -eq $hash) }
}
```

**Provenance.** With the GitHub CLI:

```sh
gh attestation verify rdcore-win-x64.zip -R rubberduck-vba/RDCore --signer-workflow rubberduck-vba/RDCore/.github/workflows/release.yml --source-ref refs/tags/<tag>
```

The same goes for each archive (`rdcore-win-arm64.zip`, `rdcore-linux-x64.tar.gz`, `rdcore-osx-x64.tar.gz`, `rdcore-osx-arm64.tar.gz`) and each `.release.json`. This checks that the file was built by the Release workflow (`.github/workflows/release.yml`) of `rubberduck-vba/RDCore`, running for the tag `<tag>`. With `-R` alone, an attestation made by any workflow of the repository, on any branch, would pass.

**Per-file hashes.** Once extracted, `release.json` lists every file of the tree with its size and SHA-256 (except `release.json` itself and `SHA256SUMS`). In PowerShell (PowerShell 7 on Linux and macOS), this prints the path of every listed file that is missing or differs, then of every file that isn't listed (nothing means the tree matches `release.json`):

```powershell
$root = "$env:LOCALAPPDATA\RDCore\0.1.0"   # the folder the archive was extracted into
$release = Get-Content (Join-Path $root 'release.json') -Raw | ConvertFrom-Json
$listed = $release.files.path + 'release.json', 'SHA256SUMS'
$release.files | Where-Object { (Get-FileHash (Join-Path $root $_.path) -ErrorAction SilentlyContinue).Hash -ne $_.sha256 } | ForEach-Object path
Get-ChildItem $root -Recurse -File -Force -Name | ForEach-Object { $_.Replace('\', '/') } | Where-Object { $_ -notin $listed }
```

From a clone, `tools/release/Test-PlatformTree.ps1 -PlatformRoot <extracted folder> -ExpectedCommit <sha> -RequireReleaseFiles -AnyMarketplace` (PowerShell 7) runs the platform-tree gate the workflow uses, which also catches added files. The workflow also compares the marketplace with the build's [variables](#where-rdc-login-signs-in); `-AnyMarketplace` checks only its form, for when you don't have them. Running the platform writes nothing into its tree, so the check holds after it has run too.

**Immutable releases.** Once immutability is on:

```sh
gh release verify <tag> -R rubberduck-vba/RDCore
gh release verify-asset <tag> rdcore-win-x64.zip -R rubberduck-vba/RDCore
```

---

## After a release

- Once the release is published, make its version the only option of the **Version** dropdown in `.github/ISSUE_TEMPLATE/bug-report.yml`, so a bug report names the latest release.
- When work on the next version starts, bump `<VersionPrefix>` in `Directory.Build.props` in a normal pull request (e.g. `0.1.0` → `0.2.0`). Release candidates of the same version (`-rc.2`, …) don't need a bump.
- 👉 Mind the workspace version: `rdc` stamps each new workspace's `.rdproj` with its own version, and the language server has a guard (`WorkspaceService.LoadAsync`) meant to refuse a `.rdproj` whose version is greater than its own. That guard is currently a **no-op**: `ProjectFileLoader.LoadAsync` returns `project.WithUri(...)`, a record `with` that runs `ProjectFile`'s copy constructor, which re-stamps `Version` with the running server's own version, so the guard only ever compares the server with itself. A bump therefore breaks nothing today. The risk is latent: if the copy constructor is ever changed to keep `source.Version`, the guard starts working and rejects every `.rdproj` stamped `1.0.0` by builds before 0.1.0 (their assemblies were `1.0.0.0`; they are now `0.1.0.0`), and once `main` is bumped, the workspaces its prerelease builds (dry runs, pull request builds) create could no longer be opened by the last released language server.

## Withdrawing a release

There is no yank. To withdraw a release:

1. Edit it: start the title and the notes with **WITHDRAWN**, say why, and link to the release that fixes it.
1. Make sure **Set as a pre-release** is ticked and **Set as the latest release** is not.
1. Fix forward: tag a new version (`v0.1.1`, after bumping `<VersionPrefix>` in a pull request; or `v0.1.0-rc.2` for a candidate, which needs no bump).

Never delete or move a released tag: the attestation records it, and so do the release and anyone who downloaded it. The tag ruleset won't stop a maintainer, since those on its bypass list can still delete or move a tag; and with immutable releases the name could never be reused. Leave the assets in place so they can still be verified.

---

## What's in an archive

```
rdcore.json                  platform manifest: platformVersion, commit, rid, generatedUtc, entry points
release.json                 release metadata: version, runtime, launch, source, SHA-256 of every file
SOURCE.md                    where to get the corresponding source
NOTICE.md                    copyright, licence, third-party code, trademarks
LICENSE-GPLv3.md
THIRD-PARTY-NOTICES.txt      packages (RDCore.SDK included), third-party source compiled in, and their licences
THIRD-PARTY-NOTICES.json     the same, as data: what rdc build writes a built program's notices from
RDCore.CLI/                  rdc.exe (hostService)
RDCore.LanguageServer/       RDCore.LanguageServer.exe (langService)
RDCore.Parsing/              RDCore.ParseServer.exe (parseServer)
Extensions/                  extensionsDirectory
  RDCore.Diagnostics/        RDCore.Diagnostics.exe, extension.manifest.json
Symbols/                     <Library>.json: the libraries a project can reference (see NOTICE.md)
```

The executables are named for their system: `rdc.exe` and `RDCore.LanguageServer.exe` in the Windows archive, `rdc` and `RDCore.LanguageServer` in the Linux and macOS ones, and `rdcore.json` names them that way.

There is no `Logs/` folder: the platform writes its logs to its user's folders (below), and nothing into its own tree, so it can be extracted anywhere, `Program Files` included.

`release.json` (`"schema": 1`) is the machine-readable description of the release: `version`, `commit`, `rid`, `deployment` (`framework-dependent`), `sdk`, `protocols`, `runtime` (`Microsoft.NETCore.App` and its minimum version), `entryPoints` (same as `rdcore.json`), `launch.languageServer` (path, working directory, arguments), `source` (repository, tag, commit), and `files` (path, size and SHA-256 of every file, sorted by path).

`sdk` is the RDCore.SDK package the platform was built with: `{ "package": "RDCore.SDK", "version": "0.1.1-alpha" }`, for example. The version is the one the build resolved, as every component's `.deps.json` names it, and `Test-PlatformTree.ps1 -RequireReleaseFiles` fails a tree whose `release.json` has no `sdk`, names another package, or names another version.

`protocols` is the RDCore.SDK.Protocols package the platform ships with: `{ "package": "RDCore.SDK.Protocols", "version": "<version>" }`, for example. `Directory.Build.props` references it for every project but the generators, at its `RDCoreSdkProtocolsVersion`. The version is read the same way as the SDK's, from every component's `.deps.json`. `Test-PlatformTree.ps1 -RequireReleaseFiles` checks it like `sdk`. The two versions are independent: either package may be released without the other. An installer can read them from the `.release.json` published beside each archive, and offer only a release whose Protocols is compatible with its own.

## Known limitations

- **Unsigned.** On Windows, SmartScreen may warn about the executables, and Windows 11 _Smart App Control_ may block them. On macOS, Gatekeeper refuses to start a downloaded program that Apple has not notarized; `xattr -dr com.apple.quarantine <folder>` clears the quarantine of an extracted archive.
- **Framework-dependent.** The .NET 11 runtime (`Microsoft.NETCore.App`) for the archive's architecture must be installed; `release.json` records the minimum version.
- **64-bit only**: `win-x64`, `win-arm64`, `linux-x64`, `osx-x64` and `osx-arm64`. On Windows, what the process loads must be 64-bit too, and built for the archive's architecture: x64 for `win-x64`, Arm64 for `win-arm64`.
  - **UserForms** host Microsoft Forms 2.0, which needs **64-bit Office** (the 64-bit `FM20.DLL`); with 32-bit Office, a form fails to load.
  - A **`Declare`** statement's library must be a 64-bit DLL of that architecture.
  - **Office automation** (`CreateObject("Excel.Application")` and the like) needs the Office application installed.
- **No automation servers off Windows.** On Linux and macOS, a program that creates an object of an automation server (`CreateObject`, or `New` of a library's class such as `Scripting.Dictionary`) is told the platform has none (error 429). It can still be analyzed.
- **Logs** are written to the user's folders, `<Component>-<yyyyMMdd>.log` (`RDCORE_LOGS_DIRECTORY` overrides it): `%LOCALAPPDATA%\RDCore\Logs` on Windows, `$XDG_STATE_HOME/rdcore/logs` (`~/.local/state/rdcore/logs`) on Linux, `~/Library/Logs/RDCore` on macOS. Two versions of the platform running at once write to the same files.
- **Verbose logging.** The shipped `appsettings.json` files set `"TraceLevel": "Trace"` and `"Verbose": true`: logs grow quickly, and verbose messages may contain relatively sensitive information such as document locations, symbol names and execution stack traces.
