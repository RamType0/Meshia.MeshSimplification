# Mesh simplification performance CI

The **Mesh simplification performance** workflow measures the public synchronous `MeshSimplifier.Simplify` API for the two grid cases and `MeshSimplifier.SimplifyBatch` for all 16 meshes in Akane's PC FBX, without combining meshes. It runs the same harness in two separate Unity projects on one runner, baseline first, then candidate. The two grids differ by the presence of a UV chart seam. All cases use the same explicit settings and a 25% triangle target per mesh. Model import, mesh selection, source construction, and destination clearing are untimed. Five warmups with synchronous Burst compilation precede 15 timed samples.

The workflow runs a separate comparison for each editor in the repository Actions variable `UNITY_SUPPORTED_VERSIONS` (a JSON array of exact Unity versions), plus `2022.3.22f1`, the editor version used by the VRChat SDK. Each comparison uses the same editor for both revisions and uploads an artifact named for that editor.

On eligible same-repository PRs, the workflow compares the PR base SHA and the tested merge commit. You can also run the workflow manually against a baseline ref (default `main`); the selected workflow ref supplies the candidate. Use only trusted refs for manual runs.

For fork PRs targeting the default branch, a maintainer with Write access or higher must **Approve** the current head in a PR review (the same approval gate as licensed Unity tests). The workflow compares the verified base SHA with the exact reviewed fork head, and only runs if the three-dot PR diff touches a benchmark path. A new head needs a fresh approval. This route uses the harness from the trusted default-branch workflow revision, not the fork; use a trusted manual run to test changes to the benchmark harness itself. Unapproved forks do not run licensed benchmarks. Benchmark results do not change the required Unity test status.

The job summary shows each median and the change in elapsed time; the artifact retains raw samples and Unity test output. Eligible PRs also get one updatable `github-actions[bot]` comment with all available comparisons from that run attempt and a link to the full output. A separate job updates the comment only if the PR is still open at the measured head, and older runs cannot replace a newer published result. Missing Unity comparisons are called out rather than copied from a previous attempt. Push and manual runs do not post comments. The workflow does not impose a slowdown threshold. Use repeated baseline-versus-itself runs to estimate noise before drawing conclusions from small differences. Compare shape errors at similar output triangle counts; the workflow does not impose an error threshold. The avatar case measures simplification only, not the complete avatar processing pipeline.

## Akane fixture — CC0 1.0

- Source: [茜犬 / Akane by 山野重工赤山派閥独立支部](https://booth.pm/ja/items/8861598). The publisher explicitly lists the PC FBX under [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/).
- `Akane.fbx` is the unmodified `PC_akane.fbx` from `Akane_1.1_patch.zip` → `Akane 1.1 patch.unitypackage`, not the FBX from the 1.0 archive. SHA-256: `6dc8bfd74835e482f625a6a27843d2780a898153fef5a0a51de060bfe476e926`.
- `Akane.fbx.meta` retains the patch's Unity Humanoid mapping, clears external material references, and disables material and animation clip imports. No textures, shaders, SDKs, or distribution archives are staged. The FBX has no embedded texture images.
- Both projects receive the same FBX and importer settings under `Assets/MeshPerformance/`. The `.github/` tree is excluded from the embedded Meshia package and release ZIP. The workflow does not download the fixture from BOOTH or upload it with the measurement artifacts. Meshia's MIT license is unchanged.

The C# fixture records raw samples in JSON. `Compare.cs` runs as a .NET 10 file-based app and uses only the .NET standard libraries to validate the two reports and format the GitHub summary; it does not need to launch Unity again.
## Surface error

After the last timed sample, each mesh is compared with its own simplified output in mesh-local units. Each nondegenerate triangle contributes three deterministic interior samples, weighted by triangle area. Each sample is measured against the nearest point anywhere on the corresponding mesh's triangle surface, in both directions. RMS takes the square root of the mean of the two directional mean squared distances; each direction pools the area-weighted samples across all meshes in that workload. The sampled maximum is the largest observed distance in either direction, not an exact Hausdorff distance.

These metrics measure undeformed geometry only, not UVs, shading, skinning, blend shapes, or rendering quality. The grid workloads use a different geometric scale from Akane; compare values within the same workload, not across workloads.
