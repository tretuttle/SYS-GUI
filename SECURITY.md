# Security policy

## Supported versions

Security fixes go into the newest release. Older releases do not get separate fixes, so update before you report a problem.

## Report a vulnerability

[Report it privately on GitHub](https://github.com/tretuttle/SYS-GUI/security/advisories/new). Do not open a public issue, a discussion, or a pull request for it.

Include:

- the SysHub version and the Windows build
- whether SysHub, or the tool that it started, was elevated
- how the Sysinternals tools are installed
- the steps or the code that show the problem
- what an attacker gains

The maintainer replies in the private report.

If GitHub does not show you the private form, open a bug report that asks only for a private contact. Leave the details out of it.

## In scope

SysHub runs administrative tools and can run elevated, so these matter most:

- a standard user, or a process that is not elevated, that gets SysHub to run code or write files with administrator rights
- another user or a remote computer that can use the SysHub named pipe
- SysHub running an executable that is neither in its tool catalog nor in the manifest of the Sysinternals Store package, or arguments that escape their quoting
- a setup program, an MSI, or a release workflow that lets someone replace or tamper with the shipped files

[docs/SECURITY.md](docs/SECURITY.md) describes the threat model, the controls for each boundary, and the known limits.

## Out of scope

- Vulnerabilities in the Sysinternals tools or in Windows. [Report those to Microsoft](https://msrc.microsoft.com/create-report).
- Attacks that need administrator rights to begin with.
- The SmartScreen warning for the unsigned installers. It is expected.
