# Security Policy

## Supported versions

| Version | Supported |
| ------- | --------- |
| 1.5.x (beta) | ✅ |
| 1.2.x (beta) | ⚠️ critical fixes only |
| < 1.2   | ❌ |

## Reporting a vulnerability

**Do not open a public issue** for a security problem.

Report it privately via GitHub: go to the **Security** tab of this repository
→ **Report a vulnerability**. Describe the issue, the affected version, and
steps to reproduce if you can.

Your report will be acknowledged, investigated, and fixed in a new release.
Please allow reasonable time for a fix before disclosing publicly.

## Scope notes

This app intentionally performs privileged operations (uninstalling apps,
deleting leftover files and registry keys, managing startup entries and
services, force-killing processes). Those actions always require user
confirmation. Cleanup and leftover removal are guarded by `PathGuard`, skip
junctions/symlinks, and back up registry keys, scheduled tasks and services
before removing them. Core Windows processes and services under the Windows
folder are never touched. A report is most useful when it shows a way to bypass
those guards, to get code executed with higher privileges, or to delete or
modify files outside what the user chose.
