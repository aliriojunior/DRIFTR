# In-app updater and release signing

DRIFTR 2.2.0 can download and install a newer public release from inside the app. This document covers how it works,
what it does and does not prove, and the release owner's signing workflow.

## What the user sees

- DRIFTR checks GitHub for a newer stable release at startup (as 2.0.1 and later always did), and on demand from
  **Settings → Check for updates**.
- The update window shows the installed and available versions, the download size and the release notes (English or
  Portuguese, following the app language). Actions: **Download and install**, **Remind me later** (24 hours), and
  **Cancel download** while it downloads. Nothing is ever forced.
- The download runs in the background; sessions keep running. When it is verified, **Install and restart** asks for
  confirmation and says how many sessions will close. DRIFTR then closes normally (sessions are saved and stopped the
  same way as on exit), starts Setup, and Setup reopens DRIFTR when the upgrade has finished.
- If another DRIFTR window from the same installation is open, installation waits until it is closed.
- At the next start DRIFTR reports whether the update was installed. If it was not (Setup was cancelled, failed or
  was interrupted, or SmartScreen was declined), it says so and links to the release page for a manual download.
- When an update cannot be installed automatically (a build not running from its registered installation folder,
  a release without a valid signed manifest, or a data folder on a redirected path), the window offers the release
  page instead.
- The Owner Preview never looks for, offers or installs public updates.

## Verification chain

| Step | Check |
|---|---|
| Release feed | `api.github.com/repos/aliriojunior/DRIFTR/releases`; drafts and prereleases ignored; only versions newer than the running one. |
| Assets | `DRIFTR-Setup-<version>.exe` and `driftr-update-manifest.json`, each present exactly once, state `uploaded`, URL exactly `https://github.com/aliriojunior/DRIFTR/releases/download/<tag>/<name>`. Other assets are ignored. |
| Transport | HTTPS on the default port to `github.com`, `objects.githubusercontent.com` and `release-assets.githubusercontent.com` only; redirects followed by DRIFTR (at most 5), each one re-checked; 30 s without data or 30 min in total aborts. |
| Manifest | ECDSA P-256 / SHA-256 signature by a key embedded in the app, over `DRIFTR-UPDATE-MANIFEST-V1\n` + payload. Exact JSON shape; product, channel `stable`, repository, version = release tag, installer name, size (≤ 200 MB) and SHA-256 must all match. |
| Download | Streamed to `<name>.partial` in `%LOCALAPPDATA%\DRIFTR\Updates`, size capped while streaming, SHA-256 computed while streaming, then marked with the Internet zone (Mark of the Web) and renamed. Any mismatch deletes the file. |
| Folder | The data root and `Updates` must not be junctions or symbolic links; names are fixed, never taken from the network as paths. Stale `.partial` files, old installers and logs older than 30 days are removed. |
| Launch | The installer is opened with sharing that forbids writes, hashed again from that same handle, and started through the Windows shell while the handle stays open, so it cannot be swapped between check and start. |

### Integrity is not publisher identity

The signed manifest proves that the installer is byte-for-byte the one the release owner signed with the offline
update key. It does **not** make the installer Authenticode-signed: DRIFTR has no code-signing certificate. Windows
therefore still shows SmartScreen ("Windows protected your PC" / unknown publisher) the first times a new installer is
run, and the app tells users that. DRIFTR never removes the Mark of the Web, never suppresses SmartScreen and never
asks for elevation (Setup is per-user; UAC is unaffected).

## Signing keys

- Tool: `tools/UpdateSigning` (build: `dotnet build tools\UpdateSigning\UpdateSigning.csproj -c Release`;
  executable `tools\UpdateSigning\bin\Release\net8.0-windows\driftr-update-signing.exe`).
- Key store: `%USERPROFILE%\DRIFTR-update-signing\`, outside every Git working tree (the tool refuses a store inside
  one). Each key is a DPAPI blob bound to the release owner's Windows account (`<id>.p8.dpapi`) plus its public key
  (`<id>.pub`). The private key is never written in clear text and is never committed.
- Two keys are embedded in the app (`Services/Updates/UpdateTrust.cs`):
  - `driftr-update-2026-a`: the signing key in use;
  - `driftr-update-2026-b`: the standby key, so a lost or compromised key `a` can be replaced in a later release
    without leaving installed copies unable to update.

### One-time: back up both keys, then take `b` offline

```powershell
$tool = 'C:\DRIFTR-Desktop-v2.2.0\tools\UpdateSigning\bin\Release\net8.0-windows\driftr-update-signing.exe'
$store = "$env:USERPROFILE\DRIFTR-update-signing"
& $tool export-backup --store $store --id driftr-update-2026-a --out E:\driftr-update-2026-a.pem
& $tool export-backup --store $store --id driftr-update-2026-b --out E:\driftr-update-2026-b.pem
```

`E:` stands for removable media kept offline. Each backup is encrypted with a passphrase of at least 16 characters
(PBKDF2-SHA256, 1,000,000 iterations, AES-256); keep the passphrase in a password manager, separate from the media.
After both backups are verified (`import-backup` into a scratch store, then `public-key` must print the same value),
delete `driftr-update-2026-b.p8.dpapi` from the store so the standby key exists only offline.

A DPAPI blob is readable only by the same Windows user on the same machine profile: a reinstall or a new PC needs the
backup.

### Every release

1. Build and hash the installer (`Installer\Build-Installer.ps1`).
2. Write the release notes, at most 4000 characters each, to two UTF-8 text files (English and Portuguese).
3. Sign and verify:

   ```powershell
   & $tool sign --store $store --id driftr-update-2026-a --installer artifacts\installer\DRIFTR-Setup-2.2.0.exe `
       --version 2.2.0 --notes-en notes-en.txt --notes-pt notes-pt.txt --out artifacts\installer\driftr-update-manifest.json
   & $tool verify --manifest artifacts\installer\driftr-update-manifest.json --id driftr-update-2026-a `
       --public-key (& $tool public-key --store $store --id driftr-update-2026-a) --installer artifacts\installer\DRIFTR-Setup-2.2.0.exe
   ```

4. Create the GitHub release `v2.2.0` (not a prerelease) and upload **both** `DRIFTR-Setup-2.2.0.exe` and
   `driftr-update-manifest.json`. A release without the manifest still appears in the app, but only as a link to the
   release page.
5. Publish the SHA-256 on the website as before.

### If a key is lost or exposed

- Lost `a` (store gone): restore it from the backup with `import-backup`.
- Exposed `a`: stop using it. Restore `b` from the offline backup, sign the next release with `b`, and ship in that
  release a new embedded key pair that replaces `a` (and a new standby). Installed copies trust `b` already, so they
  update to that release; once updated, they no longer trust `a`.
- Releases signed with an exposed key cannot be revoked in copies that are not updated; that is why the private key
  stays on one account, encrypted, with an offline standby.

## Test-only build flavor

`-p:DriftrUpdaterE2E=true` builds a headless harness used by `tools/updater-e2e`. Only that flavor reads
`DRIFTR_UPDATE_TEST_FEED_PORT`, `DRIFTR_UPDATE_TEST_PUBLIC_KEY`, `DRIFTR_UPDATE_TEST_UNINSTALL_KEY` and
`DRIFTR_UPDATE_E2E_RESULT`; the public and Owner Preview builds do not contain that code, and
`Installer\Test-InstallerDefinition.ps1` fails if any of those names appear in a release payload.
