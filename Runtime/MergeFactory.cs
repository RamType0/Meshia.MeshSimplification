using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Profiling;
namespace Meshia.MeshSimplification
{
    struct MergeFactory
    {
        public NativeArray<float3> VertexPositionBuffer;
        public NativeArray<uint> VertexBlendIndicesBuffer;
        public NativeArray<float> VertexBlendWeightBuffer;
        public float BoneWeightDifferenceCost;
        public NativeArray<ErrorQuadric> VertexErrorQuadrics;
        public NativeArray<AppearanceQuadric> AppearanceQuadrics;
        public int AppearanceComponentCount;
        public FixedList512Bytes<float> AppearanceCostWeights;
        public float AppearanceCostMultiplier;

        internal readonly bool HasAppearanceCosts
        {
            get
            {
                for (int component = 0; component < AppearanceComponentCount; component++)
                {
                    if (AppearanceCostWeights[component] > 0f)
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        public NativeBitArray VertexIsBorderEdgeBits;
        public NativeBitArray PreserveBorderEdgesBoneIndices;
        public bool PreserveBorderEdges;

        internal readonly bool IsVertexPreserved(int vertexIndex) => VertexIsBorderEdgeBits.IsSet(vertexIndex) &&
            (PreserveBorderEdges || MeshSimplifier.VertexHasPreserveBorderEdgesBoneIndices(vertexIndex,
                VertexPositionBuffer.Length, VertexBlendIndicesBuffer, VertexBlendWeightBuffer,
                PreserveBorderEdgesBoneIndices));

        [BurstCompile]
        static class ProfilerMarkers
        {
            public static readonly ProfilerMarker TryComputeSingleMerge = new(nameof(TryComputeSingleMerge));
        }

        public bool TryComputeSingleMerge(int2 vertices, out float3 position, out float cost)
        {
            using (ProfilerMarkers.TryComputeSingleMerge.Auto())
            {
                var q = VertexErrorQuadrics[vertices.x] + VertexErrorQuadrics[vertices.y];

                var positionX = VertexPositionBuffer[vertices.x];
                var positionY = VertexPositionBuffer[vertices.y];

                var preserveX = IsVertexPreserved(vertices.x);
                var preserveY = IsVertexPreserved(vertices.y);
                if (preserveX && preserveY)
                {
                    position = float.NaN;
                    cost = float.PositiveInfinity;
                    return false;
                }

                q = AddAppearanceError(q, vertices.x, vertices.y);
                float vertexError;
                if (preserveX || preserveY)
                {
                    position = preserveX ? positionX : positionY;
                    vertexError = q.ComputeError(position);
                }
                else
                {
                    vertexError = q.SolveOptimalPosition(positionX, positionY, out position);
                }

                cost = vertexError + ComputeBoneWeightCost(vertices);
                return true;
            }
        }

        /// <summary>Adds one output wedge’s cost. A negative second index means no incoming wedge.</summary>
        internal readonly ErrorQuadric AddAppearanceError(ErrorQuadric quadric, int first, int second)
        {
            for (int component = 0; component < AppearanceComponentCount; component++)
            {
                float weight = AppearanceCostWeights[component] * AppearanceCostMultiplier;
                if (!(weight > 0f) || !math.isfinite(weight))
                {
                    continue;
                }
                var combined = AppearanceQuadrics[first * AppearanceComponentCount + component];
                if (second >= 0)
                {
                    combined += AppearanceQuadrics[second * AppearanceComponentCount + component];
                }
                quadric += combined.PositionError * weight;
            }
            return quadric;
        }

        internal bool TryComputeMerge(int2 edge, out VertexMerge merge)
        {
            merge = new VertexMerge { VertexA = new VersionedVertex(edge.x, 0), VertexB = new VersionedVertex(edge.y, 0), Cost = float.PositiveInfinity };
            bool computed = TryComputeSingleMerge(edge, out merge.Position, out merge.Cost);
            merge.Priority = merge.Cost;
            return computed;
        }

        internal float ComputeBoneWeightCost(int2 vertices)
        {
            // Require a positive, finite cost multiplier; NaN disables this penalty.
            bool hasValidCostMultiplier = BoneWeightDifferenceCost > 0 && math.isfinite(BoneWeightDifferenceCost);
            if (!hasValidCostMultiplier ||
                VertexPositionBuffer.Length == 0 ||
                VertexBlendWeightBuffer.Length == 0 ||
                VertexBlendWeightBuffer.Length != VertexBlendIndicesBuffer.Length)
            {
                return 0;
            }

            var dimension = VertexBlendIndicesBuffer.Length / VertexPositionBuffer.Length;
            if (dimension <= 0)
            {
                return 0;
            }

            var vertexBlendWeights = VertexBlendWeightBuffer.AsReadOnlySpan();
            var vertexBlendIndices = VertexBlendIndicesBuffer.AsReadOnlySpan();
            var blendWeightsX = vertexBlendWeights.Slice(vertices.x * dimension, dimension);
            var blendWeightsY = vertexBlendWeights.Slice(vertices.y * dimension, dimension);
            var blendIndicesX = vertexBlendIndices.Slice(vertices.x * dimension, dimension);
            var blendIndicesY = vertexBlendIndices.Slice(vertices.y * dimension, dimension);
            var sumX = SumWeights(blendWeightsX);
            var sumY = SumWeights(blendWeightsY);

            // Both totals must be positive and finite before normalizing; NaN is invalid.
            bool canNormalizeWeights = sumX > 0 && sumY > 0 && math.isfinite(sumX) && math.isfinite(sumY);
            if (!canNormalizeWeights)
            {
                return 0;
            }

            // For normalized distributions, half the L1 distance is 1 minus their overlap.
            // Positive influences are unique per bone after preprocessing and each merge.
            var overlap = 0f;
            for (var i = 0; i < dimension; i++)
            {
                // Only positive weights can overlap; ignore NaN.
                if (!(blendWeightsX[i] > 0f))
                {
                    continue;
                }

                var bone = blendIndicesX[i];
                for (var j = 0; j < dimension; j++)
                {
                    if (blendIndicesY[j] == bone && blendWeightsY[j] > 0f)
                    {
                        overlap += math.min(blendWeightsX[i] / sumX, blendWeightsY[j] / sumY);
                        break;
                    }
                }
            }
            var distance = math.saturate(1f - overlap);
            return BoneWeightDifferenceCost * (distance * distance);
        }

        static float SumWeights(ReadOnlySpan<float> weights)
        {
            var sum = 0f;
            for (var i = 0; i < weights.Length; i++)
            {
                if (weights[i] > 0)
                {
                    sum += weights[i];
                }
            }

            return sum;
        }
    }
}


