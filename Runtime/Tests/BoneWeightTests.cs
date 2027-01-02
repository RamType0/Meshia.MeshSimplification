using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace Meshia.MeshSimplification.Tests
{
    public class BoneWeightTests
    {
        [Test]
        public void PreprocessingCombinesDuplicatePositiveWeightsOnReferencedVertices()
        {
            using var discarded = new NativeBitArray(2, Allocator.Temp);
            discarded.Set(1, true);
            using var indices = new NativeList<uint>(Allocator.Temp);
            using var weights = new NativeList<float>(Allocator.Temp);
            foreach (var index in new uint[] { 7, 7, 4, 7, 9, 9, 4, 9 })
            {
                indices.Add(index);
            }
            foreach (var weight in new[] { 0f, .25f, .25f, .5f, 0f, .25f, .25f, .5f })
            {
                weights.Add(weight);
            }

            new CombineDuplicateBoneWeightsJob
            {
                VertexIsDiscardedBits = discarded,
                VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights,
            }.Execute();

            Assert.That(weights.AsArray().ToArray(), Is.EqualTo(new[] { 0f, .75f, .25f, 0f, 0f, .25f, .25f, .5f }));
            Assert.That(indices.AsArray().ToArray(), Is.EqualTo(new uint[] { 7, 7, 4, 7, 9, 9, 4, 9 }));
        }

        [TestCase(0f, 0f, .5f, .5f, 0f)]
        [TestCase(0f, .5f, .625f, .25f, .125f)]
        [TestCase(0f, 1f, .75f, .25f, 0f)]
        [TestCase(float.NaN, 0f, .5f, .5f, 0f)]
        [TestCase(float.NaN, .5f, .625f, .25f, .125f)]
        [TestCase(float.NaN, 1f, .75f, .25f, 0f)]
        public void MergeInterpolatesOnlyPositiveBoneWeights(float padding, float lerp, float first, float second, float third)
        {
            using var positions = new NativeArray<float3>(2, Allocator.Temp);
            using var indices = new NativeArray<uint>(new uint[] { 7, 7, 8, 7, 7, 9 }, Allocator.Temp);
            using var weights = new NativeArray<float>(new[] { padding, .5f, .5f, padding, .75f, .25f }, Allocator.Temp);

            new SimplifyJob
            {
                VertexPositionBuffer = positions,
                VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights,
            }.MergeBlendWeightAndIndices(0, 1, lerp);

            Assert.That(weights.ToArray(), Is.EqualTo(new[] { first, second, third, padding, .75f, .25f }));
            Assert.That(indices[0], Is.EqualTo(7u));
            Assert.That(indices[1], Is.EqualTo(lerp < 1f ? 8u : 9u));
            if (third > 0f)
            {
                Assert.That(indices[2], Is.EqualTo(9u));
            }
        }

        [TestCase(0f)]
        [TestCase(float.NaN)]
        public void MergeLeavesNoPositiveInfluencesUnnormalized(float padding)
        {
            using var positions = new NativeArray<float3>(2, Allocator.Temp);
            using var indices = new NativeArray<uint>(new uint[] { 7, 7, 7, 7 }, Allocator.Temp);
            using var weights = new NativeArray<float>(new[] { padding, padding, padding, padding }, Allocator.Temp);

            new SimplifyJob
            {
                VertexPositionBuffer = positions,
                VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights,
            }.MergeBlendWeightAndIndices(0, 1, .5f);

            Assert.That(weights.ToArray(), Is.EqualTo(new[] { 0f, 0f, padding, padding }));
        }

        [TestCase(false, 2f)]
        [TestCase(true, 8f)]
        public void CandidateUsesOptionalBoundsScalingForBoneWeights(bool scaleByBounds, float expectedCost)
        {
            using var positions = new NativeArray<float3>(2, Allocator.Temp);
            using var quadrics = new NativeArray<ErrorQuadric>(2, Allocator.Temp);
            using var border = new NativeBitArray(2, Allocator.Temp);
            using var edges = new NativeArray<int2>(new[] { new int2(0, 1) }, Allocator.Temp);
            using var indices = new NativeArray<uint>(new uint[] { 0, 1 }, Allocator.Temp);
            using var weights = new NativeArray<float>(new[] { 1f, 1f }, Allocator.Temp);
            using var candidates = new NativeArray<VertexMerge>(1, Allocator.Temp);
            using var inputCostScale = new NativeReference<InputMeshCostScale>(
                new InputMeshCostScale { DiagonalSquared = 4f, TriangleCount = 1 }, Allocator.Temp);
            new ComputeMergesJob
            {
                VertexPositionBuffer = positions,
                VertexErrorQuadrics = quadrics,
                VertexIsBorderEdgeBits = border,
                Edges = edges,
                VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights,
                BoneWeightDifferenceCost = 2f,
                UnorderedDirtyVertexMerges = candidates,
                InputCostScale = inputCostScale,
                ScaleAttributeCostsByMeshBounds = scaleByBounds,
            }.Execute(0);

            Assert.That(candidates[0].Cost, Is.EqualTo(expectedCost));
        }

        [Test]
        public void BoneWeightDifferenceAddsCostWithoutMovingTheMergePosition()
        {
            using var positions = new NativeArray<float3>(2, Allocator.Temp);
            using var borderBits = new NativeBitArray(2, Allocator.Temp);
            using var quadrics = new NativeArray<ErrorQuadric>(2, Allocator.Temp);
            using var indices = new NativeArray<uint>(new uint[] { 0, 1, 2, 3, 0, 1 }, Allocator.Temp);
            using var weights = new NativeArray<float>(new[] { .6f, .3f, .1f, .2f, .3f, .5f }, Allocator.Temp);
            var factory = new MergeFactory
            {
                VertexPositionBuffer = positions,
                VertexErrorQuadrics = quadrics,
                VertexIsBorderEdgeBits = borderBits,
                VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights,
                BoneWeightDifferenceCost = 2f,
            };

            Assert.That(factory.TryComputeSingleMerge(new int2(0, 1), out var weightedPosition, out var cost), Is.True);
            Assert.That(cost, Is.EqualTo(.32f).Within(1e-6f));
            Assert.That(factory.ComputeBoneWeightCost(new int2(1, 0)), Is.EqualTo(cost).Within(1e-6f));

            factory.BoneWeightDifferenceCost = 0;
            Assert.That(factory.TryComputeSingleMerge(new int2(0, 1), out var baselinePosition, out cost), Is.True);
            Assert.That(cost, Is.Zero);
            Assert.That(weightedPosition, Is.EqualTo(baselinePosition));
        }

        [Test]
        public void BoneWeightDifferenceIgnoresSlotOrderAndPadding()
        {
            using var positions = new NativeArray<float3>(2, Allocator.Temp);
            using var indices = new NativeArray<uint>(new uint[] { 1, 0, 1, 0, 1, 0 }, Allocator.Temp);
            using var weights = new NativeArray<float>(new[] { 0f, 2f, 2f, 0f, .5f, .5f }, Allocator.Temp);
            var factory = new MergeFactory
            {
                VertexPositionBuffer = positions,
                VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights,
                BoneWeightDifferenceCost = 1f,
            };

            Assert.That(factory.ComputeBoneWeightCost(new int2(0, 1)), Is.Zero);
            factory.VertexBlendWeightBuffer = default;
            factory.VertexBlendIndicesBuffer = default;
            Assert.That(factory.ComputeBoneWeightCost(new int2(0, 1)), Is.Zero);
        }
    }
}
