# Platform build and release

**Machine** runs automatically on non-draft pull requests, including when marked ready.
Start it by hand for drafts. Never run its machine steps on a development PC.
The Windows 2022 job builds with VS 2022 and WDK 26100. It checks DLL imports, verifies both
INFs and catalogs both packages. The Windows 2025 jobs use Windows PowerShell 5.1 for the
certificate provider and Inno Setup 6 for the installer.

* Local ships an unsigned catalog. Only the service signs it after consent. The independent
  driver fixture signs a separate copy on the runner.
* StandIn uses a disposable test root, issuer and code-signing leaf. Only that test root stays
  trusted during the test. The production signer is unavailable to PRs. No installer from
  this workflow is distributed.
* The production layout is built separately from the machine build. The latter uses only the
  ROOT dummy INF and needs the machine-wide opt-in. The service tests require both the real
  Engine and the app's exit command. A job summary says when either is still a placeholder.
* A manual run also waits for 330 seconds of uptime on the Local runner to measure D3 and
  the extra cycle. The Phase 0 signing matrix remains available as a separate manual workflow.
* The build-only check in `tests/Machine/Check-Pins.ps1` can run locally from the repository
  root. It compiles synthetic hashes and tests file changes and forbidden markers without
  touching any drivers, keys, stores or services.

**Test build** is started by hand on main and works only while this repository is private. It gives
the owner a route B installer with the real driver for their own laptop. It is never published.
**Local.ps1** makes the same kind of installer on a PC, from the driver files of an earlier GitHub build.

## One-time release configuration

1. Wait until this repository is public to enable releases. GitHub's
   [required reviewers](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/review-deployments)
   need a public repository or an eligible paid plan (Enterprise for private repositories).
   Protect main, including edits to workflows, build scripts and installer sources. Create
   a GitHub environment named `release` and limit deployment to the main branch only.
   Make the owner a required reviewer and allow self-review so the sole maintainer can
   approve a run after checking its commit. Disable administrator bypass. Add a second
   reviewer when available. Only after setting these rules, add
   **environment secret** `RELEASE_ENABLED` with value `yes`. Never set it at repository scope.
   This switch prevents accidental runs with an automatically created environment. The actual
   security boundary is the environment protection and the review of the exact commit.
2. For Azure, create an Artifact Signing account and complete Public Trust identity validation.
   Create a Public Trust certificate profile. Register a dedicated Microsoft Entra application
   with a service principal. Give it only
   [Artifact Signing Certificate Profile Signer](https://learn.microsoft.com/en-us/azure/artifact-signing/tutorial-assign-roles)
   at the profile scope. Do not create a password or upload a certificate.
3. On that app, add a GitHub Actions federated identity credential for this repository and
   environment. The issuer is `https://token.actions.githubusercontent.com`, the audience
   is `api://AzureADTokenExchange`, and the default subject is
   `repo:OWNER/REPOSITORY:environment:release`. Use the exact subject from GitHub if the
   repository uses immutable IDs or a custom OIDC template. Never authorize a PR subject.
4. Set these variables on the release environment. Use the account's
   [regional signing endpoint](https://learn.microsoft.com/en-us/azure/trusted-signing/how-to-signing-integrations)
   and the names shown in Azure.

| Variable | Value |
|---|---|
| AZURE_CLIENT_ID | Entra application client ID |
| AZURE_TENANT_ID | Directory ID |
| AZURE_SUBSCRIPTION_ID | Subscription holding the account |
| GV_ENDPOINT | Regional HTTPS URI on codesigning.azure.net |
| GV_ACCOUNT | Artifact Signing account name |
| GV_PROFILE | Public Trust certificate profile name |

## Creating a draft

After all checks pass on the integrated commit, confirm its version in Directory.Build.props.
Dispatch **Draft release** on main, choose Azure for public signing or Local for an unsigned
fallback build, and review the commit before approving. Local requires the protected GitHub
environment only. There is no automatic route change. The Azure job uses OIDC, x64 SignTool,
the [Artifact Signing client](https://www.nuget.org/packages/Microsoft.ArtifactSigning.Client/1.0.151)
and Microsoft's RFC 3161 service. The archive SHA-256 in Signing.ps1 is checked before
extraction. Inno signs Setup and its embedded uninstaller with the same signer used for
the payload. A missing timestamp fails the build.

The release job checks the compiled route and three pins against the shipped package, scans for
machine markers, and creates a draft prerelease with GpuValetSetup.exe, SHA256SUMS.txt and
Contents.txt. The latter lists payload hashes, including the catalog. The public-only provenance
job must succeed before a public repository can create the draft. Verify the checksums and
signatures independently. Repeat the install and recovery matrix with a real Azure certificate
and on Windows 11 before publication. No workflow publishes the draft.

The notes for the release page are in `docs/releases`. Put the commit of the draft in place of `COMMIT` before publishing.

## Driver review

The Phase 0 checkout already had the new project and device property GUIDs, names and generic
NVIDIA matches. The two-second idle, 120-second early-boot delay for starts within five minutes,
15-second settling delay, function-zero cycle, fallback on unknown address and power-up on
system wake remain. A work callback can overlap another once it starts. An interlocked guard
now defers a colliding callback and protects the cycle count. D0 entry never waits on that guard
because the work item can itself be waiting for D0. The short timeout is recorded only after WDF
accepts it, so a failed update retains the previous timeout and can be tried at the next wake.
An idle-policy failure still leaves the device started. Diagnostic property writes are best
effort. A failed StopIdle gets no matching ResumeIdle and does not advance the counter.

The dummy devices demonstrate package installation and device restart on Server, not physical
slot power, battery savings, display routing, firmware behaviour, reboot trust or Windows 11 policy.
