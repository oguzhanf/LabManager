# Contributing

Thanks for your interest in Lab Manager.

1. Open an issue first for larger changes, so we can agree on the approach.
2. Fork, then create a branch for one change.
3. Build and test before you open a pull request:

   ```powershell
   dotnet build LabManager.slnx -c Debug
   dotnet test LabManager.slnx --no-build
   ```

4. Keep changes focused. Match the style of the code around them. Add or update tests for behaviour changes.
5. Do not commit machine-specific data: host names, IP addresses of your network, user names, keys, ISO
   names that contain product keys, or exported lab files. Use neutral names such as `contoso`, `lab1` and
   `192.168.100.0/24` in tests and docs.
6. Security problems: do not open a public issue. See [SECURITY.md](SECURITY.md).

By contributing, you agree that your contribution is licensed under the MIT license.

## Builds on GitHub

GitHub builds every push to a branch: the solution, the sample build and all test projects, as administrator on
Windows Server. That takes two to three minutes.

```powershell
git push origin my-branch
tools/wait-for-build.ps1   # waits for the last commit, then shows what 'gh run view' shows
```

- The annotations at the end have the totals of each test project, and the messages of failed tests and of the compiler.
- A newer push to the same branch cancels the older build.
- More jobs take longer, so they only run when the message of the last commit asks for them:
  - `[install]` installs and updates AutomatedLab from the PowerShell Gallery, and sets up what else it needs, the way
    the app does.
  - `[live]` runs the tests that need a real Hyper-V host. `.github/scripts/live.ps1` puts on the machine what they need.
    `[networks]`, `[folders]` and `[labs]` run only those for the networks, the folders or the labs of a host.
  - `[connection]` changes the connection of the machine itself. `[live]` leaves this out, because GitHub loses the
    machine for a while.
  - `[deploy]` installs the app, and builds, uses and removes real labs in its window. It downloads Windows Server for that
    and takes up to three hours. `[deploy Domain]` and `[deploy OldIso]` run only one of its two labs.
    `.github/scripts/deploy.ps1` has what it does.

To see the app, ask for pictures in the message of the last commit. GitHub keeps them for three days, and the
annotations have the command that downloads them.

| In the message | Pictures |
|---|---|
| `[pictures]` | The main pages with sample data, light and dark |
| `[pictures Home LabDetail:lab1]` | Only these pages |
| `[pictures Labs Labs=View]` | This page while the area Labs is at View |
| `[forms]` | Forms filled in, and the review that follows each. `tools/sample-forms.ps1` has the list |
| `[forms rule nat Dark]` | Only these forms, dark instead of light |

`.github/workflows/build.yml` has the jobs, and `.github/scripts/build.ps1` has what they do.
