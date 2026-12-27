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
        public bool IsSynchronizedSeamCollapse;
        public int PartnerVertexAVersion, PartnerVertexBVersion;

        // Prioritize by cost per edge, but charge the full candidate cost to TotalError.
        private float CostPerEdge => IsSynchronizedSeamCollapse ? Cost * 0.5f : Cost;

        public int CompareTo(VertexMerge other)
        {
            return CostPerEdge.CompareTo(other.CostPerEdge);
        }
    }
}


