# Meshia Mesh Simplification


- [English](#english)
- [日本語](#日本語)

[Documents](https://ramtype0.github.io/Meshia.MeshSimplification/)

## English
Mesh simplification tool/library for Unity, VRChat.

Based on Unity Job System, and Burst. 
Provides fast, asynchronous mesh simplification.

Can be executed at runtime or in the editor.

### Installation

### VPM

Add [my VPM repository](https://ramtype0.github.io/VpmRepository/) to VCC, then add Meshia Mesh Simplification package to your projects.


### How to use

#### NDMF integration

Attach `MeshiaMeshSimplifier` to your models.

You can preview the result in EditMode.


#### Use from C#

```csharp

using Meshia.MeshSimplification;

Mesh simplifiedMesh = new();

// Asynchronous API

await MeshSimplifier.SimplifyAsync(originalMesh, target, options, simplifiedMesh);

// Synchronous API

MeshSimplifier.Simplify(originalMesh, target, options, simplifiedMesh);

```

#### Measure surface error

```csharp
using Meshia.MeshSimplification;

var error = MeshSurfaceErrorMeasurer.Measure(originalMesh, simplifiedMesh);
// error.Rms, error.SampledMax
```

Pass readable meshes in the same local coordinate system. The result is an area-weighted bidirectional RMS and a sampled maximum (not a guaranteed upper bound), in mesh-local units. Only triangle geometry is compared; transforms and deformation are not applied. For multiple pairs, pass two equally sized, nonempty lists in corresponding order to `MeshSurfaceErrorMeasurer.MeasureBatch`.

The static methods complete their Burst jobs before returning. To chain the comparison with other jobs, pass a dependency to `ScheduleMeasure` and keep the mesh data and result alive until it completes. The result has `IsValid == false` if either input has no valid triangle surface.

```csharp
using Unity.Collections;
using UnityEngine;
using Meshia.MeshSimplification;

using var source = Mesh.AcquireReadOnlyMeshData(originalMesh);
using var destination = Mesh.AcquireReadOnlyMeshData(simplifiedMesh);
using var result = new NativeReference<MeshSurfaceErrorMeasurer.Measurement>(Allocator.TempJob);
var evaluator = new MeshSurfaceErrorMeasurer(Allocator.TempJob);
var handle = evaluator.ScheduleMeasure(source[0], destination[0], result);
evaluator.Dispose(handle).Complete();
var measurement = result.Value;
```

## 日本語

Unity、VRChat向けのメッシュ軽量化ツールです。
Unity Job Systemで動作するため、Burstと合わせて高速、かつ非同期で処理ができるのが特徴です。
ランタイム、エディターの双方で動作します。

### インストール

### VPM

[VPM repository](https://ramtype0.github.io/VpmRepository/)をVCCに追加してから、Manage Project > Manage PackagesからMeshia Mesh Simplificationをプロジェクトに追加してください。

### 使い方

#### NDMF統合

NDMFがプロジェクトにインポートされている場合、`MeshiaMeshSimplifier`が使えます。
エディターで軽量化結果をプレビューしながらパラメーターの調整ができます。

#### C#から呼び出す

```csharp

using Meshia.MeshSimplification;

Mesh simplifiedMesh = new();

// 非同期API

await MeshSimplifier.SimplifyAsync(originalMesh, target, options, simplifiedMesh);

// 同期API

MeshSimplifier.Simplify(originalMesh, target, options, simplifiedMesh);

```

#### 形状誤差を計測する

```csharp
using Meshia.MeshSimplification;

var error = MeshSurfaceErrorMeasurer.Measure(originalMesh, simplifiedMesh);
// error.Rms, error.SampledMax
```

同じローカル座標系の読み取り可能なメッシュを渡します。結果は面積で重み付けした双方向RMSとサンプル最大誤差（真の最大値の上限ではありません）で、単位はメッシュのローカル座標と同じです。三角形の形状だけを比較し、Transformや変形は適用しません。複数ペアは `MeshSurfaceErrorMeasurer.MeasureBatch` に、同じ件数の空でないリストを対応順に渡します。

静的メソッドはBurstジョブの完了を待ってから返ります。他のジョブとつなぐなら `ScheduleMeasure` に依存ハンドルを渡し、完了までメッシュデータと結果領域を保持します。どちらかのメッシュに有効な三角形の表面がなければ、ジョブの結果は `IsValid == false` になります。

### UV and vertex color quadrics

Set `MeshSimplifierOptions.UV0QuadricWeight` through `UV7QuadricWeight` and
`ColorQuadricWeight` independently. A positive weight includes that channel in
collapse placement and cost. All weights default to zero, disabling their contribution to placement and cost.
UVs and colors are always reconstructed from the original face predictions,
including at zero weight; the legacy interpolation switch only affects other
attributes. This requires attribute quadric storage even at zero weight. Weights apply per stored
component (including color alpha), in squared geometry units per squared
attribute unit. All present UV channels keep their original dimensions.
Large weights can prioritize attribute fidelity over shape.

The metric follows [Hoppe's appearance quadrics](https://hhoppe.com/proj/newqem/):
the original faces predict attribute values at a candidate position, and the
collapse fits those predictions by least squares. Matched seam wedges are
fitted independently at their shared position. Surviving unmatched wedges
contribute their own error to shared placement and candidate ranking, without
sharing attribute values. Locked geometry retains the existing boundary handling;
the ranking uses the free-attribute minimum at the locked position. These options
do not guarantee UV orientation or a bound on texel displacement. Normals,
tangents, bone weights, and blend shape interpolation are unchanged.

`ScaleAttributeCostsByMeshBounds` is off by default. When enabled, UV, vertex
color, and bone weight difference coefficients are multiplied by the squared
local-space bounding box diagonal measured once from the original valid
triangles. Imported bounds and unreferenced vertices do not affect the scale.

`ScaledTotalError` uses the squared diagonal and original valid triangle count
as budget multipliers, replacing the previous original vertex count factor.
This applies independently of the attribute-cost toggle and is a budget for
summed collapse costs, not a bound on surface distance. `AbsoluteTotalError`
continues to use the supplied budget as-is.
