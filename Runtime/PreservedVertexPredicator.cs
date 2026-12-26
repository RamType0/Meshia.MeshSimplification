using Unity.Collections;

namespace Meshia.MeshSimplification
{
    readonly struct PreservedVertexPredicator
    {
        readonly bool preserveAllBorders;
        readonly NativeBitArray preservedBones;
        readonly NativeArray<uint> blendIndices;
        readonly int bonesPerVertex;

        public PreservedVertexPredicator(bool preserveAllBorders, NativeBitArray preservedBones,
            NativeArray<uint> blendIndices, int vertexCount)
        {
            this.preserveAllBorders = preserveAllBorders;
            this.preservedBones = preservedBones;
            this.blendIndices = blendIndices;
            bonesPerVertex = vertexCount == 0 ? 0 : blendIndices.Length / vertexCount;
        }

        public bool IsPreserved(int vertexIndex, bool isBorderVertex)
            => isBorderVertex && IsBorderVertexPreserved(vertexIndex);

        public bool IsBorderVertexPreserved(int vertexIndex)
        {
            if (preserveAllBorders) return true;
            if (bonesPerVertex == 0 || preservedBones.Length == 0) return false;

            // Match the stored bone IDs, including zero-weight slots.
            var start = vertexIndex * bonesPerVertex;
            var end = start + bonesPerVertex;
            for (var i = start; i < end; i++)
            {
                if (preservedBones.IsSet((int)blendIndices[i])) return true;
            }
            return false;
        }
    }
}
