using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    /// <summary>Measures the original mesh from faces eligible to contribute a plane quadric.</summary>
    [BurstCompile]
    struct MeasureInputMeshCostScaleJob : IJob
    {
        [ReadOnly] public NativeArray<float3> Positions;
        [ReadOnly] public NativeArray<int3> Triangles;
        [ReadOnly] public NativeArray<float3> TriangleNormals;
        [ReadOnly] public NativeBitArray DiscardedTriangles;
        [WriteOnly] public NativeReference<InputMeshCostScale> Result;

        public void Execute()
        {
            float3 min = float.PositiveInfinity;
            float3 max = float.NegativeInfinity;
            int count = 0;
            for (int face = 0; face < Triangles.Length; face++)
            {
                if (DiscardedTriangles.IsSet(face) || math.all(TriangleNormals[face] == float3.zero))
                {
                    continue;
                }

                int3 indices = Triangles[face];
                float3 a = Positions[indices.x];
                float3 b = Positions[indices.y];
                float3 c = Positions[indices.z];
                if (!(math.all(math.isfinite(a)) && math.all(math.isfinite(b)) && math.all(math.isfinite(c))))
                {
                    continue;
                }

                min = math.min(min, math.min(a, math.min(b, c)));
                max = math.max(max, math.max(a, math.max(b, c)));
                count++;
            }

            float diagonalSquared = count == 0 ? 0f : math.lengthsq(max - min);
            Result.Value = new InputMeshCostScale
            {
                DiagonalSquared = math.isfinite(diagonalSquared) ? diagonalSquared : 0f,
                TriangleCount = count,
            };
        }
    }

    struct InputMeshCostScale
    {
        public float DiagonalSquared;
        public int TriangleCount;

        /// <summary>Keep absolute costs when there is no usable size reference.</summary>
        public readonly float AttributeMultiplier => DiagonalSquared > 0f ? DiagonalSquared : 1f;

        /// <summary>Convert a normalized budget per original face into a summed collapse cost.</summary>
        public readonly float ScaleErrorBudget(float target) => DiagonalSquared > 0f
            ? target * DiagonalSquared * TriangleCount : 0f;
    }
}
