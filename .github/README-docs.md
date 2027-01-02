# Documentation publishing

Build Docs publishes a single GitHub Pages artifact with three independently
generated DocFX sites. The site root follows the release marked Latest on
GitHub, `pre-release/` follows the most recently published prerelease, and
`main/` follows the workflow's main commit. The navbar switches between them.
Each site keeps its own search index.

Pushes to main and successful Build Release runs on main rebuild all three.
For releases published or edited outside Build Release, run **Actions → Build
Docs → Run workflow** on main. Pull requests only build and check their own
documentation; they do not publish.

The workflow selects the latest stable .NET SDK and DocFX by default and logs
both versions. If an upstream change breaks the build, run Build Docs manually
on main with `dotnet-version` and/or `docfx-version` set to the exact versions
from a successful run. No deployment occurs unless all three sites pass.

API metadata generation remains source-only and tolerates compilation diagnostics
because Unity assemblies are not installed. The build checks the generated
entry page, search index and cross-reference map, plus local API pages and
anchors linked by the English and Japanese C# getting-started guides.
