using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct CopyTrianglesJob : IJob
    {
        [ReadOnly]
        public Mesh.MeshData Mesh;

        public NativeList<int3> Triangles;

        public void Execute()
        {

            var triangleCount = Mesh.GetTriangleCount();
            Triangles.Clear();
            Triangles.Capacity = triangleCount;

            var reader = new TriangleIndexReader(Mesh);
            for (int subMeshIndex = 0; subMeshIndex < Mesh.subMeshCount; subMeshIndex++)
            {
                var subMesh = Mesh.GetSubMesh(subMeshIndex);
                if (subMesh.topology != MeshTopology.Triangles)
                {
                    continue;
                }
                int subMeshTriangleCount = subMesh.indexCount / 3;
                for (int triangleIndex = 0; triangleIndex < subMeshTriangleCount; triangleIndex++)
                {
                    Triangles.AddNoResize(reader.Read(subMesh.indexStart + triangleIndex * 3, subMesh.baseVertex));
                }
            }
        }
    }
}
