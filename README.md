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
