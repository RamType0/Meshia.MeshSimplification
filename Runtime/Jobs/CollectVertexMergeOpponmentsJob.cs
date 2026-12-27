using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
namespace Meshia.MeshSimplification
{
    [BurstCompile]
    unsafe struct CollectVertexMergeOpponmentsJob : IJob
    {
        [ReadOnly]
        public NativeArray<VertexMerge> UnorderedDirtyVertexMerges;
        [ReadOnly] public NativeArray<int2> Edges;
        [ReadOnly] public NativeList<int> SeamVertexPartners;
        public bool SynchronizeSeamCollapses;
        public NativeParallelMultiHashMap<int, int> VertexMergeOpponentVertices;
        public void Execute()
        {
            VertexMergeOpponentVertices.Clear();
            VertexMergeOpponentVertices.Capacity = UnorderedDirtyVertexMerges.Length * 2;
            for (int index = 0; index < UnorderedDirtyVertexMerges.Length; index++)
            {
                var edge = Edges[index];
                bool touchesSeam = SynchronizeSeamCollapses &&
                    (SeamVertexPartners[edge.x] != -1 || SeamVertexPartners[edge.y] != -1);
                if (!touchesSeam && float.IsPositiveInfinity(UnorderedDirtyVertexMerges[index].Cost))
                    continue;
                var vertexA = edge.x;
                var vertexB = edge.y;
                VertexMergeOpponentVertices.Add(vertexA, vertexB);
                VertexMergeOpponentVertices.Add(vertexB, vertexA);
            }
        }
    }
}


