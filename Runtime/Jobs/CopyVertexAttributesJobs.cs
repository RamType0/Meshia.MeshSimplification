using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct CombineDuplicateBoneWeightsJob : IJob
    {
        [ReadOnly] public NativeBitArray VertexIsDiscardedBits;
        [ReadOnly] public NativeList<uint> VertexBlendIndicesBuffer;
        public NativeList<float> VertexBlendWeightBuffer;

        public void Execute()
        {
            var vertexCount = VertexIsDiscardedBits.Length;
            var weightCount = VertexBlendWeightBuffer.Length;
            if (vertexCount == 0 || weightCount == 0 ||
                weightCount != VertexBlendIndicesBuffer.Length || weightCount % vertexCount != 0)
            {
                return;
            }

            var dimension = weightCount / vertexCount;
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                if (VertexIsDiscardedBits.IsSet(vertex))
                {
                    continue;
                }

                var start = vertex * dimension;
                var end = start + dimension;
                for (int i = start; i < end; i++)
                {
                    var weight = VertexBlendWeightBuffer[i];
                    if (!(weight > 0))
                    {
                        continue;
                    }

                    var bone = VertexBlendIndicesBuffer[i];
                    for (int j = start; j < i; j++)
                    {
                        if (VertexBlendIndicesBuffer[j] == bone && VertexBlendWeightBuffer[j] > 0)
                        {
                            VertexBlendWeightBuffer[j] += weight;
                            // Keep the slot ID: boundary protection reads IDs even on zero-weight slots.
                            VertexBlendWeightBuffer[i] = 0;
                            break;
                        }
                    }
                }
            }
        }
    }

    [BurstCompile]
    struct CopyVertexPositionBufferJob : IJob
    {
        [ReadOnly] public Mesh.MeshData Mesh;
        public NativeList<float3> VertexPositionBuffer;
        public void Execute()
        {
            VertexPositionBuffer.Resize(Mesh.vertexCount, NativeArrayOptions.UninitializedMemory);
            Mesh.GetVertices(VertexPositionBuffer.AsArray().Reinterpret<Vector3>());
        }
    }
    [BurstCompile]
    struct CopyVertexNormalBufferJob : IJob
    {
        [ReadOnly] public Mesh.MeshData Mesh;
        public NativeList<float3> VertexNormalBuffer;
        public void Execute()
        {
            if (Mesh.HasVertexAttribute(VertexAttribute.Normal))
            {
                VertexNormalBuffer.Resize(Mesh.vertexCount, NativeArrayOptions.UninitializedMemory);
                Mesh.GetNormals(VertexNormalBuffer.AsArray().Reinterpret<Vector3>());
            }
            else
            {
                VertexNormalBuffer.Clear();
            }
        }

    }

    [BurstCompile]
    struct CopyVertexAttributeBufferAsFloat4Job : IJob
    {
        [ReadOnly] public Mesh.MeshData Mesh;
        public VertexAttribute VertexAttribute;
        public NativeList<float4> VertexAttributeBuffer;

        public void Execute()
        {
            if (Mesh.HasVertexAttribute(VertexAttribute))
            {

                VertexAttributeBuffer.Resize(Mesh.vertexCount, NativeArrayOptions.UninitializedMemory);
                Mesh.GetVertexAttributeDataAsFloat4(VertexAttribute, VertexAttributeBuffer.AsArray().AsSpan());
            }
            else
            {
                VertexAttributeBuffer.Clear();
            }
        }
    }
    [BurstCompile]
    struct CopyVertexBlendWeightBufferJob : IJob
    {
        [ReadOnly] public Mesh.MeshData Mesh;
        public NativeList<float> VertexBlendWeightBuffer;
        public void Execute()
        {


            if (Mesh.HasVertexAttribute(VertexAttribute.BlendWeight))
            {
                VertexBlendWeightBuffer.Resize(Mesh.vertexCount * Mesh.GetVertexAttributeDimension(VertexAttribute.BlendWeight), NativeArrayOptions.UninitializedMemory);
                Mesh.GetVertexAttributeDataAsFloats(VertexAttribute.BlendWeight, VertexBlendWeightBuffer.AsArray());
            }
            else
            {
                VertexBlendWeightBuffer.Clear();
            }
        }
    }
    [BurstCompile]
    struct CopyVertexBlendIndicesBufferJob : IJob
    {
        [ReadOnly] public Mesh.MeshData Mesh;
        public NativeList<uint> VertexBlendIndicesBuffer;
        public void Execute()
        {


            if (Mesh.HasVertexAttribute(VertexAttribute.BlendIndices))
            {
                VertexBlendIndicesBuffer.Resize(Mesh.vertexCount * Mesh.GetVertexAttributeDimension(VertexAttribute.BlendIndices), NativeArrayOptions.UninitializedMemory);
                Mesh.GetVertexAttributeDataAsInts(VertexAttribute.BlendIndices, VertexBlendIndicesBuffer.AsArray().Reinterpret<int>());
            }
            else
            {
                VertexBlendIndicesBuffer.Clear();
            }
        }
    }
}

