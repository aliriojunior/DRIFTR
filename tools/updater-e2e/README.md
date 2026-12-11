# Updater end-to-end test

`Run-UpdaterE2E.ps1` exercises the whole in-app update path on a real Windows desktop, without a public release and
without touching the installed DRIFTR:

1. Builds two **harness** versions, 9.0.0 and 9.0.1, with `-p:DriftrUpdaterE2E=true`. That build flavor has no user
   interface: `App.OnStartup` hands over to `Services/Updates/UpdaterE2EHarness.cs`, which runs the product's own
   `UpdateChecker`, `UpdateService`, `UpdateFolder` and `UpdateLauncher` and writes what happened to a result file.
   It refuses to run unless `DRIFTR_DATA_ROOT` and `DRIFTR_UPDATE_E2E_RESULT` point to the test's own folder.
   The flavor cannot be combined with the public, Owner Preview or capacity builds (`ValidateUpdaterE2EBuild`), and the
   test-only environment variables do not exist in any other build.
2. Packages both with `Installer/DRIFTR.iss`, changing only identity and paths: AppId
   `{6E2B4C1A-91D7-4F3E-A5C8-2D7B0E9F4A13}`, folder `%LOCALAPPDATA%\Programs\DRIFTR-UpdaterE2E`, Start menu group,
   setup mutex and AppUserModelID. The real AppId, folder and data are never used.
3. Runs `tools/UpdaterE2E` (the driver), which:
   - signs a manifest with a throwaway ECDSA P-256 key that exists only in memory (its public half is given to the
     harness build only, never to the product);
   - serves a release feed on `127.0.0.1` (a stable release, a prerelease and a draft) whose download URL redirects;
   - installs 9.0.0 silently;
   - serves an installer with one byte changed and checks that it is rejected (`download-hash-mismatch`), deleted
     and never started;
   - serves the genuine installer and checks: the manifest verifies, the download carries the Internet-zone mark,
     Setup upgrades the same folder, DRIFTR reopens as 9.0.1 with `--after-update`, reports the update as installed,
     removes the downloaded installer, keeps the synthetic user data and device-identity file byte for byte, and no
     duplicate process remains;
   - plants a pending-update record for a version that never installed and checks that it is reported once;
   - uninstalls the harness and compares the real installation (registration, `DRIFTR.exe` hash, data folders)
     with the snapshot taken at the start.

The report is written to `artifacts\updater-e2e\<timestamp>\e2e-report.txt`.

## SmartScreen

A real update keeps the Internet-zone mark, so Windows SmartScreen asks the user before an installer without a
code-signing certificate runs. The default (unattended) run lets the harness remove the mark just before launch,
records that it did, and still checks that the mark had been written. To see the real prompt, run with `-Attended` in a
separate Windows account and answer SmartScreen by hand.

## Requirements

.NET 8 SDK, Inno Setup 6. Run from a normal (unelevated) PowerShell; the installers are per-user.
