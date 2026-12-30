# Security policy

## Reporting a vulnerability

Please report vulnerabilities privately with a
[GitHub security advisory](https://github.com/oguzhanf/LabManager/security/advisories/new).
Do not open a public issue for a security problem.

Include the version, the steps to reproduce, and the impact you expect. You will get a reply as soon as
the maintainer can respond. Please allow time for a fix before you disclose the problem publicly.

## Scope

Lab Manager runs elevated and manages Hyper-V. Reports about the following are especially welcome:
privilege escalation through the state folder, job files or PowerShell modules, leaks of secrets or API keys,
bypass of the cleanup trust checks, of an access level or of the review of a change plan, and unconfirmed
destructive actions by the assistant.

Vulnerabilities in AutomatedLab, Hyper-V or Windows belong to those projects.

## Self-update and release signing

The app runs as administrator, so the update path is a security boundary. An update installs only if:

1. the download comes over HTTPS from github.com or GitHub's release storage hosts (every redirect is checked);
2. the SHA-256 of the MSI equals the value in the `.sha256` file; and
3. the `.sig` file holds a valid ECDSA P-256 signature over that SHA-256 digest, made with the private key
   that matches the public key built into the app (`src/LabManager.App/update-public-key.txt`).

Step 3 is what shows who made the installer. The `.sha256` comes from the same release as the MSI, so
anyone who can change the release can change both. If a file is missing, the key is missing or the
signature is bad, the app refuses to install and logs the reason. Downloads stay in an admin-only folder
under the state root.

Limits:

- The MSI is **not Authenticode-signed**. Windows SmartScreen warns when you run it by hand.
- The private signing key is held by the maintainer, outside this repository, protected with DPAPI. A thief
  could sign a malicious update. If the key is lost, installed copies cannot take later updates and users
  must install a new build by hand. Report a suspected key compromise as described above.
- A key change needs a new app build, because the public key is part of the app.
