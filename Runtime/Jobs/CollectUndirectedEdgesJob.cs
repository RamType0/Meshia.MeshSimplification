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
        [ReadOnly] public NativeList<int> GeometryParents;
        public bool StitchSeamEdges;
        public NativeReference<bool> UsesSharedGeometry;
        public NativeList<int2> UndirectedEdges;

        public void Execute()
        {
            bool usesSharedGeometry = StitchSeamEdges && HasSharedGeometry();
            UsesSharedGeometry.Value = usesSharedGeometry;
            if (usesSharedGeometry)
            {
                return;
            }

            UndirectedEdges.Capacity = DirectedEdges.Count;

            // Emit both windings as one pair, with the lower index first.
            foreach (var pair in DirectedEdges)
            {
                if (pair.x <= pair.y)
                {
                    UndirectedEdges.AddNoResize(pair);
                }
                else if (!DirectedEdges.Contains(pair.yx))
                {
                    UndirectedEdges.AddNoResize(pair.yx);
                }
            }
        }

        readonly bool HasSharedGeometry()
        {
            for (int wedge = 0; wedge < GeometryParents.Length; ++wedge)
            {
                if (GeometryParents[wedge] != wedge)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
