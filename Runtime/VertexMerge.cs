using System;
using Unity.Mathematics;
namespace Meshia.MeshSimplification
{
    /// <summary>A vertex index paired with its version when the candidate was created.</summary>
    readonly struct VersionedVertex
    {
        public readonly int Index;
        public readonly int Version;

        /// <summary>Stores the index and its version in the caller's vertex space.</summary>
        public VersionedVertex(int index, int version)
        {
            Index = index;
            Version = version;
        }

        /// <summary>Checks whether this snapshot matches the current version of the same vertex.</summary>
        public bool IsCurrent(int currentVersion) => Version == currentVersion;
    }

    struct VertexMerge : IComparable<VertexMerge>
    {
        public VersionedVertex VertexA, VertexB;
        public float3 Position;
        public float Cost;
        public float Priority;

        /// <summary>Stores raw cost separately from the cost per removed vertex used by the queue.</summary>
        public void SetCost(float cost, int removedVertexCount)
        {
            Cost = cost;
            Priority = cost / math.max(1, removedVertexCount);
        }

        /// <summary>Checks whether both endpoints still have their recorded versions.</summary>
        public readonly bool IsCurrent(int currentVersionA, int currentVersionB)
        {
            return VertexA.IsCurrent(currentVersionA) & VertexB.IsCurrent(currentVersionB);
        }

        public int CompareTo(VertexMerge other)
        {
            return Priority.CompareTo(other.Priority);
        }
    }
}


