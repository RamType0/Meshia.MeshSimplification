using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct CollectUndirectedEdgesJob : IJob
    {
        [ReadOnly]
        public NativeHashSet<int2> DirectedEdges;
        public NativeList<int2> UndirectedEdges;

        public void Execute()
        {
            UndirectedEdges.Capacity = DirectedEdges.Count;

            // Emit both windings as one pair, with the lower index first.
            foreach (var pair in DirectedEdges)
            {
                if (pair.x <= pair.y)
                    UndirectedEdges.AddNoResize(pair);
                else if (!DirectedEdges.Contains(pair.yx))
                    UndirectedEdges.AddNoResize(pair.yx);
            }
        }
    }
}
