using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct MarkBoxProtectedVerticesJob : IJob
    {
        [ReadOnly]
        public NativeArray<float3> VertexPositionBuffer;
        [ReadOnly]
        public NativeArray<int3> Triangles;
        [ReadOnly]
        public NativeArray<SimplificationBox> SimplificationBoxes;
        public NativeBitArray VertexIsProtectedBits;

        public void Execute()
        {
            if (SimplificationBoxes.Length == 0)
            {
                VertexIsProtectedBits.Resize(0);
                return;
            }

            var vertexCount = VertexPositionBuffer.Length;
            VertexIsProtectedBits.Resize(vertexCount, NativeArrayOptions.UninitializedMemory);
            VertexIsProtectedBits.Clear();

            using var vertexInBoxBits = new NativeBitArray(vertexCount, Allocator.Temp, NativeArrayOptions.ClearMemory);

            for (int vertexIndex = 0; vertexIndex < vertexCount; vertexIndex++)
            {
                var position = VertexPositionBuffer[vertexIndex];
                var inAnyBox = false;
                for (int boxIndex = 0; boxIndex < SimplificationBoxes.Length; boxIndex++)
                {
                    if (SimplificationBoxes[boxIndex].Contains(position))
                    {
                        inAnyBox = true;
                        break;
                    }
                }

                if (inAnyBox)
                {
                    vertexInBoxBits.Set(vertexIndex, true);
                }
                else
                {
                    VertexIsProtectedBits.Set(vertexIndex, true);
                }
            }

            var triangleCount = Triangles.Length;
            for (int triangleIndex = 0; triangleIndex < triangleCount; triangleIndex++)
            {
                var triangle = Triangles[triangleIndex];
                if (!(vertexInBoxBits.IsSet(triangle.x) && vertexInBoxBits.IsSet(triangle.y) && vertexInBoxBits.IsSet(triangle.z)))
                {
                    VertexIsProtectedBits.Set(triangle.x, true);
                    VertexIsProtectedBits.Set(triangle.y, true);
                    VertexIsProtectedBits.Set(triangle.z, true);
                }
            }
        }
    }
}
