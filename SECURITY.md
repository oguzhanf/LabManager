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

## Other programs of the user

The app runs as administrator. The profile of the user, the environment variables and the user's part of the
registry can be changed by every program that the user starts. So they do not decide what the app runs or
believes:

- **Environment variables.** At its start, the app takes those of the computer, so `PATH` has no folder of the user.
  From the user it only keeps his name, the places of his profile and of temporary files, and the settings for a
  proxy. Everything that the app starts inherits this. The app also leaves the folder that it was started in.
- **The profile.** The worker, the jobs and every other PowerShell process of the app work with a profile of the
  app, in a folder below the state folder. AutomatedLab and the modules that it uses read, change and delete files
  in the profile, load programs from it, and keep a log there that can contain passwords of labs. When AutomatedLab
  runs without the app, and also in version 0.1, that log is in `%APPDATA%\WindowsPowerShell\PSFramework\Logs`.
  Delete the files in that folder if somebody else could read them.
- **Temporary files, the log of the app and the files of the map's browser** are in the state folder, which only
  administrators can read and change.
- **Connections.** The app and its jobs trust a server only because of a root certificate of the whole computer, not
  because of one that only the user has. A company that looks into encrypted connections has to install its certificate
  for the whole computer. The proxy is the one of the user. It only passes on what is encrypted.
- **Programs of Windows** are started with their full path.
- **ssh** reads no settings of the user or the computer, and knows only the host keys that the app has pinned.
  A session opens in the console window of Windows, not in Windows Terminal, which has its settings in the
  profile.
- **The map** takes its browser only from the installation for all users. When there is none, the app draws a
  simpler map.
- **Accounts for guests**, with their passwords, are in a file of the state folder that is also encrypted for the
  user. Version 0.1 kept them in the Credential Manager of Windows, where every program of the user can read them.
  A newer version takes them over at its first start and deletes them there.
- **Settings and conversations of the assistant, the update setting and the list of ISOs** are in the state
  folder, separately for each user. Version 0.1 kept them in `%LOCALAPPDATA%\LabManager`. They are copied
  once, at the first start of a newer version. After that you can delete the old folder. The model server of that
  version only counts when you say so: the Assistant page names its address and asks.
- **Lab definitions, lab sources and the machine folder.** No job uses one of them while the account of the user can
  change it without administrator rights. Capabilities shows it and has a plan that protects the folder.
- **Settings that decide what may run.** When you look into the state folder with Explorer, all of your programs can
  change it from then on. So Lab Manager then sets these aside, tells you, and you choose again: the access levels, the
  source of modules, the lab folders, the server of the assistant and the pinned SSH host keys. A program that used its
  rights and then took them away again leaves no trace, so better read this folder as administrator, for example in a
  terminal.
- **The worker.** The app only talks to a worker that has administrator rights as well.
- **Plan jobs** work only with the state folder of the app, whatever their command line says.

## PowerShell modules

AutomatedLab and other modules run with administrator rights, and the app installs them with these rights
too. So neither depends on files or settings that every program of the user can change.

**Loading.** Every PowerShell process of the app looks for modules only in the folders of Windows and in
Program Files, never in the Documents folder of the user.

**Installing.** The commands of PowerShell for this use programs, sources and settings that every program of the user can
change, also while they run. So the app installs modules itself:

- Modules come from one source: the PowerShell Gallery (`https://www.powershellgallery.com/api/v2`), or
  another one that the user chooses in Settings. The choice is kept in the state folder, which only
  administrators can change. Changing it needs Labs at Manage.
- The sources that are registered in the user's PowerShell are only offered as choices, and only those with
  an https address. The app reads that list as plain text. When the PowerShell Gallery is not in it, which a
  company usually does on purpose, the app installs nothing before the user has chosen a source.
- The review of every installation shows the address, and each module with the version that comes from there. Exactly
  these are installed.
- The app tells you when there is a newer version of AutomatedLab. It installs one only when you have reviewed that.
- The app downloads the packages into its memory, over the connections described above, and compares each with the
  hash that the source has named. Then it unpacks them into Program Files. It installs nothing when a package is not what it
  should be, or needs a module that was not in the review.
- For some roles, AutomatedLab gets modules on this computer while a job runs. In jobs, `Find-Module`, `Save-Module`
  and `Install-Module` ask the app, which does the same as above. The log of the job says what came from which
  address. The other commands of PowerShell for modules and packages do nothing in jobs.
- The folder for lab sources is downloaded the same way, from AutomatedLab's repository on GitHub.

Limits:

- The app does not check who made a module, because most of AutomatedLab is not signed. It trusts the source
  that was chosen and the encrypted connection to it.
- Not every source names a hash. Then only the connection protects what comes from it.
- A script that you run on the host uses PowerShell's own commands.
- `Get-InstalledModule` and `Uninstall-Module` do not know the modules that the app has installed. To remove a version,
  delete its folder in `%ProgramFiles%\WindowsPowerShell\Modules`.
