using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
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
        public bool SynchronizeSeamCollapses;
        public NativeList<int> SeamVertexPartners;
        public NativeArray<int3> Triangles;
        public NativeArray<ErrorQuadric> VertexErrorQuadrics;
        public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        public NativeBitArray VertexIsBorderEdgeBits;
        public NativeBitArray PreserveBorderEdgesBoneIndices;
        public NativeArray<float3> TriangleNormals;
        public bool PreserveBorderEdges;
        public bool PreserveSurfaceCurvature;

        internal readonly bool IsVertexPreserved(int vertexIndex) => VertexIsBorderEdgeBits.IsSet(vertexIndex) &&
            (PreserveBorderEdges || MeshSimplifier.VertexHasPreserveBorderEdgesBoneIndices(vertexIndex,
                VertexPositionBuffer.Length, VertexBlendIndicesBuffer, VertexBlendWeightBuffer,
                PreserveBorderEdgesBoneIndices));

        [BurstCompile]
        static class ProfilerMarkers
        {
            public static readonly ProfilerMarker TryComputeSingleMerge = new(nameof(TryComputeSingleMerge));
            public static readonly ProfilerMarker ComputeCurvatureError = new(nameof(ComputeCurvatureError));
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

                float vertexError;
                if (preserveX || preserveY)
                {
                    position = preserveX ? positionX : positionY;
                    vertexError = q.ComputeError(position);
                }
                else
                {
                    vertexError = SolveQuadric(q, positionX, positionY, out position);
                }

                cost = vertexError + ComputeEdgeCosts(vertices);
                return true;
            }
        }

        float ComputeEdgeCosts(int2 vertices)
        {
            var curvatureCost = PreserveSurfaceCurvature ? ComputeCurvatureError(vertices) : 0;
            return curvatureCost + ComputeBoneWeightCost(vertices);
        }

        static float SolveQuadric(ErrorQuadric q, float3 positionX, float3 positionY, out float3 position)
        {
            var determinant = q.Determinant1();
            if (determinant != 0)
            {
                position = new float3
                {
                    x = -1 / determinant * q.Determinant2(),
                    y = 1 / determinant * q.Determinant3(),
                    z = -1 / determinant * q.Determinant4(),
                };
                return q.ComputeError(position);
            }

            var midpoint = (positionX + positionY) * 0.5f;
            var errorX = q.ComputeError(positionX);
            var errorY = q.ComputeError(positionY);
            var errorMidpoint = q.ComputeError(midpoint);
            if (errorX < errorY)
            {
                if (errorX < errorMidpoint)
                {
                    position = positionX;
                    return errorX;
                }
            }
            else if (errorY < errorMidpoint)
            {
                position = positionY;
                return errorY;
            }
            position = midpoint;
            return errorMidpoint;
        }

        internal readonly bool TouchesSeam(int2 edge) => SynchronizeSeamCollapses &&
            (SeamVertexPartners[edge.x] != -1 || SeamVertexPartners[edge.y] != -1);

        internal bool TryComputeMerge(int2 edge, out VertexMerge merge)
        {
            merge = new VertexMerge { VertexAIndex = edge.x, VertexBIndex = edge.y, Cost = float.PositiveInfinity };
            if (!TouchesSeam(edge))
                return TryComputeSingleMerge(edge, out merge.Position, out merge.Cost);

            int2 partner = new(SeamVertexPartners[edge.x], SeamVertexPartners[edge.y]);
            if (math.any(partner < 0) || edge.x == edge.y || partner.x == edge.y || partner.y == edge.x ||
                !HasIncidentTriangle(edge) || !HasIncidentTriangle(partner))
                return false;

            // Use one canonical ordering so either edge produces the same candidate.
            if (math.cmin(partner) < math.cmin(edge)) (edge, partner) = (partner, edge);
            if (edge.x > edge.y) (edge, partner) = (edge.yx, partner.yx);
            if (IsVertexPreserved(edge.x) || IsVertexPreserved(edge.y) ||
                IsVertexPreserved(partner.x) || IsVertexPreserved(partner.y))
                return false;

            var q = VertexErrorQuadrics[edge.x] + VertexErrorQuadrics[edge.y] +
                VertexErrorQuadrics[partner.x] + VertexErrorQuadrics[partner.y];
            var error = SolveQuadric(q, VertexPositionBuffer[edge.x], VertexPositionBuffer[edge.y], out var position);
            var cost = (math.max(0f, error) + ComputeEdgeCosts(edge) + ComputeEdgeCosts(partner)) * 0.5f;
            if (!math.isfinite(error) || !math.all(math.isfinite(position)) || !math.isfinite(cost)) return false;

            merge = new VertexMerge
            {
                VertexAIndex = edge.x,
                VertexBIndex = edge.y,
                Position = position,
                Cost = cost,
                IsSynchronizedSeamCollapse = true,
            };
            return true;
        }

        readonly bool HasIncidentTriangle(int2 edge)
        {
            foreach (int triangle in VertexContainingTriangles.GetValuesForKey(edge.x))
                if (math.any(Triangles[triangle] == edge.y)) return true;
            return false;
        }

        internal float ComputeBoneWeightCost(int2 vertices)
        {
            if (!(BoneWeightDifferenceCost > 0 && math.isfinite(BoneWeightDifferenceCost)) ||
                VertexPositionBuffer.Length == 0 ||
                VertexBlendWeightBuffer.Length == 0 ||
                VertexBlendWeightBuffer.Length != VertexBlendIndicesBuffer.Length)
                return 0;

            var dimension = VertexBlendIndicesBuffer.Length / VertexPositionBuffer.Length;
            if (dimension <= 0)
                return 0;

            var vertexBlendWeights = VertexBlendWeightBuffer.AsReadOnlySpan();
            var vertexBlendIndices = VertexBlendIndicesBuffer.AsReadOnlySpan();
            var blendWeightsX = vertexBlendWeights.Slice(vertices.x * dimension, dimension);
            var blendWeightsY = vertexBlendWeights.Slice(vertices.y * dimension, dimension);
            var blendIndicesX = vertexBlendIndices.Slice(vertices.x * dimension, dimension);
            var blendIndicesY = vertexBlendIndices.Slice(vertices.y * dimension, dimension);
            var sumX = SumWeights(blendWeightsX);
            var sumY = SumWeights(blendWeightsY);

            // Without two valid distributions, there is no weight transition to measure.
            if (!(sumX > 0 && sumY > 0 && math.isfinite(sumX) && math.isfinite(sumY)))
                return 0;

            // For normalized distributions, half the L1 distance is 1 minus their overlap.
            // Positive influences are unique per bone after preprocessing and each merge.
            var overlap = 0f;
            for (var i = 0; i < dimension; i++)
            {
                if (!(blendWeightsX[i] > 0f))
                    continue;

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
                if (weights[i] > 0)
                    sum += weights[i];
            return sum;
        }

        float ComputeCurvatureError(int2 vertices)
        {

            using (ProfilerMarkers.ComputeCurvatureError.Auto())
            {
                var distance = math.distance(VertexPositionBuffer[vertices.x], VertexPositionBuffer[vertices.y]);
                using UnsafeHashSet<int> vertexXContainingTriangles = new(8, Allocator.Temp);

                using UnsafeList<int> vertexXOrYContainingTriangles = new(16, Allocator.Temp);


                foreach (var vertexXContainingTriangle in VertexContainingTriangles.GetValuesForKey(vertices.x))
                {
                    vertexXContainingTriangles.Add(vertexXContainingTriangle);
                    vertexXOrYContainingTriangles.Add(vertexXContainingTriangle);
                }


                using UnsafeList<int> vertexXAndYContainingTriangles = new(8, Allocator.Temp);

                foreach (var vertexYContainingTriangle in VertexContainingTriangles.GetValuesForKey(vertices.y))
                {
                    if (vertexXContainingTriangles.Contains(vertexYContainingTriangle))
                    {
                        vertexXAndYContainingTriangles.Add(vertexYContainingTriangle);
                    }
                    else
                    {
                        vertexXOrYContainingTriangles.Add(vertexYContainingTriangle);
                    }
                }

                vertexXContainingTriangles.Dispose();

                var maxDot = 0f;

                foreach (var vertexXOrYContainingTriangle in vertexXOrYContainingTriangles)
                {
                    var vertexXOrYContainingTriangleNormal = TriangleNormals[vertexXOrYContainingTriangle];

                    foreach (var vertexXAndYContainingTriangle in vertexXAndYContainingTriangles)
                    {
                        var vertexXAndYContainingTriangleNormal = TriangleNormals[vertexXAndYContainingTriangle];
                        var dot = math.dot(vertexXOrYContainingTriangleNormal, vertexXAndYContainingTriangleNormal);
                        maxDot = math.max(dot, maxDot);
                    }
                }
                return distance * maxDot;
            }
        }
    }
}


