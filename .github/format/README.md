# C# formatting

From the repository root, using the .NET 10 SDK:

```sh
dotnet format .github/format/Format.csproj --verify-no-changes --severity warn
```

This checks the package's C# sources under `Editor`, `Ndmf`, and `Runtime`
against `.editorconfig` without a Unity install or license. The project is a
Roslyn formatting workspace, not a buildable Unity project. It enables a
representative set of Unity and optional integration symbols for style analysis;
it does not check every preprocessor configuration or validate Unity compilation.

On a PR, a failed formatting check also attempts to upload `dotnet-format.patch`.
The separate **C# Format Suggestions** workflow runs from the default branch. It
uses the failed run's patch only as data and posts suggestions for matching lines
in the current PR diff. Check the artifact for changes that cannot be posted
inline. Rules without an automatic fix still fail the format check.
