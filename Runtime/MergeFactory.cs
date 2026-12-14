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
        public NativeArray<ErrorQuadric> VertexErrorQuadrics;
        public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        public NativeBitArray VertexIsBorderEdgeBits;
        public NativeBitArray PreserveBorderEdgesBoneIndices;
        public NativeArray<float3> TriangleNormals;
        public bool PreserveBorderEdges;
        public bool PreserveSurfaceCurvature;

        PreservedVertexPredicator PreservedVertexPredicator => new()
        {
            VertexBlendIndicesBuffer = VertexBlendIndicesBuffer,
            VertexIsBorderEdgeBits = VertexIsBorderEdgeBits,
            PreserveBorderEdgesBoneIndices = PreserveBorderEdgesBoneIndices,
            VertexBoneCount = VertexBlendIndicesBuffer.Length / VertexPositionBuffer.Length,
            PreserveBorderEdges = PreserveBorderEdges,
        };

        [BurstCompile]
        static class ProfilerMarkers
        {
            public static readonly ProfilerMarker TryComputeMerge = new(nameof(TryComputeMerge));
            public static readonly ProfilerMarker ComputeCurvatureError = new(nameof(ComputeCurvatureError));
        }

        public bool TryComputeMerge(int2 vertices, out float3 position, out float cost)
        {
            using (ProfilerMarkers.TryComputeMerge.Auto())
            {
                var q = VertexErrorQuadrics[vertices.x] + VertexErrorQuadrics[vertices.y];

                var positionX = VertexPositionBuffer[vertices.x];
                var positionY = VertexPositionBuffer[vertices.y];

                float vertexError;

                var preservedVertexPredicator = PreservedVertexPredicator;

                var preserveX = preservedVertexPredicator.IsPreserved(vertices.x);
                var preserveY = preservedVertexPredicator.IsPreserved(vertices.y);
                if (preserveX && preserveY)
                {
                    position = float.NaN;
                    cost = float.PositiveInfinity;
                    return false;
                }
                else if (preserveX)
                {
                    position = positionX;
                    goto ComputeVertexError;
                }
                else if (preserveY)
                {
                    position = positionY;
                    goto ComputeVertexError;
                }

                var determinant = q.Determinant1();
                if (determinant != 0)
                {
                    position = new float3
                    {
                        x = -1 / determinant * q.Determinant2(),
                        y = 1 / determinant * q.Determinant3(),
                        z = -1 / determinant * q.Determinant4(),
                    };

                    goto ComputeVertexError;
                }
                else
                {
                    var positionZ = (positionX + positionY) * 0.5f;
                    var errorX = q.ComputeError(positionX);
                    var errorY = q.ComputeError(positionY);
                    var errorZ = q.ComputeError(positionZ);

                    if (errorX < errorY)
                    {
                        if (errorX < errorZ)
                        {
                            position = positionX;
                            vertexError = errorX;

                        }
                        else
                        {
                            position = positionZ;
                            vertexError = errorZ;
                        }
                    }
                    else
                    {
                        if (errorY < errorZ)
                        {
                            position = positionY;
                            vertexError = errorY;
                        }
                        else
                        {
                            position = positionZ;
                            vertexError = errorZ;
                        }
                    }

                    goto ApplyCurvatureError;
                }


            ComputeVertexError:
                vertexError = q.ComputeError(position);

            ApplyCurvatureError:
                var curvatureError = PreserveSurfaceCurvature ? ComputeCurvatureError(vertices) : 0;

                cost = vertexError + curvatureError;
                cost += ComputeBoneWeightCost(vertices);
                return true;
            }

        }
        internal float ComputeBoneWeightCost(int2 vertices)
        {
            if (!(BoneWeightDifferenceCost > 0 && math.isfinite(BoneWeightDifferenceCost)) ||
                VertexBlendWeightBuffer.Length == 0 ||
                VertexBlendWeightBuffer.Length != VertexBlendIndicesBuffer.Length)
                return 0;

            var dimension = VertexBlendIndicesBuffer.Length / VertexPositionBuffer.Length;
            var startX = vertices.x * dimension;
            var startY = vertices.y * dimension;
            var sumX = SumWeights(startX, dimension);
            var sumY = SumWeights(startY, dimension);

            // Without two valid distributions, there is no weight transition to measure.
            if (!(sumX > 0 && sumY > 0 && math.isfinite(sumX) && math.isfinite(sumY)))
                return 0;

            // For normalized distributions, half the L1 distance is 1 minus their overlap.
            // Count each ID once, ignoring zero-weight slots; slot order is irrelevant.
            var overlap = 0f;
            for (var i = startX; i < startX + dimension; i++)
            {
                if (!IsFirstPositiveInfluence(startX, i))
                    continue;

                var bone = VertexBlendIndicesBuffer[i];
                var weightX = SumBoneWeights(i, startX + dimension, bone) / sumX;
                var weightY = SumBoneWeights(startY, startY + dimension, bone) / sumY;
                overlap += math.min(weightX, weightY);
            }
            var distance = math.saturate(1f - overlap);
            return BoneWeightDifferenceCost * (distance * distance);
        }

        float SumWeights(int start, int dimension)
        {
            var sum = 0f;
            for (var i = start; i < start + dimension; i++)
                if (VertexBlendWeightBuffer[i] > 0)
                    sum += VertexBlendWeightBuffer[i];
            return sum;
        }

        bool IsFirstPositiveInfluence(int start, int index)
        {
            if (!(VertexBlendWeightBuffer[index] > 0))
                return false;

            var bone = VertexBlendIndicesBuffer[index];
            for (var i = start; i < index; i++)
                if (VertexBlendWeightBuffer[i] > 0 && VertexBlendIndicesBuffer[i] == bone)
                    return false;
            return true;
        }

        float SumBoneWeights(int start, int end, uint bone)
        {
            var sum = 0f;
            for (var i = start; i < end; i++)
                if (VertexBlendWeightBuffer[i] > 0 && VertexBlendIndicesBuffer[i] == bone)
                    sum += VertexBlendWeightBuffer[i];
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


