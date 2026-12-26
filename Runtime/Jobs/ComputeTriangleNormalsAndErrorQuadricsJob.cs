using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Plane = Unity.Mathematics.Geometry.Plane;
namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct ComputeTriangleNormalsAndErrorQuadricsJob : IJobParallelForDefer
    {
        [ReadOnly]
        public NativeArray<float3> VertexPositionBuffer;
        [ReadOnly]
        public NativeArray<int3> Triangles;
        [WriteOnly]
        public NativeArray<float3> TriangleNormals;
        [WriteOnly]
        public NativeArray<ErrorQuadric> TriangleErrorQuadrics;
        public void Execute(int triangleIndex)
        {
            var triangle = Triangles[triangleIndex];
            var x = VertexPositionBuffer[triangle.x];
            var y = VertexPositionBuffer[triangle.y];
            var z = VertexPositionBuffer[triangle.z];

            var xy = y - x;
            var xz = z - x;
            var cross = math.cross(xy, xz);
            var lengthSquared = math.lengthsq(cross);
            var normal = lengthSquared > 0f && math.isfinite(lengthSquared)
                ? cross * math.rsqrt(lengthSquared) : default;
            var distance = -math.dot(normal, x);

            // A zero normal denotes a face with no usable plane.
            if (!math.isfinite(distance * distance) || !math.any(normal != float3.zero))
            {
                TriangleNormals[triangleIndex] = default;
                TriangleErrorQuadrics[triangleIndex] = default;
                return;
            }

            var plane = Plane.CreateFromUnitNormalAndDistance(normal, distance);
            TriangleNormals[triangleIndex] = normal;
            TriangleErrorQuadrics[triangleIndex] = new ErrorQuadric(plane);
        }
    }
}


