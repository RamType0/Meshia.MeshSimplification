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

        public TriangleIndexReader(Mesh.MeshData mesh)
        {
            switch (mesh.indexFormat)
            {
                case IndexFormat.UInt16:
                    indices16 = mesh.GetIndexData<ushort>();
                    indices32 = default;
                    break;
                case IndexFormat.UInt32:
                    indices16 = default;
                    indices32 = mesh.GetIndexData<int>();
                    break;
                default:
                    throw new NotSupportedException();
            }
        }

        public int3 Read(int indexStart, int baseVertex)
        {
            var indices = indices16.IsCreated
                ? new int3(indices16[indexStart], indices16[indexStart + 1], indices16[indexStart + 2])
                : new int3(indices32[indexStart], indices32[indexStart + 1], indices32[indexStart + 2]);
            return indices + baseVertex;
        }
    }
}
