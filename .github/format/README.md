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
