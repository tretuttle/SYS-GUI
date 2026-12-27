# Release SysHub

This guide is for a maintainer with write access. You push a tag, a workflow builds and tests the files and attaches them to a draft release, and you check the draft before you publish it. Run the commands from the repository root in PowerShell 7, with the [GitHub CLI](https://cli.github.com/) signed in.

The examples use `v1.0.0`. A prerelease tag has a suffix, such as `v1.1.0-rc.1`, and needs its own changelog section.

Release files come only from the **Release** workflow. Never attach or share a build from your own PC. Its `SysHub.exe` and `SysHub.UI.dll` contain the path of your Windows profile folder, and nothing attests where it came from.

## Check that you may ship the Windows App SDK

The setup program, the MSI, and the ZIP all contain Windows App SDK files. SysHub builds against the stable version `2.7.2`. Section 3 of the `license.txt` in its packages allows you to distribute the files that they place next to an application, under conditions. [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md#windows-app-sdk-license) lists them. The license of an experimental version does not allow a release at all.

The workflow stops if a change brings back such a version. After the build and the tests, and before any file leaves the runner, it runs:

```powershell
.\.github\scripts\Assert-Redistributable.ps1
```

The check reads `obj\project.assets.json`, which a build or a restore writes, so build the project first. It fails while NuGet resolves any Windows App SDK package to a version that is not stable, including the packages that another package brings in. Run it before you tag, because the workflow takes much longer to tell you the same thing.

A stable version is not proof on its own. When you move to another one, read its `license.txt` in `%USERPROFILE%\.nuget\packages\microsoft.windowsappsdk.winui`.

## Prepare the release commit

1. Set the new version in each file that the build does not stamp:

   | File | What to change |
   | --- | --- |
   | `native/syshub-runner/resources/syshub.rc` | `FILEVERSION`, `PRODUCTVERSION`, `FileVersion`, and `ProductVersion` |
   | `native/syshub-runner/resources/syshub.manifest` and `app.manifest` | The `version` of the first `assemblyIdentity` |
   | `native/syshub-runner/Cargo.toml` | `version`. Then run `cargo check` in `native\syshub-runner` to update `Cargo.lock`. |
   | `SysinternalsHub.csproj` | `Version`, `AssemblyVersion`, and `FileVersion` |
   | `Services/RunnerProtocol.cs` | `UiVersion` |
   | `tests/SysinternalsHub.Tests/RunnerProtocolTests.cs` | The version that `Hello_RequestAndReply_RoundTripMatchesProtocolRs` expects |
   | `Installer/SysHub.Msi/SysHub.Msi.wixproj` and `Installer/SysHub.Bootstrapper/SysHub.Bootstrapper.wixproj` | `AppVersion` |

   `Scripts/Test-Docs.ps1` and `Scripts/Build-Release.ps1` fail if any of these version fields disagree. `SettingsPage.xaml.cs` reads the version from the built assembly.

2. In `CHANGELOG.md`, change the heading of the top section to the version and today's date, for example `## [1.0.0] - 2026-01-31`. Add a link for that version at the end of the file, if there is none yet.
3. Check the version and the release notes that the workflow will use:

   ```powershell
   .\.github\scripts\Get-ReleaseInfo.ps1 -Tag v1.0.0 | Format-List
   ```

4. Merge the commit into `main` and wait for CI to pass.

`Version` is a Windows version number. It has four numbers and no suffix, so `v1.1.0-rc.1` and `v1.1.0` both build as `1.1.0.0`. The MSI accepts an upgrade to the same version.

## Rehearse

Start the workflow by hand to build, test, and package everything without a tag:

```powershell
gh workflow run release.yml -f tag=v1.0.0
gh run watch <run-id> --exit-status
```

The first command prints the address of the new run, which ends in the run ID. To list the IDs of recent runs, use `gh run list --workflow release.yml`.

Prepare the release commit first. Without a dated changelog section for the version, the run stops at the step **Read the version and check the changelog**, before the build.

A manual run uploads nothing. It builds and tests the files, and it installs and removes SysHub with both installers on its runner. It creates no artifact, no attestation, and no release, so it does not prove the steps after that. If the Windows App SDK check fails, the run ends there.

## Tag

```powershell
git switch main
git pull --ff-only
git tag -a v1.0.0 -m "SysHub 1.0.0"
git push origin v1.0.0
```

The **Release** workflow then runs two jobs:

1. **Build and test** checks the changelog, runs the C# and Rust tests, and builds the files with `Scripts/Build-Release.ps1`. It then builds an older installer pair from the staged files and runs `.github/scripts/Test-Installers.ps1`, which installs, upgrades, repairs, starts `SysHub.exe --no-ui --no-tray`, and removes SysHub with both installers on its runner. It fails if `SysHub.exe` does not carry the version of the tag, if an installer or runner check fails, or if the Windows App SDK check fails.
2. **Attest and draft the release** checks the files against `SHA256SUMS.txt`, creates the build provenance attestations, and creates the draft.

The first job passes the files to the second one as a workflow artifact. In a public repository, anyone who is signed in to GitHub can download that artifact for one day, before you publish the draft.

## Check the draft

1. Note the commit of the tag, download the files into an empty folder, and go to that folder:

   ```powershell
   $commit = git rev-parse 'v1.0.0^{commit}'
   gh release download v1.0.0 --dir "$env:TEMP\syshub-v1.0.0"
   Push-Location "$env:TEMP\syshub-v1.0.0"
   ```

   You should have `SysHubSetup-x64.exe`, `SysHub-x64.msi`, `SysHub-portable-x64.zip`, and `SHA256SUMS.txt`.

2. Compare the checksums. Every line should end in `True`:

   ```powershell
   Get-Content SHA256SUMS.txt | ForEach-Object {
   	$hash, $name = $_ -split '  ', 2
   	"$name $((Get-FileHash $name).Hash -eq $hash)"
   }
   ```

3. Verify the attestations, and then return to the repository root, where the later commands must run. Each verification should report success. `--source-digest` rejects a file that was built from another commit:

   ```powershell
   Get-ChildItem -File | ForEach-Object { gh attestation verify $_.FullName --repo tretuttle/SYS-GUI --source-digest $commit }
   Pop-Location
   ```

4. Start and use SysHub on a clean Windows PC or virtual machine. The workflow tests install, upgrade, repair, removal, and `SysHub.exe --no-ui --no-tray` on its runner; it does not start the WinUI window or install the Sysinternals Suite.
5. Read the release notes on the draft.

## Publish

```powershell
gh release edit v1.0.0 --tag v1.0.0 --verify-tag --draft=false
```

`--verify-tag` stops the command if the tag no longer exists, but `gh` ignores it without `--tag`. Without this check, GitHub creates a missing tag from the default branch, and the release can then name a commit that the workflow never built.

Immutable releases are turned on for this repository, so publishing locks the tag and the files. You can still edit the title and the release notes.

Then start the next section of `CHANGELOG.md` with an `## [Unreleased]` heading.

Never move or reuse a tag after you publish it. Fix a bad release with a new patch version.

## When the workflow fails

Read the failed step first:

```powershell
gh run view <run-id> --log-failed
```

| What failed | What to do |
| --- | --- |
| "is not a release tag" | Delete the tag and push one that looks like `v1.0.0` or `v1.1.0-rc.1`. |
| "CHANGELOG.md has no notes under a heading" | Add the dated section, merge it, and tag again. |
| "SysHub.exe is stamped" | Update `syshub.rc`, merge the change, and tag again. |
| "already has a draft" | Delete the draft with `gh release delete v1.0.0 --yes`. Then run `gh run rerun <run-id> --failed`. |
| "already has a published release" | Do not delete it. The tag name of a deleted published release cannot be used again. Release the fix under a new version. |
| "The releases could not be listed" | Run `gh run rerun <run-id> --failed`. |
| "but these files were built from" | The tag moved during the run. Use the run that the new tag started. |
| "These files may not leave the build machine" | Move `SysinternalsHub.csproj` to a stable Windows App SDK, merge the change, and tag again. |
| "MSI install", "Setup install", or one of the two uninstall steps | Read the logs that the step printed. In an MSI log, the action that failed ends with "Return value 3". Fix the installer, merge the change, and tag again. |
| A Rust test that passed in CI | Run `gh run rerun <run-id> --failed` once. The integration tests depend on timing. If the test fails again, treat it as a bug. |
| Attestation, or the draft release | Delete a partial draft with `gh release delete v1.0.0 --yes`, which keeps the tag. Then run `gh run rerun <run-id> --failed`. |
| The build files have expired | Run `gh run rerun <run-id>` to repeat both jobs. |

A rerun uses the commit that the tag pointed to when the run started. If the fix needs a new commit, and nothing is published yet, delete the draft and the tag before you push the tag again. A new run does not replace an old draft:

```powershell
gh release delete v1.0.0 --yes
git push origin --delete v1.0.0
git tag --delete v1.0.0
```
