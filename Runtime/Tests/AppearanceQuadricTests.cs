using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace Meshia.MeshSimplification.Tests
{
    public class AppearanceQuadricTests
    {
        [Test]
        public void AccumulatedQuadricMatchesDirectLeastSquares()
        {
            var a = Sample(1f, new float4(1f, 0f, 0f, .2f));
            var b = Sample(2f, new float4(0f, 2f, 0f, .5f));
            var c = Sample(3f, new float4(0f, 0f, 1f, .9f));
            var position = new float3(.3f, .2f, .6f);

            var combined = (a + b) + c;
            float attribute = combined.Predict(position);
            float expectedAttribute = (a.Predict(position) + 2f * b.Predict(position) + 3f * c.Predict(position)) / 6f;
            Assert.That(attribute, Is.EqualTo(expectedAttribute).Within(1e-6f));

            float expectedError = Error(a, position, attribute) + Error(b, position, attribute) + Error(c, position, attribute);
            Assert.That(combined.PositionError.ComputeError(position), Is.EqualTo(expectedError).Within(1e-6f));
            Assert.That((a + (b + c)).PositionError.ComputeError(position), Is.EqualTo(expectedError).Within(1e-6f));
        }

        [Test]
        public void AttributeErrorChangesTheOptimalMergePosition()
        {
            using var positions = new NativeArray<float3>(new[] { float3.zero, new float3(1f, 0f, 0f) }, Allocator.Temp);
            using var border = new NativeBitArray(2, Allocator.Temp);
            var positionQuadric = new ErrorQuadric(new float4(1f, 0f, 0f, 0f), 1f) +
                new ErrorQuadric(new float4(0f, 1f, 0f, 0f), 1f) +
                new ErrorQuadric(new float4(0f, 0f, 1f, 0f), 1f);
            using var geometry = new NativeArray<ErrorQuadric>(new[] { positionQuadric, default }, Allocator.Temp);
            using var appearance = new NativeArray<AppearanceQuadric>(new[]
            {
                Sample(2f, new float4(0f, 0f, 0f, 0f)),
                Sample(2f, new float4(1f, 0f, 0f, -1f)),
            }, Allocator.Temp);
            var factory = new MergeFactory
            {
                VertexPositionBuffer = positions,
                VertexErrorQuadrics = geometry,
                VertexIsBorderEdgeBits = border,
                AppearanceQuadrics = appearance,
            };
            var edge = new int2(0, 1);
            Assert.That(factory.TryComputeSingleMerge(edge, out var baseline, out _), Is.True);
            Assert.That(baseline, Is.EqualTo(float3.zero));

            factory.AppearanceComponentCount = 1;
            factory.AppearanceCostWeights = new FixedList512Bytes<float> { 0f };
            factory.AppearanceCostMultiplier = 1f;
            Assert.That(factory.TryComputeSingleMerge(edge, out var zeroWeightPosition, out var zeroWeightCost), Is.True);
            Assert.That(zeroWeightPosition, Is.EqualTo(baseline));
            Assert.That(zeroWeightCost, Is.Zero);
            Assert.That((appearance[0] + appearance[1]).Predict(zeroWeightPosition), Is.EqualTo(-.5f));
            factory.AppearanceCostWeights = new FixedList512Bytes<float> { 1f };
            Assert.That(factory.TryComputeSingleMerge(edge, out var optimized, out var cost), Is.True);
            Assert.That(optimized.x, Is.EqualTo(.5f).Within(1e-6f));
            Assert.That(cost, Is.EqualTo(.5f).Within(1e-6f));
            Assert.That((appearance[0] + appearance[1]).Predict(optimized), Is.EqualTo(-.25f).Within(1e-6f));
        }

        [TestCase(0f, 0f)]
        [TestCase(0.25f, 1f)]
        [TestCase(1f, 4f)]
        public void CostWeightDoesNotChangeAttributePrediction(float weight, float expectedCost)
        {
            var first = Sample(1f, float4.zero);
            var second = Sample(1f, new float4(0f, 0f, 0f, 2f));
            using var appearance = new NativeArray<AppearanceQuadric>(new[] { first, second }, Allocator.Temp);
            var factory = new MergeFactory
            {
                AppearanceQuadrics = appearance,
                AppearanceComponentCount = 1,
                AppearanceCostWeights = new FixedList512Bytes<float> { weight },
                AppearanceCostMultiplier = 2f,
            };
            var error = factory.AddAppearanceError(default, 0, 1);
            Assert.That(error.ComputeError(float3.zero), Is.EqualTo(expectedCost));
            Assert.That((first + second).Predict(float3.zero), Is.EqualTo(1f));
        }

        [Test]
        public void AppearanceJobFitsEveryPresentUvComponentIndependently()
        {
            using var positions = new NativeArray<float3>(new[]
            {
                float3.zero, new float3(1f, 0f, 0f), new float3(0f, 1f, 0f),
            }, Allocator.Temp);
            using var triangles = new NativeArray<int3>(new[] { new int3(0, 1, 2) }, Allocator.Temp);
            using var vertexTriangles = new NativeParallelMultiHashMap<int, int>(1, Allocator.Temp);
            vertexTriangles.Add(0, 0);
            using var uv0 = new NativeArray<float4>(new[] { new float4(1f), new float4(1f), new float4(1f) }, Allocator.Temp);
            using var uv7 = new NativeArray<float4>(new[] { new float4(7f), new float4(7f), new float4(7f) }, Allocator.Temp);
            using var quadrics = new NativeArray<AppearanceQuadric>(3, Allocator.Temp);
            var dimensions = new FixedList64Bytes<int> { 0, 1, 0, 0, 0, 0, 0, 0, 2 };
            new ComputeAppearanceQuadricsJob
            {
                Positions = positions,
                Triangles = triangles,
                VertexTriangles = vertexTriangles,
                UV0 = uv0,
                UV7 = uv7,
                Quadrics = quadrics,
                Dimensions = dimensions,
                ComponentCount = 3,
            }.Execute(0);

            Assert.That(quadrics[0].Weight, Is.EqualTo(1f));
            Assert.That(quadrics[0].Predict(float3.zero), Is.EqualTo(1f));
            for (int component = 1; component < 3; component++)
            {
                Assert.That(quadrics[component].Weight, Is.EqualTo(1f));
                Assert.That(quadrics[component].Predict(float3.zero), Is.EqualTo(7f));
            }
        }

        [TestCase(1f, 5f)]
        [TestCase(100f, 50000f)]
        public void CostScaleUsesOnlyValidFacesAndScalesQuadratically(float scale, float expectedDiagonalSquared)
        {
            using var positions = new NativeArray<float3>(new[]
            {
                float3.zero, new float3(2f, 0f, 0f) * scale, new float3(0f, 1f, 0f) * scale,
                new float3(1000f), new float3(-1000f), new float3(5000f),
            }, Allocator.Temp);
            using var triangles = new NativeArray<int3>(new[]
            {
                new int3(0, 1, 2), new int3(0, 3, 1), new int3(0, 4, 1),
            }, Allocator.Temp);
            var normal = new float3(0f, 0f, 1f);
            using var normals = new NativeArray<float3>(new[] { normal, normal, float3.zero }, Allocator.Temp);
            using var discarded = new NativeBitArray(3, Allocator.Temp);
            discarded.Set(1, true);
            using var result = new NativeReference<InputMeshCostScale>(Allocator.Temp);
            new MeasureInputMeshCostScaleJob
            {
                Positions = positions,
                Triangles = triangles,
                TriangleNormals = normals,
                DiscardedTriangles = discarded,
                Result = result,
            }.Execute();

            Assert.That(result.Value.TriangleCount, Is.EqualTo(1));
            Assert.That(result.Value.AttributeMultiplier, Is.EqualTo(expectedDiagonalSquared));
            Assert.That(result.Value.ScaleErrorBudget(.25f), Is.EqualTo(.25f * expectedDiagonalSquared));
            Assert.That(new InputMeshCostScale { DiagonalSquared = 5f, TriangleCount = 2 }.ScaleErrorBudget(.25f),
                Is.EqualTo(2.5f));
        }

        [Test]
        public void SharedCollapseFitsSurvivingUnmatchedWedgesAtBothEndpoints()
        {
            using var parents = new NativeList<int>(Allocator.Temp);
            foreach (int parent in new[] { 0, 1, 0, 1, 4, 5, 6, 7, 0, 1 })
            {
                parents.Add(parent);
            }
            using var triangles = new NativeArray<int3>(new[]
            {
                new int3(0, 1, 4), new int3(9, 8, 7), // Disappearing faces; the second pair has no surviving references.
                new int3(1, 5, 6), // Only the incoming wedge keeps the first pair alive.
                new int3(2, 6, 5), new int3(3, 5, 7), new int3(3, 7, 6),
            }, Allocator.Temp);
            using var geometryFaces = new NativeParallelMultiHashMap<int, int>(triangles.Length * 3, Allocator.Temp);
            using var wedgeFaces = new NativeParallelMultiHashMap<int, int>(triangles.Length * 3, Allocator.Temp);
            for (int face = 0; face < triangles.Length; face++)
            {
                for (int corner = 0; corner < 3; corner++)
                {
                    int wedge = triangles[face][corner];
                    geometryFaces.Add(parents[wedge], face);
                    wedgeFaces.Add(wedge, face);
                }
            }

            using var positions = new NativeArray<float3>(parents.Length, Allocator.Temp);
            using var locks = new NativeBitArray(parents.Length, Allocator.Temp);
            using var versions = new NativeList<int>(parents.Length, Allocator.Temp);
            versions.Resize(parents.Length, NativeArrayOptions.ClearMemory);
            using var merges = new NativeMinPriorityQueue<VertexMerge>(Allocator.Temp);
            using var seenWedges = new NativeHashSet<int>(8, Allocator.Temp);
            var xPenalty = new ErrorQuadric(new float4(1f, 0f, 0f, 0f), 1f);
            var geometry = new ErrorQuadric[parents.Length];
            geometry[0] = xPenalty + new ErrorQuadric(new float4(0f, 1f, 0f, 0f), 1f) +
                new ErrorQuadric(new float4(0f, 0f, 1f, 0f), 1f);
            using var geometryQuadrics = new NativeArray<ErrorQuadric>(geometry, Allocator.Temp);
            var appearance = new AppearanceQuadric[parents.Length];
            appearance[0] = Sample(2f, float4.zero);
            appearance[1] = Sample(2f, new float4(1f, 0f, 0f, 0f));
            appearance[2] = new AppearanceQuadric { Weight = 1f, PositionError = new ErrorQuadric(new float4(1f, 0f, 0f, -3f), 1f) };
            appearance[3] = new AppearanceQuadric { Weight = 1f, PositionError = new ErrorQuadric(new float4(1f, 0f, 0f, -5f), 1f) };
            appearance[8] = Sample(2f, float4.zero);
            appearance[9] = Sample(2f, new float4(1f, 0f, 0f, -100f));
            using var appearanceQuadrics = new NativeArray<AppearanceQuadric>(appearance, Allocator.Temp);
            var queue = new GeometryMergeQueue
            {
                Triangles = triangles,
                VertexContainingTriangles = wedgeFaces,
                GeometryParents = parents,
                GeometryVersions = versions,
                GeometryLocked = locks,
                GeometryFaces = geometryFaces,
                VertexMerges = merges,
                Factory = new MergeFactory
                {
                    VertexPositionBuffer = positions,
                    VertexErrorQuadrics = geometryQuadrics,
                    AppearanceQuadrics = appearanceQuadrics,
                    AppearanceComponentCount = 1,
                    AppearanceCostWeights = new FixedList512Bytes<float> { 1f },
                    AppearanceCostMultiplier = 1f,
                },
            };

            queue.Enqueue(0, 1, seenWedges);

            Assert.That(merges.TryDequeue(out var merge), Is.True);
            // Geometry + matched pair + two unmatched wedges: x² + x² + (x - 3)² + (x - 5)².
            Assert.That(merge.Position, Is.EqualTo(new float3(2f, 0f, 0f)));
            Assert.That(merge.Cost, Is.EqualTo(18f));
        }

        static AppearanceQuadric Sample(float weight, float4 prediction) =>
            new AppearanceQuadric { Weight = weight, MeanPrediction = prediction };

        static float Error(AppearanceQuadric sample, float3 position, float attribute)
        {
            float residual = attribute - sample.Predict(position);
            return sample.Weight * residual * residual;
        }
    }
}
