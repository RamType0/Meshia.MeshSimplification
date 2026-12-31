using System;
using Unity.Mathematics;
namespace Meshia.MeshSimplification
{
    struct VertexMerge : IComparable<VertexMerge>
    {
        public int VertexAIndex, VertexBIndex;
        public int VertexAVersion, VertexBVersion;
        public float3 Position;
        public float Cost;
        public float Priority;

        /// <summary>Stores raw cost separately from the cost per removed vertex used by the queue.</summary>
        public void SetCost(float cost, int removedVertexCount)
        {
            Cost = cost;
            Priority = cost / math.max(1, removedVertexCount);
        }

        public int CompareTo(VertexMerge other)
        {
            return Priority.CompareTo(other.Priority);
        }
    }
}


