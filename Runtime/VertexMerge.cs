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
        public int RemovedVertexCount;

        readonly float Priority => Cost / math.max(1, RemovedVertexCount);

        public int CompareTo(VertexMerge other)
        {
            return Priority.CompareTo(other.Priority);
        }
    }
}


