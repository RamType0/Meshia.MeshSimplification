# Meshia C# Coding Guidelines

[日本語](coding-guidelines.ja.md)

See [`.editorconfig`](../.editorconfig) for formatting and naming rules that can be checked automatically. Keep unrelated formatting and renaming out of PRs that change functionality.

## Automation and tooling

Prefer C# for new automation and tooling logic, including scripts run by GitHub Actions. Use C# rather than introducing Python or another language for custom logic when C# can reasonably do the job. Inline shell scripts are fine for coordinating steps and calling tools, even if they take several lines. Prefer C# based on what the script does, not how long it is.

## Naming

- When vertices play different roles, use names that distinguish those roles. For example, prefer `survivingGeometryVertex` (the vertex that remains after the collapse) and `absorbedGeometryVertex` (the vertex merged into it) over `vertex1` and `vertex2`.

## XML documentation

When documenting a method, use `///` XML documentation comments, even for private methods. Not every method needs a comment. Prioritize preconditions, return value semantics, and side effects that aren't clear from the name or types. When passing a native container, you don't need to state who disposes of it every time. Document disposal when it might surprise the caller, such as when a method calls `Dispose` on a container it receives as an argument.

## Other guidelines

- If the same check appears in several places and should stay the same across them, extract it into a method with a name that explains what it checks. Don't force similar checks to share an implementation if they may change independently.
- Write conditions that directly express what you want to test. For example, to check whether every pair of corresponding components differs between two Unity.Mathematics `int3` values, `math.all(a != b)` makes the intent clearer than `!math.any(a == b)`.
