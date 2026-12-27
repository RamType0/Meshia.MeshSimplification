using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct CollectMergePairsJob : IJob
    {
        [ReadOnly]
        public NativeHashSet<int2> Edges;
        public NativeList<int2> MergePairs;

        public void Execute()
        {

            var maxPairCount = Edges.Count;
            MergePairs.Clear();
            if (MergePairs.Capacity < maxPairCount)
            {
                MergePairs.Capacity = maxPairCount;
            }

            foreach (var pair in Edges)
            {
                if (pair.x <= pair.y)
                    MergePairs.AddNoResize(pair);
                else if (!Edges.Contains(pair.yx))
                    MergePairs.AddNoResize(pair.yx);
            }
        }
    }
}
