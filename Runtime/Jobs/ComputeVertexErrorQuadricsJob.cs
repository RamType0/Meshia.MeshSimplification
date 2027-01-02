using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Plane = Unity.Mathematics.Geometry.Plane;
namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct ComputeVertexErrorQuadricsJob : IJobParallelForDefer
    {
        [ReadOnly]
        public NativeArray<float3> VertexPositionBuffer;
        [ReadOnly]
        public NativeArray<int3> Triangles;
        [ReadOnly]
        public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        [ReadOnly]
        public NativeHashSet<int2> OpenBoundaryEdges;
        [ReadOnly]
        public NativeArray<ErrorQuadric> TriangleErrorQuadrics;
        [ReadOnly]
        public NativeArray<float3> TriangleNormals;
        [WriteOnly]
        public NativeArray<ErrorQuadric> VertexErrorQuadrics;
        [ReadOnly]
        public NativeArray<uint> VertexBlendIndicesBuffer;
        [ReadOnly]
        public NativeArray<float> VertexBlendWeightBuffer;
        [ReadOnly]
        public NativeBitArray PreserveBorderEdgesBoneIndices;
        public bool PreserveBorderEdges;

        ErrorQuadric ComputeBoundaryQuadric(int2 edge, float3 anchor, float3 faceNormal)
        {
            var direction = VertexPositionBuffer[edge.y] - VertexPositionBuffer[edge.x];
            var normal = math.normalizesafe(math.cross(faceNormal, direction));
            return math.lengthsq(normal) > 0f
                ? new ErrorQuadric(new Plane(normal, anchor)) : default;
        }

        public void Execute(int vertexIndex)
        {
            var vertexErrorQuadric = new ErrorQuadric();
            var vertexPosition = VertexPositionBuffer[vertexIndex];
            foreach (var triangleIndex in VertexContainingTriangles.GetValuesForKey(vertexIndex))
            {
                vertexErrorQuadric += TriangleErrorQuadrics[triangleIndex];
                // Fully preserved border vertices cannot move, so only the face cost is needed.
                if (PreserveBorderEdges)
                {
                    continue;
                }

                var triangle = Triangles[triangleIndex];

                int2x2 belongingEdges;
                if (vertexIndex == triangle.x)
                {
                    belongingEdges = new(triangle.xy, triangle.zx);
                }
                else if (vertexIndex == triangle.y)
                {
                    belongingEdges = new(triangle.xy, triangle.yz);
                }
                else if (vertexIndex == triangle.z)
                {
                    belongingEdges = new(triangle.yz, triangle.zx);
                }
                else
                {
                    throw new Exception();
                }

                var boundary0 = OpenBoundaryEdges.Contains(belongingEdges.c0);
                var boundary1 = OpenBoundaryEdges.Contains(belongingEdges.c1);
                bool touchesOpenBoundary = boundary0 || boundary1;
                if (touchesOpenBoundary && !MeshSimplifier.VertexHasPreserveBorderEdgesBoneIndices(vertexIndex,
                    VertexPositionBuffer.Length, VertexBlendIndicesBuffer, VertexBlendWeightBuffer,
                    PreserveBorderEdgesBoneIndices))
                {
                    // A plane containing the boundary edge penalizes motion across it,
                    // while the face quadric handles motion perpendicular to the surface.
                    var faceNormal = TriangleNormals[triangleIndex];
                    if (boundary0)
                    {
                        vertexErrorQuadric += ComputeBoundaryQuadric(belongingEdges.c0, vertexPosition, faceNormal);
                    }

                    if (boundary1)
                    {
                        vertexErrorQuadric += ComputeBoundaryQuadric(belongingEdges.c1, vertexPosition, faceNormal);
                    }
                }
            }
            VertexErrorQuadrics[vertexIndex] = vertexErrorQuadric;
        }
    }
}


