using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace Meshia.MeshSimplification.Tests
{
    public class BoneWeightCostTests
    {
        [Test]
        public void PreprocessingCombinesPositiveDuplicatesOnlyOnReferencedVertices()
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

        [Test]
        public void DifferenceUsesBoneIdsAndAddsToZeroGeometryCost()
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

            Assert.That(factory.TryComputeMerge(new int2(0, 1), out var weightedPosition, out var cost), Is.True);
            Assert.That(cost, Is.EqualTo(.32f).Within(1e-6f));
            Assert.That(factory.ComputeBoneWeightCost(new int2(1, 0)), Is.EqualTo(cost).Within(1e-6f));

            factory.BoneWeightDifferenceCost = 0;
            Assert.That(factory.TryComputeMerge(new int2(0, 1), out var baselinePosition, out cost), Is.True);
            Assert.That(cost, Is.Zero);
            Assert.That(weightedPosition, Is.EqualTo(baselinePosition));
        }

        [Test]
        public void DifferenceIgnoresSlotOrderPaddingAndDuplicateIds()
        {
            using var positions = new NativeArray<float3>(2, Allocator.Temp);
            using var indices = new NativeArray<uint>(new uint[] { 0, 1, 1, 1, 0, 99 }, Allocator.Temp);
            using var weights = new NativeArray<float>(new[] { 2f, 1f, 1f, .5f, .5f, 0f }, Allocator.Temp);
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
