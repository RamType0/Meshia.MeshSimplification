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
            Assert.That(factory.TryComputeSingleMerge(edge, out var optimized, out var cost), Is.True);
            Assert.That(optimized.x, Is.EqualTo(.5f).Within(1e-6f));
            Assert.That(cost, Is.EqualTo(.5f).Within(1e-6f));
            Assert.That((appearance[0] + appearance[1]).Predict(optimized), Is.EqualTo(-.25f).Within(1e-6f));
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
