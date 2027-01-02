using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct ResizeAppearanceQuadricsJob : IJob
    {
        public NativeList<AppearanceQuadric> Quadrics;
        public int Length;

        public void Execute() => Quadrics.Resize(Length, NativeArrayOptions.UninitializedMemory);
    }

    [BurstCompile]
    struct ComputeAppearanceQuadricsJob : IJobParallelForDefer
    {
        [ReadOnly] public NativeArray<float3> Positions;
        [ReadOnly] public NativeArray<int3> Triangles;
        [ReadOnly] public NativeParallelMultiHashMap<int, int> VertexTriangles;
        [ReadOnly] public NativeArray<float4> Color;
        [ReadOnly] public NativeArray<float4> UV0;
        [ReadOnly] public NativeArray<float4> UV1;
        [ReadOnly] public NativeArray<float4> UV2;
        [ReadOnly] public NativeArray<float4> UV3;
        [ReadOnly] public NativeArray<float4> UV4;
        [ReadOnly] public NativeArray<float4> UV5;
        [ReadOnly] public NativeArray<float4> UV6;
        [ReadOnly] public NativeArray<float4> UV7;
        [NativeDisableParallelForRestriction, WriteOnly]
        public NativeArray<AppearanceQuadric> Quadrics;
        public FixedList64Bytes<int> Dimensions;
        public int ComponentCount;
        [ReadOnly] public NativeReference<InputMeshCostScale> InputCostScale;
        public bool ScaleAttributeCostsByMeshBounds;
        public FixedList64Bytes<float> ChannelWeights;

        public void Execute(int vertex)
        {
            float weightMultiplier = ScaleAttributeCostsByMeshBounds ? InputCostScale.Value.AttributeMultiplier : 1f;
            // Each iteration owns one disjoint slice of the output.
            unsafe
            {
                var sums = stackalloc AppearanceQuadric[ComponentCount];
                for (int i = 0; i < ComponentCount; i++)
                {
                    sums[i] = default;
                }

                foreach (int face in VertexTriangles.GetValuesForKey(vertex))
                {
                    int3 triangle = Triangles[face];
                    float3 anchor = Positions[triangle.x];
                    float3 ab = Positions[triangle.y] - anchor;
                    float3 ac = Positions[triangle.z] - anchor;
                    float3 normal = math.cross(ab, ac);
                    float areaSquared = math.lengthsq(normal);
                    if (!(areaSquared > 0f) || !math.isfinite(areaSquared))
                    {
                        continue;
                    }

                    // Dual basis of the triangle plane: its dot products with AB/AC
                    // give the barycentric coordinates of the orthogonal projection.
                    float3 b = math.cross(ac, normal) / areaSquared;
                    float3 c = math.cross(normal, ab) / areaSquared;
                    int offset = 0;
                    for (int channel = 0; channel < Dimensions.Length; channel++)
                    {
                        int dimension = Dimensions[channel];
                        if (dimension == 0)
                        {
                            continue;
                        }
                        var values = GetChannel(channel);
                        float4 a = values[triangle.x];
                        float4 db = values[triangle.y] - a;
                        float4 dc = values[triangle.z] - a;
                        for (int component = 0; component < dimension; component++, offset++)
                        {
                            float3 gradient = db[component] * b + dc[component] * c;
                            float4 prediction = new(gradient, a[component] - math.dot(gradient, anchor));
                            if (math.all(math.isfinite(prediction)))
                            {
                                sums[offset] += new AppearanceQuadric
                                {
                                    Weight = ChannelWeights[channel] * weightMultiplier,
                                    MeanPrediction = prediction,
                                };
                            }
                        }
                    }
                }

                for (int i = 0; i < ComponentCount; i++)
                {
                    Quadrics[vertex * ComponentCount + i] = sums[i];
                }
            }
        }

        readonly NativeArray<float4> GetChannel(int channel) => channel switch
        {
            0 => Color,
            1 => UV0,
            2 => UV1,
            3 => UV2,
            4 => UV3,
            5 => UV4,
            6 => UV5,
            7 => UV6,
            _ => UV7,
        };
    }
}
