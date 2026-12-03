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
