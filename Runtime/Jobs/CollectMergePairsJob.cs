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
        [ReadOnly]
        public NativeHashSet<int2> SmartLinks;
        [ReadOnly]
        public NativeBitArray VertexIsDiscardedBits;
        public NativeList<int2> MergePairs;

        readonly bool HasDiscardedEndpoint(int2 pair) =>
            VertexIsDiscardedBits.IsSet(pair.x) || VertexIsDiscardedBits.IsSet(pair.y);

        public void Execute()
        {

            var maxPairCount = Edges.Count + SmartLinks.Count;


            MergePairs.Clear();
            if (MergePairs.Capacity < maxPairCount)
            {
                MergePairs.Capacity = maxPairCount;
            }

            foreach (var link in SmartLinks)
            {
                if (!HasDiscardedEndpoint(link) && !(Edges.Contains(link) || Edges.Contains(link.yx)))
                {
                    MergePairs.AddNoResize(link);
                }
            }

            foreach (var pair in Edges)
            {
                if (HasDiscardedEndpoint(pair)) continue;
                if (pair.x <= pair.y)
                {
                    MergePairs.AddNoResize(pair);
                }
                else
                {
                    if (!Edges.Contains(pair.yx))
                    {
                        MergePairs.AddNoResize(pair.yx);
                    }


                }
            }
        }
    }
}


