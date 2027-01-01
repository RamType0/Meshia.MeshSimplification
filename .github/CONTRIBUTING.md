# Contributing to Meshia Mesh Simplification

[日本語](CONTRIBUTING.ja.md)

Bug reports, improvements to usage documentation, new tests, and code fixes are all welcome. Even without a code change, sharing steps to reproduce an issue or a before-and-after comparison helps.

## Bug reports and suggestions

First, check [Issues](https://github.com/RamType0/Meshia.MeshSimplification/issues) to see whether the topic has already been raised. When reporting a bug, include as much of the following as you can:

- Your Meshia and Unity versions, plus the NDMF or Modular Avatar versions if relevant.
- Where the problem occurs (for example, in the editor preview, during an avatar build, or when using the C# API), the minimal steps to reproduce it, and what you expected versus what happened.
- For problems with simplification results, describe the input mesh and include the target and actual triangle counts and relevant settings such as boundary preservation. Add screenshots or error logs if they help show the problem.

Do not attach paid assets or avatars or meshes that cannot be redistributed. Use a minimal mesh that you can share instead. If you are proposing a major change to the public API or simplification algorithm, it helps to open an issue to discuss the goal and expected impact before implementing it.

## Local development

This repository is a Unity package, not a Unity project.

1. Set up a Unity project for testing and place a working copy of this repository under its `Packages/` directory. If Meshia is already installed through VCC or another tool, remove that copy from the test project to avoid having the same package installed twice.
2. Add [Ram.Type-0's VPM repository](https://ramtype0.github.io/VpmRepository/) to ALCOM or VCC and let that tool resolve the test project's package dependencies.

## Code changes

See the [coding guidelines](coding-guidelines.md) when making code changes.

## Branches and releases

Open pull requests from short-lived branches into `main`. It is the integration branch for reviewed changes that pass CI, not the latest stable release. Merging does not publish a package.

To publish, run **Build Release** manually. Select the ref for the candidate and enter the full SHA of the commit that passed CI as `tested_commit`. The workflow stops if the selected ref no longer points to that commit. The version in `package.json` determines the tag and whether the GitHub release is a preview (e.g. `4.0.0-pre.2`) or stable (e.g. `4.0.0`). The workflow then updates the VPM repository.

Create a maintenance branch only when an older stable series needs a patch (for example, `release/3.3` from the `3.3.1` tag). Bring fixes that also apply to the next release back to `main`.

## Pull requests

Keep changes small enough to review. In the PR description, explain why you are making the change, describe any findings that CI doesn't show, and note what you couldn't verify. Link any related issues.

- **Bug fixes:** When possible, add a regression test that fails before the fix and passes afterward.
- **Simplification quality:** Compare before and after using the same input and settings, and record both the target and actual triangle counts. For visual comparisons, match the actual triangle counts as closely as possible and point out the affected areas (such as open boundaries, UV seams, or skinning).
- **Performance:** If the PR discusses a speed improvement or regression, include before-and-after results measured under the same conditions and enough detail to reproduce the comparison.
- **NDMF and UI:** Check the affected workflows (such as previewing or building an avatar) and include screenshots if the appearance changes.
