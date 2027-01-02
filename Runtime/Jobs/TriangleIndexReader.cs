using System;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Meshia.MeshSimplification
{
    /// <summary>Reads triangle index triplets as absolute vertex indices.</summary>
    readonly struct TriangleIndexReader
    {
        private readonly NativeArray<ushort> indices16;
        private readonly NativeArray<int> indices32;
        private readonly bool shortIndices;

        public TriangleIndexReader(Mesh.MeshData mesh)
        {
            shortIndices = mesh.indexFormat == IndexFormat.UInt16;
            indices16 = shortIndices ? mesh.GetIndexData<ushort>() : default;
            indices32 = mesh.indexFormat == IndexFormat.UInt32 ? mesh.GetIndexData<int>() : default;
            if (!shortIndices && mesh.indexFormat != IndexFormat.UInt32)
            {
                throw new NotSupportedException();
            }
        }

        public int3 Read(int indexStart, int baseVertex)
        {
            var indices = shortIndices
                ? new int3(indices16[indexStart], indices16[indexStart + 1], indices16[indexStart + 2])
                : new int3(indices32[indexStart], indices32[indexStart + 1], indices32[indexStart + 2]);
            return indices + baseVertex;
        }
    }
}
